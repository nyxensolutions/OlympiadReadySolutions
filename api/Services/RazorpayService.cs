using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace OlympiadReady.Api.Services;

public class RazorpayService
{
    public record PlanConfig(int AmountInPaise, string Currency, int Days, string DisplayName);

    public record OrderResult(string OrderId, int AmountInPaise, string Currency);

    private readonly HttpClient _http;
    private readonly ILogger<RazorpayService> _log;
    private readonly string _keyId;
    private readonly string _keySecret;
    private readonly string _webhookSecret;
    private readonly Dictionary<string, PlanConfig> _plans;

    public RazorpayService(HttpClient http, IConfiguration config, ILogger<RazorpayService> log)
    {
        _http = http;
        _log = log;
        _keyId = config["Razorpay:KeyId"] ?? "";
        _keySecret = config["Razorpay:KeySecret"] ?? "";
        _webhookSecret = config["Razorpay:WebhookSecret"] ?? "";
        _plans = LoadPlans(config);

        if (!string.IsNullOrEmpty(_keyId) && !string.IsNullOrEmpty(_keySecret))
        {
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_keyId}:{_keySecret}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", auth);
        }
    }

    public string KeyId => _keyId;
    public string WebhookSecret => _webhookSecret;

    public bool IsConfigured =>
        !string.IsNullOrEmpty(_keyId) && !string.IsNullOrEmpty(_keySecret);

    public PlanConfig GetPlan(string planName)
    {
        if (!_plans.TryGetValue(planName, out var p))
            throw new ArgumentException($"Unknown plan '{planName}'.");
        return p;
    }

    // ── Subscription pricing ───────────────────────────────────────────────
    // Weekly = ₹49/subject/week (Exam Booster, 7 days, Razorpay weekly recurring).
    // Monthly = ₹129/subject/month, 10% off for 3+ subjects in one purchase.
    // Annual = monthly × 8, EXCEPT Champion (All Subjects) = fixed ₹3,999/yr.
    // Send "All" in subjects list to trigger the Champion flat tier.
    public (int AmountInPaise, string Currency, int Days, string DisplayName) CalculatePrice(string billingCycle, List<string> subjects)
    {
        var isAnnual  = string.Equals(billingCycle, "Annual",  StringComparison.OrdinalIgnoreCase);
        var isWeekly  = string.Equals(billingCycle, "Weekly",  StringComparison.OrdinalIgnoreCase);
        var isMonthly = !isAnnual && !isWeekly;

        // Champion not available on weekly — weekly is per-subject only
        if (subjects.Contains("All", StringComparer.OrdinalIgnoreCase))
        {
            if (isWeekly) throw new ArgumentException("Champion (All Subjects) is not available as a weekly plan.");
            int amount = isAnnual ? 399900 : 64900;
            string champLabel = isAnnual ? "Annual" : "Monthly";
            return (amount, "INR", isAnnual ? 365 : 30, $"Champion — All Subjects · {champLabel}");
        }

        int count = subjects.Count > 0 ? subjects.Count : 1;

        // Weekly Exam Booster: ₹49/subject/week, no multi-subject discount
        if (isWeekly)
        {
            int weeklyRupees = 49 * count;
            string subjectLabelW = count == 1 ? subjects[0] : $"{count} Subjects";
            return (weeklyRupees * 100, "INR", 7, $"{subjectLabelW} · Weekly");
        }

        // Monthly / Annual: ₹129/subject/month, 10% off for 3+
        const decimal pricePerSubject = 129m;
        decimal multiplier = count >= 3 ? 0.90m : 1.0m;

        int monthlyRupees = (int)Math.Ceiling(count * pricePerSubject * multiplier);
        int monthlyPaise  = monthlyRupees * 100;
        int amount2       = isAnnual ? monthlyPaise * 8 : monthlyPaise;

        string discount     = count >= 3 ? " (10% off)" : "";
        string subjectLabel = count == 1 ? subjects[0] : $"{count} Subjects{discount}";
        string cycleLabel   = isAnnual ? "Annual" : "Monthly";
        return (amount2, "INR", isAnnual ? 365 : 30, $"{subjectLabel} · {cycleLabel}");
    }

    // ── Per-PDF batch pricing helpers ─────────────────────────────────────
    // 1-2 PDFs: ₹29 · 3-5: ₹25 · 6+: ₹20
    public static int PdfUnitPriceInPaise(int count) => count switch
    {
        <= 2 => 2900,
        <= 5 => 2500,
        _    => 2000
    };

    public static int PdfBatchTotalInPaise(int count) => PdfUnitPriceInPaise(count) * count;

    public async Task<OrderResult> CreateDynamicOrderAsync(
        int amountInPaise, string currency, string planName, Guid userId, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Razorpay credentials are not configured.");

        var receipt = $"or_{userId.ToString("N")[..16]}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var payload = new
        {
            amount = amountInPaise,
            currency,
            receipt,
            notes = new { userId = userId.ToString(), plan = planName }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.razorpay.com/v1/orders");
        req.Content = JsonContent.Create(payload);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogError("Razorpay dynamic order create failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<RazorpayOrderResponse>(body)
            ?? throw new InvalidOperationException("Empty Razorpay order response");

        return new OrderResult(parsed.Id, parsed.Amount, parsed.Currency);
    }

    public async Task<string> CreateDynamicPlanAsync(
        int amountInPaise, string currency, string intervalPeriod, string planName, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Razorpay credentials are not configured.");

        var payload = new
        {
            period = intervalPeriod.ToLowerInvariant(), // "monthly" or "yearly"
            interval = 1,
            item = new
            {
                name = planName,
                amount = amountInPaise,
                currency = currency,
                description = planName
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.razorpay.com/v1/plans");
        req.Content = JsonContent.Create(payload);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogError("Razorpay plan create failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<RazorpayPlanResponse>(body)
            ?? throw new InvalidOperationException("Empty Razorpay plan response");

        return parsed.Id;
    }

    public async Task<string> CreateSubscriptionAsync(
        string planId, Guid userId, string planName, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Razorpay credentials are not configured.");

        var payload = new
        {
            plan_id = planId,
            total_count = 120, // max allowed by razorpay or arbitrary large number for indefinite
            customer_notify = 1,
            notes = new { userId = userId.ToString(), plan = planName }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.razorpay.com/v1/subscriptions");
        req.Content = JsonContent.Create(payload);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogError("Razorpay subscription create failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<RazorpaySubscriptionResponse>(body)
            ?? throw new InvalidOperationException("Empty Razorpay subscription response");

        return parsed.Id;
    }

    public async Task CancelSubscriptionAsync(string subscriptionId, CancellationToken ct = default)
    {
        if (!IsConfigured) return;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.razorpay.com/v1/subscriptions/{subscriptionId}/cancel");
        // cancellation can accept a payload with cancel_at_cycle_end: 1, but by default it cancels immediately?
        // Let's set cancel_at_cycle_end to 0 to stop future billing, they keep access in DB.
        req.Content = JsonContent.Create(new { cancel_at_cycle_end = 0 }); 
        using var res = await _http.SendAsync(req, ct);
        
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            _log.LogError("Razorpay subscription cancel failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }
    }

    public async Task<OrderResult> CreatePdfOrderAsync(
        int grade, string subject, Guid userId, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Razorpay credentials are not configured.");

        const int amountInPaise = 2900; // ₹29
        var receipt = $"pdf_{userId.ToString("N")[..12]}_{grade}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var payload = new
        {
            amount = amountInPaise,
            currency = "INR",
            receipt,
            notes = new { userId = userId.ToString(), grade = grade.ToString(), subject }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.razorpay.com/v1/orders");
        req.Content = JsonContent.Create(payload);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogError("Razorpay PDF order failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<RazorpayOrderResponse>(body)
            ?? throw new InvalidOperationException("Empty Razorpay PDF order response");

        return new OrderResult(parsed.Id, parsed.Amount, parsed.Currency);
    }

    public async Task<OrderResult> CreateBatchPdfOrderAsync(
        int pdfCount, int totalAmountInPaise, Guid userId, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Razorpay credentials are not configured.");

        var receipt = $"pdfb_{userId.ToString("N")[..12]}_{pdfCount}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var payload = new
        {
            amount  = totalAmountInPaise,
            currency = "INR",
            receipt,
            notes = new { userId = userId.ToString(), type = "pdf_batch", count = pdfCount.ToString() }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.razorpay.com/v1/orders");
        req.Content = JsonContent.Create(payload);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogError("Razorpay batch PDF order failed {Status}: {Body}", res.StatusCode, body);
            throw new HttpRequestException($"Razorpay error {(int)res.StatusCode}: {body}");
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<RazorpayOrderResponse>(body)
            ?? throw new InvalidOperationException("Empty Razorpay batch PDF order response");

        return new OrderResult(parsed.Id, parsed.Amount, parsed.Currency);
    }

    public bool VerifySignature(string orderId, string paymentId, string signature)
    {
        if (string.IsNullOrEmpty(_keySecret)) return false;
        var payload = $"{orderId}|{paymentId}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_keySecret));
        var computed = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computed),
            Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant()));
    }

    public bool VerifySubscriptionSignature(string subscriptionId, string paymentId, string signature)
    {
        if (string.IsNullOrEmpty(_keySecret)) return false;
        var payload = $"{paymentId}|{subscriptionId}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_keySecret));
        var computed = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computed),
            Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant()));
    }

    private static Dictionary<string, PlanConfig> LoadPlans(IConfiguration config)
    {
        var section = config.GetSection("Razorpay:Plans");
        var dict = new Dictionary<string, PlanConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren())
        {
            dict[child.Key] = new PlanConfig(
                AmountInPaise: int.TryParse(child["AmountInPaise"], out var a) ? a : 0,
                Currency: child["Currency"] ?? "INR",
                Days: int.TryParse(child["Days"], out var d) ? d : 30,
                DisplayName: child["DisplayName"] ?? child.Key);
        }
        return dict;
    }

    private class RazorpayOrderResponse
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("amount")] public int Amount { get; set; }
        [JsonPropertyName("currency")] public string Currency { get; set; } = "INR";
    }

    private class RazorpayPlanResponse
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
    }

    private class RazorpaySubscriptionResponse
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
    }
}
