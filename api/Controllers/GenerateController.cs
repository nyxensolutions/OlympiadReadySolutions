using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OlympiadReady.Api.Models;
using OlympiadReady.Api.Services;

namespace OlympiadReady.Api.Controllers;

[ApiController]
[Route("api/generate")]
public class GenerateController : ControllerBase
{
    private readonly QuestionBankService _bank;
    private readonly UserService _users;
    private readonly SubscriptionService _subs;
    private readonly ILogger<GenerateController> _log;

    public GenerateController(QuestionBankService bank, UserService users, SubscriptionService subs, ILogger<GenerateController> log)
    {
        _bank = bank;
        _users = users;
        _subs = subs;
        _log = log;
    }

    /// <summary>
    /// Quick Test: 5 questions from the bank, auth required, 5 lifetime uses per user.
    /// Explanations are always locked — use this as a free taste, upgrade for full access.
    /// </summary>
    [HttpPost("quick-test")]
    [Authorize]
    public async Task<IActionResult> QuickTest([FromBody] PreviewRequest req, CancellationToken ct)
    {
        var user = await _users.GetOrSyncAsync(User, ct);

        bool canTake = await _subs.CanTakeQuickTestAsync(user.UserId, ct);
        if (!canTake)
        {
            return StatusCode(StatusCodes.Status402PaymentRequired, new
            {
                code = "QUICK_TEST_LIMIT",
                message = $"You have used all {SubscriptionService.GlobalFreeQuickTestsLimit} free Quick Tests. Upgrade to unlock unlimited practice.",
                upgrade = true
            });
        }

        try
        {
            var (canonicalSubject, recognized) = SubjectNormalizer.Normalize(req.Subject);
            var subject = recognized ? canonicalSubject! : req.Subject;

            // Mix: 2 Foundation + 2 Advanced + 1 Olympiad (or fallback to any 5)
            var qF = await _bank.TryGetRandomAsync(subject, req.Grade, "Foundation", 2, null, ct) ?? new();
            var qA = await _bank.TryGetRandomAsync(subject, req.Grade, "Advanced", 2, null, ct) ?? new();
            var qO = await _bank.TryGetRandomAsync(subject, req.Grade, "Olympiad", 1, null, ct) ?? new();

            var questions = qF.Concat(qA).Concat(qO).ToList();
            if (questions.Count < 5)
                questions = await _bank.TryGetRandomAsync(subject, req.Grade, null, 5, null, ct) ?? questions;

            if (questions.Count == 0)
                return Problem("No questions found for this subject and grade.", statusCode: 404);

            // Atomic increment — gate is re-checked inside the UPDATE to prevent races
            bool recorded = await _subs.RecordQuickTestUsageAsync(user.UserId, ct);
            if (!recorded)
            {
                return StatusCode(StatusCodes.Status402PaymentRequired, new
                {
                    code = "QUICK_TEST_LIMIT",
                    message = $"You have used all {SubscriptionService.GlobalFreeQuickTestsLimit} free Quick Tests. Upgrade to unlock unlimited practice.",
                    upgrade = true
                });
            }

            // Reload counter for response
            var updatedUser = await _users.GetOrSyncAsync(User, ct);

            // Explanations are always locked for Quick Tests
            foreach (var q in questions) q.Explanation = "";

            return Ok(new
            {
                questions,
                explanationsLocked = true,
                quickTestsUsed = updatedUser.QuickTestsUsed,
                quickTestsLimit = SubscriptionService.GlobalFreeQuickTestsLimit
            });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Quick test generation failed");
            return Problem(ex.Message, statusCode: 500);
        }
    }

    /// <summary>Open endpoint: generates sample questions from the DB, no auth required.</summary>
    [HttpPost("preview")]
    public async Task<ActionResult<List<Question>>> Preview(
        [FromBody] PreviewRequest req, CancellationToken ct)
    {
        try
        {
            // Normalize subject names using SubjectNormalizer
            var (canonicalSubject, recognized) = SubjectNormalizer.Normalize(req.Subject);
            var subject = recognized ? canonicalSubject! : req.Subject;

            // Fetch a mixed difficulty paper: 1 Foundation, 2 Advanced, 2 Olympiad
            var qFoundation = await _bank.TryGetRandomAsync(subject, req.Grade, "Foundation", 1, null, ct) ?? new List<Question>();
            var qAdvanced = await _bank.TryGetRandomAsync(subject, req.Grade, "Advanced", 2, null, ct) ?? new List<Question>();
            var qOlympiad = await _bank.TryGetRandomAsync(subject, req.Grade, "Olympiad", 2, null, ct) ?? new List<Question>();

            var questions = new List<Question>();
            questions.AddRange(qFoundation);
            questions.AddRange(qAdvanced);
            questions.AddRange(qOlympiad);

            if (questions.Count < 5)
            {
                // Fall back to just fetching any 5 random questions if the exact mix isn't fully available
                questions = await _bank.TryGetRandomAsync(subject, req.Grade, null, 5, null, ct) ?? new List<Question>();
            }

            if (questions == null || !questions.Any())
            {
                return Problem("No questions found for this subject and grade.", statusCode: 404);
            }

            return Ok(questions);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Preview generation failed");
            return Problem(ex.Message, statusCode: 500);
        }
    }
}
