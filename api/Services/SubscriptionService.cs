using Microsoft.EntityFrameworkCore;
using OlympiadReady.Api.Data;
using OlympiadReady.Api.Data.Entities;
using OlympiadReady.Api.Models;

namespace OlympiadReady.Api.Services;

public class SubscriptionService
{
    public const int GlobalFreeAttemptsLimit = 1;
    public const int GlobalFreeQuickTestsLimit = 5;
    public const int GlobalFreeMockExamsLimit = 1;

    // All users share the same 1-paper free limit (Olympiad season, Nov 2026+).
    public static int GetEffectiveLimit(User user) => GlobalFreeAttemptsLimit;

    // Retained for backward-compat/analytics on the per-subscription counter; no longer the AI gate.
    public const int PaidAiGenerationLimit = 50;

    // --- Account-wide AI credit budget (the product-facing quota) ---
    // Budget scales with how many subjects the account has unlocked, capped so the
    // "All Subjects" bundle can't multiply AI spend by the number of subjects.
    public const int CreditsPerSubject = 30;
    public const int MaxMonthlyAiCredits = 90;
    // An Olympiad generation runs on the pricier model, so it drains the budget faster.
    public const int OlympiadCreditCost = 2;
    public const int StandardCreditCost = 1;
    private const int AiPeriodDays = 30;

    // A credit charges per QuestionsPerCreditUnit questions, not per request. A flat per-request
    // cost let a 50-question paper cost the same as a 5-question one despite ~10x the tokens —
    // this closes that gap.
    public const int QuestionsPerCreditUnit = 10;

    // --- Hard dollar ceiling (the real cost guard) ---
    // Independent of the credit budget above. Credits are calibrated against assumptions about
    // token usage; this is enforced against real spend, computed from actual OpenAI token
    // counts via AiPricing. If the credit calibration is ever wrong — a prompt change, a model
    // repricing, a pathological response — this is what actually stops the bleeding.
    public const decimal DefaultMonthlyDollarCap = 2.00m;

    /// <summary>Credit cost for a generation of the given size at the given difficulty.</summary>
    public static int AiCreditCost(string? difficulty, int questionCount)
    {
        var units = Math.Max(1, (int)Math.Ceiling(questionCount / (double)QuestionsPerCreditUnit));
        var perUnit = string.Equals(difficulty, "Olympiad", StringComparison.OrdinalIgnoreCase)
            ? OlympiadCreditCost
            : StandardCreditCost;
        return units * perUnit;
    }

    private readonly AppDbContext _db;
    private readonly decimal _monthlyDollarCap;
    private readonly HashSet<string> _noAiEmails;
    private readonly IEmailService _email;

