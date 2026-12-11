using System.Text;
using System.Text.Json;
using Google;
using Google.Apis.AndroidPublisher.v3.Data;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OlympiadReady.Api.Data;
using OlympiadReady.Api.Data.Entities;
using OlympiadReady.Api.Models;
using OlympiadReady.Api.Services;

namespace OlympiadReady.Api.Controllers;

/// <summary>
/// Google Play subscriptions for the Android app. Flow:
/// 1. app calls /prepare → server records a pending order and says which product/base plan to buy;
/// 2. app buys it with obfuscatedAccountId = user id, obfuscatedProfileId = transaction id;
/// 3. app calls /verify with the purchase token → server checks with Google, unlocks, acknowledges;
/// 4. Google Real-time Developer Notifications (Pub/Sub push to /rtdn) keep renewals, cancellations
///    and refunds in sync. Every path re-reads the purchase from Google, so clients can't forge state.
/// </summary>
[ApiController]
[Authorize]
[Route("api/billing/google")]
public class GooglePlayBillingController : ControllerBase
{
    private const string Provider = "GooglePlay";

    private readonly AppDbContext _db;
    private readonly UserService _users;
    private readonly SubscriptionService _subs;
    private readonly RazorpayService _pricing;
    private readonly GooglePlayService _play;
    private readonly IConfiguration _config;
    private readonly ILogger<GooglePlayBillingController> _log;

    public GooglePlayBillingController(
        AppDbContext db,
        UserService users,
        SubscriptionService subs,
        RazorpayService pricing,
        GooglePlayService play,
        IConfiguration config,
        ILogger<GooglePlayBillingController> log)
    {
        _db = db;
        _users = users;
        _subs = subs;
        _pricing = pricing;
        _play = play;
        _config = config;
        _log = log;
    }