    public SubscriptionService(AppDbContext db, IConfiguration config, IEmailService email)
    {
        _db = db;
        _email = email;
        _monthlyDollarCap = decimal.TryParse(config["OpenAi:MonthlyDollarCapPerUser"], out var cap)
            ? cap
            : DefaultMonthlyDollarCap;
        // Comma-separated exact addresses (e.g. payment-gateway review logins) that are served
        // from the bank only. Replaces an "email contains 'test'" check that also matched real
        // addresses such as "contest..." or "latest...".
        _noAiEmails = (config["OpenAi:NoAiEmails"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True for configured test/review accounts that must never trigger AI generation.</summary>
    public bool IsNoAiAccount(string? email) =>
        !string.IsNullOrWhiteSpace(email) && _noAiEmails.Contains(email.Trim());

    /// <summary>
    /// Checks if the user has an active paid subscription for the given Grade and Subject.
    /// </summary>
    public async Task<bool> HasUnlockedSubjectAsync(Guid userId, int grade, string subject, CancellationToken ct = default)
    {
        var (canonicalTarget, _) = SubjectNormalizer.Normalize(subject);
        canonicalTarget ??= subject;

        var activeSubs = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.Grade == grade && s.EndDate > DateTime.UtcNow)
            .ToListAsync(ct);

        var activeCanonical = activeSubs
            .Select(s => SubjectNormalizer.Normalize(s.Subject).Name ?? s.Subject)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (activeCanonical.Contains(canonicalTarget))
            return true;

        // Champion is stored as one row per subject with no "All" marker, and the all-subjects list
        // doesn't include Spell Bee — so treat "every subject of the class unlocked" as including it.
        if (string.Equals(canonicalTarget, "Spell Bee", StringComparison.OrdinalIgnoreCase))
        {
            return Controllers.BillingController.AllSubjectsForGrade(grade)
                .All(s => activeCanonical.Contains(SubjectNormalizer.Normalize(s).Name ?? s));
        }

        return false;
    }

    /// <summary>
    /// Checks if a user is allowed to generate an online test for the given Grade/Subject.
    /// Allowed if: subject is unlocked, OR within 7-day trial, OR school pilot is active,
    /// OR free lifetime attempts remain.
    /// </summary>
    public async Task<bool> CanGenerateOnlineTestAsync(Guid userId, int grade, string subject, CancellationToken ct = default)
    {
        if (await HasUnlockedSubjectAsync(userId, grade, subject, ct))
            return true;

        var user = await _db.Users
            .Include(u => u.School)
            .FirstOrDefaultAsync(u => u.UserId == userId, ct);

        if (user == null) return false;

        // Active school pilot
        if (user.School?.PilotEndsAt.HasValue == true && DateTime.UtcNow < user.School.PilotEndsAt!.Value)
            return true;

        bool withinCount = user.FreeAttemptsUsed < GetEffectiveLimit(user);

        // New users have a trial window — both trial AND count must pass (whichever runs out first blocks)
        if (user.TrialExpiresAt.HasValue)
            return DateTime.UtcNow < user.TrialExpiresAt.Value && withinCount;

        // Existing/legacy users: count only
        return withinCount;
    }

    /// <summary>Returns true if the user is currently on an active school pilot.</summary>
    public async Task<bool> IsSchoolPilotActiveAsync(Guid userId, CancellationToken ct)
    {
        var user = await _db.Users
            .Include(u => u.School)
            .FirstOrDefaultAsync(u => u.UserId == userId, ct);
        return user?.School?.PilotEndsAt.HasValue == true && DateTime.UtcNow < user.School.PilotEndsAt!.Value;
    }

    /// <summary>
    /// Account-wide AI credit budget for the current period. Scales with the number of
    /// distinct unlocked subjects but is capped so an "All Subjects" bundle cannot
    /// multiply AI spend. School pilot accounts get a single-subject budget. Free accounts get 0.
    /// </summary>
    public async Task<int> GetMonthlyAiBudgetAsync(Guid userId, CancellationToken ct = default)
    {
        int activeSubjects = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.EndDate > DateTime.UtcNow)
            .Select(s => new { s.Grade, s.Subject })
            .Distinct()
            .CountAsync(ct);

        if (activeSubjects == 0)
        {
            // School pilot students get a single-subject equivalent AI budget
            if (await IsSchoolPilotActiveAsync(userId, ct))
                return CreditsPerSubject;
            return 0;
        }
        return Math.Min(activeSubjects * CreditsPerSubject, MaxMonthlyAiCredits);
    }

    /// <summary>
    /// Result of an AI-spend reservation attempt. <see cref="Approved"/> reflects a single
    /// atomic database check — no separate confirmation step exists to race against it.
    /// </summary>
    public class AiReservation
    {
        public bool Approved { get; init; }
        public int CreditsReserved { get; init; }
        public decimal DollarsReserved { get; init; }
        public string? DenialReason { get; init; }

        public static readonly AiReservation Denied = new() { Approved = false, DenialReason = "not entitled" };
    }

    /// <summary>
    /// Atomically reserves both the credit cost and an estimated dollar cost for a generation,
    /// in one database round trip, before the (slow, expensive) API call is made.
    ///
    /// This exists because the previous design checked the credit budget, then made the API
    /// call — which measured 45 to 214 seconds in testing — and only deducted credits once it
    /// returned. Two concurrent requests could both read "budget available" before either
    /// wrote back, so the 90-credit cap was advisory under concurrency, not a hard limit. A
    /// single conditional UPDATE closes that: the row lock SQL Server takes for the write
    /// serialises concurrent callers, so the second of two simultaneous requests sees the
    /// first's reservation and is correctly refused if it would exceed the budget.
    ///
    /// The dollar reservation is the actual financial backstop — see
    /// <see cref="DefaultMonthlyDollarCap"/> — and is checked in the same statement, so neither
    /// guard can be satisfied while the other is bypassed.
    ///
    /// Call <see cref="ReconcileAiGenerationAsync"/> once the real outcome is known, whether
    /// the call succeeded, returned fewer questions than requested, or failed outright — an
    /// approved reservation that is never reconciled overstates the account's spend forever.
    /// </summary>
    public async Task<AiReservation> TryReserveAiGenerationAsync(
        Guid userId, int grade, string subject, string difficulty, int questionCount,
        string model, CancellationToken ct = default)
    {
        bool isPilot = await IsSchoolPilotActiveAsync(userId, ct);
        if (!isPilot && !await HasUnlockedSubjectAsync(userId, grade, subject, ct))
            return AiReservation.Denied;

        // Idempotent period rollover. Safe to race: at worst two concurrent requests both reset
        // an already-expired period, which is a harmless no-op the second time.
        await _db.Database.ExecuteSqlInterpolatedAsync($@"
            UPDATE Users SET AiCreditsUsed = 0, AiDollarsSpent = 0, AiPeriodStart = GETUTCDATE()
            WHERE UserId = {userId}
              AND (AiPeriodStart IS NULL OR DATEDIFF(day, AiPeriodStart, GETUTCDATE()) >= {AiPeriodDays})",
            ct);

        var creditCost = AiCreditCost(difficulty, questionCount);
        var dollarEstimate = AiPricing.EstimateCost(model, questionCount);
        var creditBudget = await GetMonthlyAiBudgetAsync(userId, ct);

        var rows = await _db.Database.ExecuteSqlInterpolatedAsync($@"
            UPDATE Users
            SET AiCreditsUsed = AiCreditsUsed + {creditCost},
                AiDollarsSpent = AiDollarsSpent + {dollarEstimate}
            WHERE UserId = {userId}
              AND AiCreditsUsed + {creditCost} <= {creditBudget}
              AND AiDollarsSpent + {dollarEstimate} <= {_monthlyDollarCap}",
            ct);

        if (rows == 0)
            return new AiReservation { Approved = false, DenialReason = "credit or dollar budget exceeded" };

        return new AiReservation { Approved = true, CreditsReserved = creditCost, DollarsReserved = dollarEstimate };
    }

    /// <summary>
    /// True up a reservation against the real outcome: refunds credits for any questions that
    /// were reserved but not delivered, and corrects the dollar ledger from the estimate to the
    /// actual cost computed from real token usage. Safe to call with
    /// <paramref name="actualQuestionsReturned"/> = 0 and <paramref name="actualDollarCost"/> =
    /// 0 for a failed call — that fully refunds the reservation.
    /// </summary>
    public async Task ReconcileAiGenerationAsync(
        Guid userId, string difficulty, int reservedQuestionCount, int actualQuestionsReturned,
        decimal reservedDollars, decimal actualDollarCost, CancellationToken ct = default)
    {
        var reservedCredits = AiCreditCost(difficulty, reservedQuestionCount);
        var actualCredits = actualQuestionsReturned > 0 ? AiCreditCost(difficulty, actualQuestionsReturned) : 0;
        var creditRefund = Math.Max(0, reservedCredits - actualCredits);
        var dollarDelta = actualDollarCost - reservedDollars; // may be negative (refund) or positive (true-up)

        await _db.Database.ExecuteSqlInterpolatedAsync($@"
            UPDATE Users
            SET AiCreditsUsed  = CASE WHEN AiCreditsUsed  - {creditRefund} < 0 THEN 0 ELSE AiCreditsUsed  - {creditRefund} END,
                AiDollarsSpent = CASE WHEN AiDollarsSpent + {dollarDelta}  < 0 THEN 0 ELSE AiDollarsSpent + {dollarDelta}  END
            WHERE UserId = {userId}", ct);
    }

    /// <summary>
    /// Records that an online test was generated: the per-subject analytics counter when AI
    /// was used, or the free-attempt counter when it wasn't and the account isn't on a pilot.
    ///
    /// Credit and dollar accounting no longer happens here — that is
    /// <see cref="TryReserveAiGenerationAsync"/> and <see cref="ReconcileAiGenerationAsync"/>,
    /// called around the AI call itself rather than after the fact, so the spend is gated
    /// before the money is spent rather than merely logged afterwards.
    /// </summary>
    public async Task RecordOnlineTestGenerationAsync(Guid userId, int grade, string subject, bool usedHybridAi, string difficulty, CancellationToken ct = default)
    {
        var (canonicalTarget, _) = SubjectNormalizer.Normalize(subject);
        canonicalTarget ??= subject;

        var activeSubs = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.Grade == grade && s.EndDate > DateTime.UtcNow)
            .ToListAsync(ct);

        var subscription = activeSubs.FirstOrDefault(s =>
        {
            var (canonicalSub, _) = SubjectNormalizer.Normalize(s.Subject);
            return string.Equals(canonicalSub, canonicalTarget, StringComparison.OrdinalIgnoreCase);
        });

        if (subscription != null)
        {
            if (usedHybridAi)
                subscription.AiGenerationsUsed++;
            await _db.SaveChangesAsync(ct);
        }
        else if (!await HasUnlockedSubjectAsync(userId, grade, subject, ct))  // e.g. Spell Bee via Champion has no row of its own
        {
            var user = await _db.Users
                .Include(u => u.School)
                .FirstOrDefaultAsync(u => u.UserId == userId, ct);
            if (user != null)
            {
                bool pilotActive = user.School?.PilotEndsAt.HasValue == true && DateTime.UtcNow < user.School.PilotEndsAt!.Value;
                if (!pilotActive)
                {
                    // Atomic check-and-increment: prevents the race condition where two concurrent
                    // requests both pass CanGenerateOnlineTestAsync before either updates the counter.
                    int rowsUpdated = await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE Users SET FreeAttemptsUsed = FreeAttemptsUsed + 1 WHERE UserId = {user.UserId} AND FreeAttemptsUsed < {GlobalFreeAttemptsLimit}",
                        ct);

                    if (rowsUpdated == 1)
                    {
                        // Reload to get the committed value for the paywall email trigger.
                        await _db.Entry(user).ReloadAsync(ct);
                        if (user.FreeAttemptsUsed == GlobalFreeAttemptsLimit
                            && !string.IsNullOrEmpty(user.Email)
                            && !user.Email.EndsWith("@clerk.local")
                            && !user.EmailOptOut)
                        {
                            var emailCopy = user.Email;
                            var nameCopy = user.FullName ?? "";
                            _ = _email.SendPaywallHitEmailAsync(emailCopy, nameCopy)
                                .ContinueWith(t => Console.WriteLine($"[PaywallEmail] Failed for {emailCopy}: {t.Exception?.Message}"),
                                    TaskContinuationOptions.OnlyOnFaulted);
                        }
                    }
                }
            }
            // Raw SQL already committed — no SaveChangesAsync needed.
        }
    }