    [HttpPost("prepare")]
    public async Task<IActionResult> Prepare([FromBody] CheckoutRequest req, CancellationToken ct)
    {
        if (!_play.IsConfigured)
            return Problem("Google Play billing is not configured on the server.", statusCode: 503);
        if (req.Grade is < 1 or > 12)
            return BadRequest("Invalid class.");
        if (req.Subjects == null || req.Subjects.Count == 0)
            return BadRequest("At least one subject must be selected.");

        var user = await _users.GetOrSyncAsync(User, ct);
        bool isChampion = req.Subjects.Contains("All", StringComparer.OrdinalIgnoreCase);
        var gradeSubjects = BillingController.AllSubjectsForGrade(req.Grade);

        if (!isChampion)
        {
            // Spell Bee is sold on its own (as on the website) but is not one of Champion's per-subject rows.
            var sellable = gradeSubjects.Append("Spell Bee");
            var unknown = req.Subjects.FirstOrDefault(s => !sellable.Contains(s, StringComparer.OrdinalIgnoreCase));
            if (unknown != null)
                return BadRequest($"{unknown} is not available for Class {req.Grade}.");
            if (req.Subjects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != req.Subjects.Count)
                return BadRequest("Each subject can only be selected once.");
        }

        (int AmountInPaise, string Currency, int Days, string DisplayName) pricing;
        try { pricing = _pricing.CalculatePrice(req.BillingCycle, req.Subjects); }
        catch (ArgumentException ex) { return BadRequest(ex.Message); }

        var productId = GooglePlayService.ProductIdFor(isChampion, req.Subjects.Count);
        string? oldPurchaseToken = null;
        string? oldProductId = null;

        if (isChampion)
        {
            var activeCount = 0;
            foreach (var subject in gradeSubjects)
                if (await _subs.HasUnlockedSubjectAsync(user.UserId, req.Grade, subject, ct)) activeCount++;
            if (activeCount == gradeSubjects.Count)
                return BadRequest($"You already have an active Champion subscription for Class {req.Grade}.");
        }
        else
        {
            var now = DateTime.UtcNow;
            var activeRows = await _db.Subscriptions
                .Where(s => s.UserId == user.UserId && s.Grade == req.Grade && s.EndDate > now)
                .ToListAsync(ct);

            var playTokensToReplace = new HashSet<string>();
            foreach (var subject in req.Subjects)
            {
                var existing = activeRows
                    .Where(s => string.Equals(s.Subject, subject, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(s => s.EndDate)
                    .FirstOrDefault();
                if (existing == null) continue;

                int existingDays = (int)(existing.EndDate - existing.StartDate).TotalDays;
                if (pricing.Days <= existingDays)
                    return BadRequest($"You already have an active plan for Class {req.Grade} {subject}.");

                // Longer plan = upgrade. A website plan is simply superseded after payment;
                // a Google Play plan has to be replaced through Google.
                if (existing.Provider == Provider && !string.IsNullOrEmpty(existing.GooglePurchaseToken))
                    playTokensToReplace.Add(existing.GooglePurchaseToken);
            }

            if (playTokensToReplace.Count > 1)
                return BadRequest("These subjects are on different Google Play plans. Upgrade them one plan at a time.");

            if (playTokensToReplace.Count == 1)
            {
                var token = playTokensToReplace.First();
                var tokenSubjects = activeRows.Where(s => s.GooglePurchaseToken == token)
                    .Select(s => s.Subject).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                bool sameSubjects = tokenSubjects.Count == req.Subjects.Count &&
                    tokenSubjects.All(s => req.Subjects.Contains(s, StringComparer.OrdinalIgnoreCase));
                if (!sameSubjects)
                    return BadRequest("To upgrade, choose exactly the same subjects as your current Google Play plan.");

                oldPurchaseToken = token;
                oldProductId = await _db.PaymentTransactions
                    .Where(t => t.Provider == Provider && t.GooglePurchaseToken == token && t.GoogleProductId != null)
                    .Select(t => t.GoogleProductId)
                    .FirstOrDefaultAsync(ct);
                if (oldProductId == null)
                    return BadRequest("We couldn't find your current Google Play plan. Please contact support@olympiadready.com.");
            }
            else
            {
                // Google Play lets an account own each subscription product only once at a time.
                var ownedTokens = activeRows
                    .Where(s => s.Provider == Provider && s.GooglePurchaseToken != null)
                    .Select(s => s.GooglePurchaseToken!).Distinct().ToList();
                bool ownsSameProduct = ownedTokens.Count > 0 && await _db.PaymentTransactions.AnyAsync(t =>
                    t.Provider == Provider && t.GoogleProductId == productId &&
                    t.GooglePurchaseToken != null && ownedTokens.Contains(t.GooglePurchaseToken), ct);
                if (ownsSameProduct)
                    return BadRequest($"You already have a {req.Subjects.Count}-subject plan on Google Play, and Google allows only one at a time. Please buy this subject on olympiadready.com instead.");
            }
        }

        // An earlier order the app never completed is superseded by this one.
        var stalePending = await _db.PaymentTransactions
            .Where(t => t.UserId == user.UserId && t.Provider == Provider && t.Status == "Pending")
            .ToListAsync(ct);
        foreach (var stale in stalePending) stale.Status = "Abandoned";

        var tx = new PaymentTransaction
        {
            UserId = user.UserId,
            Provider = Provider,
            AmountInPaise = pricing.AmountInPaise,
            Currency = pricing.Currency,
            PlanName = pricing.DisplayName,
            Status = "Pending",
            Grade = req.Grade,
            Subjects = isChampion ? "All" : string.Join(",", req.Subjects),
            Days = pricing.Days,
            GoogleProductId = productId,
            GoogleBasePlanId = GooglePlayService.BasePlanIdFor(req.BillingCycle ?? "Monthly"),
            CreatedAt = DateTime.UtcNow,
        };
        _db.PaymentTransactions.Add(tx);
        await _db.SaveChangesAsync(ct);

        return Ok(new
        {
            productId = tx.GoogleProductId,
            basePlanId = tx.GoogleBasePlanId,
            obfuscatedAccountId = user.UserId.ToString("N"),
            obfuscatedProfileId = tx.TransactionId.ToString("N"),
            amountInPaise = tx.AmountInPaise,
            planDisplayName = tx.PlanName,
            oldPurchaseToken,
            oldProductId,
        });
    }

    /// <summary>
    /// The app reports a purchase that ended without payment, so the order isn't left "Pending".
    /// A later confirmation from Google (e.g. a slow UPI payment) still grants it.
    /// </summary>
    [HttpPost("abandon")]
    public async Task<IActionResult> Abandon([FromBody] GooglePlayAbandonRequest req, CancellationToken ct)
    {
        if (!Guid.TryParseExact(req.TransactionId, "N", out var txId))
            return BadRequest("Invalid transaction id.");

        var user = await _users.GetOrSyncAsync(User, ct);
        var tx = await _db.PaymentTransactions.FirstOrDefaultAsync(
            t => t.TransactionId == txId && t.UserId == user.UserId && t.Provider == Provider, ct);
        if (tx == null) return NotFound();
        if (tx.Status != "Pending") return Ok();

        tx.Status = req.Reason switch
        {
            "cancelled" => "Cancelled",
            "unavailable" => "Unavailable",
            _ => "Failed",
        };
        await _db.SaveChangesAsync(ct);

        _log.LogWarning("Google Play order {TxId} ended without payment: {Reason} (code {Code}) {Message}",
            tx.TransactionId, tx.Status, req.Code, req.Message);
        return Ok();
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] GooglePlayVerifyRequest req, CancellationToken ct)
    {
        if (!_play.IsConfigured)
            return Problem("Google Play billing is not configured on the server.", statusCode: 503);
        if (string.IsNullOrWhiteSpace(req.PurchaseToken))
            return BadRequest("Missing purchase token.");

        var user = await _users.GetOrSyncAsync(User, ct);

        SubscriptionPurchaseV2 purchase;
        try
        {
            purchase = await _play.GetSubscriptionAsync(req.PurchaseToken, ct);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Gone)
        {
            _log.LogWarning("Google Play rejected purchase token for user {UserId}: {Message}", user.UserId, ex.Message);
            return BadRequest("This purchase could not be found on Google Play.");
        }

        var result = await SyncPurchaseAsync(req.PurchaseToken, purchase, user.UserId, ct);
        return result.Outcome switch
        {
            SyncOutcome.Granted => Ok(new { success = true, planName = result.PlanName, endDate = result.EndDateUtc }),
            SyncOutcome.Pending => Accepted(new { success = false, pending = true, message = "Your payment is pending. Your plan will start as soon as Google Play confirms it." }),
            SyncOutcome.NotActive => Ok(new { success = false, message = "This subscription is no longer active." }),
            SyncOutcome.WrongAccount => StatusCode(403, "This purchase belongs to a different OlympiadReady account."),
            _ => NotFound("We couldn't match this purchase to an order. Please contact support@olympiadready.com."),
        };
    }

    /// <summary>
    /// Google Play Real-time Developer Notifications, delivered by a Cloud Pub/Sub push subscription.
    /// </summary>
    [HttpPost("rtdn")]
    [AllowAnonymous]
    public async Task<IActionResult> Rtdn([FromBody] PubSubPushEnvelope envelope, CancellationToken ct)
    {
        if (!await IsAuthenticPubSubPushAsync())
            return Unauthorized();

        var data = envelope.Message?.Data;
        if (string.IsNullOrEmpty(data))
            return Ok();

        string? token;
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
            var root = doc.RootElement;

            if (root.TryGetProperty("packageName", out var pkg) && pkg.GetString() != _play.PackageName)
                return Ok();
            if (root.TryGetProperty("testNotification", out _))
            {
                _log.LogInformation("Google Play RTDN test notification received.");
                return Ok();
            }
            if (!root.TryGetProperty("subscriptionNotification", out var sn))
                return Ok();

            token = sn.TryGetProperty("purchaseToken", out var t) ? t.GetString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            _log.LogWarning(ex, "Unreadable Google Play RTDN payload — acknowledging to stop retries.");
            return Ok();
        }

        if (string.IsNullOrEmpty(token) || !_play.IsConfigured)
            return Ok();

        SubscriptionPurchaseV2 purchase;
        try
        {
            purchase = await _play.GetSubscriptionAsync(token, ct);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            _log.LogWarning("RTDN for a purchase token Google no longer knows: {Message}", ex.Message);
            return Ok();
        }

        var result = await SyncPurchaseAsync(token, purchase, expectedUserId: null, ct);
        _log.LogInformation("Google Play RTDN processed: {Outcome}", result.Outcome);
        // Non-2xx makes Pub/Sub retry; only transient failures (thrown above) should do that.
        return Ok();
    }