    /// <summary>Returns true if the user has not exhausted their Quick Test allowance.</summary>
    public async Task<bool> CanTakeQuickTestAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == userId, ct);
        return user != null && user.QuickTestsUsed < GlobalFreeQuickTestsLimit;
    }

    /// <summary>
    /// Atomically increments QuickTestsUsed. Returns true if the increment succeeded
    /// (user was still under the limit), false if already at the cap.
    /// </summary>
    public async Task<bool> RecordQuickTestUsageAsync(Guid userId, CancellationToken ct = default)
    {
        int rows = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Users SET QuickTestsUsed = QuickTestsUsed + 1 WHERE UserId = {userId} AND QuickTestsUsed < {GlobalFreeQuickTestsLimit}",
            ct);
        return rows == 1;
    }

    /// <summary>
    /// Unlocks a specific subject for a user for a given number of days.
    /// </summary>
    public async Task UnlockSubjectAsync(Guid userId, int grade, string subject, int days, int amountInPaise, string? razorpayOrderId, string? razorpayPaymentId, string? razorpaySubscriptionId, bool isAutoRenewing, CancellationToken ct)
    {
        // Idempotency guard: Razorpay fires both payment.captured and subscription.charged for
        // the same payment, so this method can be called twice with the same paymentId.
        // If a row already exists for this payment + subject + grade, skip the insert entirely.
        if (razorpayPaymentId != null)
        {
            var alreadyExists = await _db.Subscriptions
                .AnyAsync(s => s.RazorpayPaymentId == razorpayPaymentId
                            && s.UserId == userId
                            && s.Subject == subject
                            && s.Grade == grade, ct);
            if (alreadyExists) return;
        }

        // Always create a new subscription row so every payment has its own history record.
        // If an active subscription exists, the new one starts from its EndDate (seamless renewal).
        var existing = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.Grade == grade && s.Subject == subject && s.EndDate > DateTime.UtcNow)
            .OrderByDescending(s => s.EndDate)
            .FirstOrDefaultAsync(ct);

        var startDate = existing != null ? existing.EndDate : DateTime.UtcNow;
        var sub = new Subscription
        {
            UserId = userId,
            PlanName = "Modular",
            Grade = grade,
            Subject = subject,
            StartDate = startDate,
            EndDate = startDate.AddDays(days),
            AiGenerationsUsed = 0,
            AmountInPaise = amountInPaise,
            RazorpayOrderId = razorpayOrderId,
            RazorpayPaymentId = razorpayPaymentId,
            RazorpaySubscriptionId = razorpaySubscriptionId,
            IsAutoRenewing = isAutoRenewing
        };
        _db.Subscriptions.Add(sub);

        // Keep Users.SubscriptionTier in sync so dashboards and emails reflect paid status
        var user = await _db.Users.FindAsync(new object[] { userId }, ct);
        if (user != null && user.SubscriptionTier == "Free")
        {
            user.SubscriptionTier = "Modular";
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Creates or updates the per-subject rows for one Google Play subscription (one purchase token).
    /// Google owns the billing period, so EndDate mirrors Google's expiry instead of stacking days.
    /// </summary>
    public async Task SyncGooglePlayEntitlementAsync(
        Guid userId, int grade, IReadOnlyList<string> subjects, string purchaseToken,
        DateTime endDateUtc, bool isAutoRenewing, int totalAmountInPaise, CancellationToken ct)
    {
        var rows = await _db.Subscriptions
            .Where(s => s.GooglePurchaseToken == purchaseToken)
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            int count = subjects.Count > 0 ? subjects.Count : 1;
            int basePrice = totalAmountInPaise / count;
            int remainder = totalAmountInPaise % count;
            for (int i = 0; i < subjects.Count; i++)
            {
                _db.Subscriptions.Add(new Subscription
                {
                    UserId = userId,
                    PlanName = "Modular",
                    Grade = grade,
                    Subject = subjects[i],
                    StartDate = DateTime.UtcNow,
                    EndDate = endDateUtc,
                    AmountInPaise = basePrice + (i == 0 ? remainder : 0),
                    IsAutoRenewing = isAutoRenewing,
                    Provider = "GooglePlay",
                    GooglePurchaseToken = purchaseToken,
                });
            }

            var user = await _db.Users.FindAsync(new object[] { userId }, ct);
            if (user != null && user.SubscriptionTier == "Free")
                user.SubscriptionTier = "Modular";
        }
        else
        {
            foreach (var row in rows)
            {
                row.EndDate = endDateUtc;
                row.IsAutoRenewing = isAutoRenewing;
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// After a new purchase succeeds, stops renewal of Razorpay subscriptions it makes redundant.
    /// A Razorpay subscription is cancelled only if every subject it still covers is in the new
    /// purchase, so a multi-subject plan is never cut short for subjects the user didn't re-buy.
    /// </summary>
    public async Task CancelSupersededRazorpayRenewalsAsync(
        RazorpayService razorpay, ILogger log, Guid userId, int grade,
        IReadOnlyCollection<string> purchasedSubjects, string? keepSubscriptionId, CancellationToken ct)
    {
        var rows = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.Grade == grade && s.IsAutoRenewing
                     && s.RazorpaySubscriptionId != null && s.RazorpaySubscriptionId != keepSubscriptionId
                     && s.EndDate > DateTime.UtcNow)
            .ToListAsync(ct);

        var superseded = rows
            .GroupBy(r => r.RazorpaySubscriptionId!)
            .Where(g => g.All(r => purchasedSubjects.Contains(r.Subject, StringComparer.OrdinalIgnoreCase)));

        bool changed = false;
        foreach (var grp in superseded)
        {
            try
            {
                await razorpay.CancelSubscriptionAsync(grp.Key, ct);
                foreach (var r in grp) r.IsAutoRenewing = false;
                changed = true;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not cancel superseded Razorpay subscription {SubId}", grp.Key);
            }
        }
        if (changed) await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Returns a summary of the user's active unlocks and free attempts.
    /// </summary>
    public async Task<object> GetSubscriptionSummaryAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users
            .Include(u => u.School)
            .FirstOrDefaultAsync(u => u.UserId == userId, ct);

        var activeSubsDb = await _db.Subscriptions
            .Where(s => s.UserId == userId && s.EndDate > DateTime.UtcNow)
            .ToListAsync(ct);

        var activeSubs = activeSubsDb.Select(s => new
        {
            s.Grade,
            Subject = SubjectNormalizer.Normalize(s.Subject).Name ?? s.Subject,
            s.AiGenerationsUsed,
            s.EndDate
        }).ToList();

        // Account-wide AI credit view (non-mutating: reflect a reset without persisting here).
        int aiBudget = await GetMonthlyAiBudgetAsync(userId, ct);
        bool periodElapsed = user == null
            || user.AiPeriodStart == default
            || (DateTime.UtcNow - user.AiPeriodStart).TotalDays >= AiPeriodDays;
        int aiCreditsUsed = periodElapsed ? 0 : user!.AiCreditsUsed;

        bool onTrial = user?.TrialExpiresAt.HasValue == true && DateTime.UtcNow < user.TrialExpiresAt!.Value;
        bool onSchoolPilot = user?.School?.PilotEndsAt.HasValue == true && DateTime.UtcNow < user.School!.PilotEndsAt!.Value;

        string tier = activeSubs.Any() ? "Modular" : (onSchoolPilot ? "School" : "Free");

        int effectiveLimit = user != null ? GetEffectiveLimit(user) : GlobalFreeAttemptsLimit;
        int used = user?.FreeAttemptsUsed ?? 0;
        // Same rule as CanGenerateOnlineTestAsync: a trial window, when set, must still be open as well.
        bool trialEnded = user?.TrialExpiresAt.HasValue == true && DateTime.UtcNow >= user.TrialExpiresAt!.Value;
        bool freeAllowed = used < effectiveLimit && !trialEnded;

        bool isPaidUser = activeSubs.Any() || onSchoolPilot;
        int papersLeft = isPaidUser ? int.MaxValue : Math.Max(0, effectiveLimit - used);
        // Nudge free users when they have exactly 1 paper left and trial is still open.
        bool showUpgradeNudge = !isPaidUser && papersLeft == 1 && !trialEnded;

        int quickTestsUsed = user?.QuickTestsUsed ?? 0;

        // Free mock exam allowance is lifetime; mirrors the count in MockExamsController.
        int mockExamsUsed = isPaidUser ? 0 : await _db.Papers
            .CountAsync(p => p.UserId == userId && p.Title != null && p.Title.StartsWith("Mock Exam"), ct);

        return new
        {
            tier,
            used,
            limit = effectiveLimit,
            allowed = freeAllowed || onSchoolPilot || activeSubs.Any(),
            onTrial,
            trialEnded,
            trialExpiresAt = user?.TrialExpiresAt,
            onSchoolPilot,
            school = user?.School == null ? null : new
            {
                name = user.School.Name,
                logoUrl = user.School.LogoUrl,
                pilotEndsAt = user.School.PilotEndsAt
            },
            aiCreditsUsed,
            aiCreditsLimit = aiBudget,
            activeUnlocks = activeSubs,
            papersLeft = isPaidUser ? (int?)null : papersLeft,
            showUpgradeNudge,
            quickTestsUsed,
            quickTestsLimit = GlobalFreeQuickTestsLimit,
            quickTestsLeft = Math.Max(0, GlobalFreeQuickTestsLimit - quickTestsUsed),
            mockExamsUsed,
            mockExamsLimit = GlobalFreeMockExamsLimit
        };
    }
}