    private enum SyncOutcome { Granted, Pending, NotActive, WrongAccount, NoMatch }

    private record SyncResult(SyncOutcome Outcome, string? PlanName = null, DateTime? EndDateUtc = null)
    {
        public Func<Task>? AfterCommit { get; init; }
    }

    /// <summary>
    /// The app's /verify and Google's RTDN often arrive for the same purchase at the same moment.
    /// A per-token app lock serialises them so a purchase is granted (and emailed) exactly once.
    /// </summary>
    private async Task<SyncResult> SyncPurchaseAsync(
        string token, SubscriptionPurchaseV2 purchase, Guid? expectedUserId, CancellationToken ct)
    {
        var lockName = "gplay:" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var trx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlInterpolatedAsync($@"
                DECLARE @r int;
                EXEC @r = sp_getapplock @Resource = {lockName}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 20000;
                IF @r < 0 THROW 51000, 'Could not lock Google Play purchase', 1;", ct);
            var r = await SyncPurchaseLockedAsync(token, purchase, expectedUserId, ct);
            await trx.CommitAsync(ct);
            return r;
        });

        if (result.AfterCommit != null)
            await result.AfterCommit();
        return result;
    }

    private async Task<SyncResult> SyncPurchaseLockedAsync(
        string token, SubscriptionPurchaseV2 purchase, Guid? expectedUserId, CancellationToken ct)
    {
        var ids = purchase.ExternalAccountIdentifiers;
        if (!Guid.TryParseExact(ids?.ObfuscatedExternalAccountId, "N", out var accountUserId))
        {
            _log.LogWarning("Google Play purchase without our account id — cannot match it.");
            return new SyncResult(SyncOutcome.NoMatch);
        }
        if (expectedUserId.HasValue && expectedUserId.Value != accountUserId)
            return new SyncResult(SyncOutcome.WrongAccount);

        var tx = await _db.PaymentTransactions
            .Where(t => t.Provider == Provider && t.GooglePurchaseToken == token)
            .OrderBy(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (tx == null && Guid.TryParseExact(ids?.ObfuscatedExternalProfileId, "N", out var txId))
            tx = await _db.PaymentTransactions.FirstOrDefaultAsync(t => t.TransactionId == txId && t.Provider == Provider, ct);

        if (tx == null || tx.UserId != accountUserId)
        {
            _log.LogWarning("No pending Google Play order matches purchase for user {UserId}.", accountUserId);
            return new SyncResult(SyncOutcome.NoMatch);
        }

        var lineItem = purchase.LineItems?.FirstOrDefault();
        if (lineItem == null || lineItem.ProductId != tx.GoogleProductId ||
            (lineItem.OfferDetails?.BasePlanId is { } basePlan && basePlan != tx.GoogleBasePlanId))
        {
            _log.LogWarning("Google Play product {ProductId} does not match order {TxId} ({Expected}).",
                lineItem?.ProductId, tx.TransactionId, tx.GoogleProductId);
            return new SyncResult(SyncOutcome.NoMatch);
        }

        var state = purchase.SubscriptionState;
        if (state == "SUBSCRIPTION_STATE_PENDING")
            return new SyncResult(SyncOutcome.Pending);

        // CANCELED still has access until expiry; ON_HOLD/PAUSED/EXPIRED do not.
        bool hasAccess = state is "SUBSCRIPTION_STATE_ACTIVE" or "SUBSCRIPTION_STATE_IN_GRACE_PERIOD" or "SUBSCRIPTION_STATE_CANCELED";
        DateTime expiry = lineItem.ExpiryTimeDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow;
        DateTime endDate = hasAccess ? expiry : DateTime.UtcNow;
        bool autoRenewing = hasAccess && lineItem.AutoRenewingPlan?.AutoRenewEnabled == true;

        var rawSubjects = tx.Subjects?.Split(',').ToList() ?? new List<string>();
        var subjects = rawSubjects.Contains("All", StringComparer.OrdinalIgnoreCase)
            ? BillingController.AllSubjectsForGrade(tx.Grade)
            : rawSubjects;

        bool firstGrant = tx.Status != "Success";
        if (firstGrant)
        {
            if (!hasAccess)
                return new SyncResult(SyncOutcome.NotActive);
            tx.Status = "Success";
            tx.GooglePurchaseToken = token;
            tx.GoogleOrderId = lineItem.LatestSuccessfulOrderId;
        }
        else if (!string.IsNullOrEmpty(lineItem.LatestSuccessfulOrderId) && lineItem.LatestSuccessfulOrderId != tx.GoogleOrderId &&
                 !await _db.PaymentTransactions.AnyAsync(t => t.GoogleOrderId == lineItem.LatestSuccessfulOrderId, ct))
        {
            _db.PaymentTransactions.Add(new PaymentTransaction
            {
                UserId = tx.UserId,
                Provider = Provider,
                AmountInPaise = tx.AmountInPaise,
                Currency = tx.Currency,
                PlanName = tx.PlanName,
                Status = "Success",
                Grade = tx.Grade,
                Subjects = tx.Subjects,
                Days = tx.Days,
                GoogleProductId = tx.GoogleProductId,
                GoogleBasePlanId = tx.GoogleBasePlanId,
                GooglePurchaseToken = token,
                GoogleOrderId = lineItem.LatestSuccessfulOrderId,
                CreatedAt = DateTime.UtcNow,
            });
        }

        await _subs.SyncGooglePlayEntitlementAsync(
            tx.UserId, tx.Grade, subjects, token, endDate, autoRenewing, tx.AmountInPaise, ct);

        // A plan change (e.g. weekly → monthly) replaces the old Google Play purchase.
        if (firstGrant && !string.IsNullOrEmpty(purchase.LinkedPurchaseToken))
        {
            var replaced = await _db.Subscriptions
                .Where(s => s.GooglePurchaseToken == purchase.LinkedPurchaseToken && s.EndDate > DateTime.UtcNow)
                .ToListAsync(ct);
            foreach (var row in replaced)
            {
                row.EndDate = DateTime.UtcNow;
                row.IsAutoRenewing = false;
            }
            await _db.SaveChangesAsync(ct);
        }

        if (hasAccess && purchase.AcknowledgementState == "ACKNOWLEDGEMENT_STATE_PENDING")
        {
            // Google refunds unacknowledged purchases after 3 days.
            await _play.AcknowledgeAsync(lineItem.ProductId, token, ct);
        }

        var granted = hasAccess
            ? new SyncResult(SyncOutcome.Granted, tx.PlanName, endDate)
            : new SyncResult(SyncOutcome.NotActive);

        if (!firstGrant)
            return granted;

        return granted with
        {
            AfterCommit = async () =>
            {
                SendReceiptInBackground(tx, subjects);
                await _subs.CancelSupersededRazorpayRenewalsAsync(
                    _pricing, _log, tx.UserId, tx.Grade, subjects, keepSubscriptionId: null, ct);
            }
        };
    }

    private void SendReceiptInBackground(PaymentTransaction tx, List<string> subjects)
    {
        var scopeFactory = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var userId = tx.UserId;
        var plan = tx.PlanName ?? "";
        var amount = tx.AmountInPaise;
        var grade = tx.Grade;
        var orderId = tx.GoogleOrderId;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var user = await db.Users.FindAsync(userId);
                if (user == null) return;
                var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
                await email.SendAdminPurchaseAlertAsync(Provider, user.Email, user.FullName, plan, amount, grade, subjects, orderId);
                await email.SendSubscriptionReceiptAsync(user.Email, user.FullName ?? "User", plan, amount, subjects);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Google Play receipt email failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// When GooglePlay:RtdnAudience is set, require the OIDC token Pub/Sub attaches to push requests
    /// (and, if set, that it was minted for GooglePlay:RtdnServiceAccountEmail).
    /// </summary>
    private async Task<bool> IsAuthenticPubSubPushAsync()
    {
        var audience = _config["GooglePlay:RtdnAudience"];
        if (string.IsNullOrWhiteSpace(audience))
            return true;

        var header = Request.Headers.Authorization.FirstOrDefault();
        if (header == null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(
                header["Bearer ".Length..],
                new GoogleJsonWebSignature.ValidationSettings { Audience = new[] { audience } });
            var expectedEmail = _config["GooglePlay:RtdnServiceAccountEmail"];
            return string.IsNullOrWhiteSpace(expectedEmail) ||
                   (payload.EmailVerified && string.Equals(payload.Email, expectedEmail, StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidJwtException ex)
        {
            _log.LogWarning("Rejected Google Play RTDN push with invalid token: {Message}", ex.Message);
            return false;
        }
    }
}

public class GooglePlayVerifyRequest
{
    public string PurchaseToken { get; set; } = "";
}

public class GooglePlayAbandonRequest
{
    public string TransactionId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? Code { get; set; }
    public string? Message { get; set; }
}

public class PubSubPushEnvelope
{
    public PubSubMessage? Message { get; set; }
    public string? Subscription { get; set; }
}

public class PubSubMessage
{
    public string? Data { get; set; }
    public string? MessageId { get; set; }
}
