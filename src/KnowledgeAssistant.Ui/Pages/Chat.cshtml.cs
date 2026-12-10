using System.Text.Json;
using KnowledgeAssistant.Ui.Models;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[Authorize]
public sealed class ChatModel(ApiClient api) : PageModel
{
    public const int RestoredMessageCount = 20;
    public const int MaxHistoryTurns = 3;

    [BindProperty]
    public string Question { get; set; } = string.Empty;

    /// <summary>
    /// Prior turns rendered by the browser. They are re-validated and bounded by the API; the
    /// UI only sends the last few so a long conversation does not grow the request forever.
    /// </summary>
    [BindProperty]
    public List<ConversationTurnDto> History { get; set; } = [];

    public IReadOnlyList<ChatTurnDto> Recent { get; private set; } = [];
    public string? ErrorMessage { get; private set; }

    /// <summary>Turns the browser should send with the next question for follow-up resolution.</summary>
    public IReadOnlyList<ConversationTurnDto> HistorySeed => Recent
        .Where(turn => turn.Outcome == "answered" &&
                       !string.IsNullOrWhiteSpace(turn.Question) &&
                       !string.IsNullOrWhiteSpace(turn.Answer))
        .TakeLast(MaxHistoryTurns)
        .Select(turn => new ConversationTurnDto(turn.Question.Trim(), turn.Answer.Trim()))
        .ToArray();

    public string HistorySeedJson => JsonSerializer.Serialize(HistorySeed);

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var turns = await api.GetChatHistoryAsync(RestoredMessageCount, cancellationToken);
            // The API returns newest first for paging; a conversation renders oldest first.
            Recent = turns.OrderBy(turn => turn.CreatedAt).ToArray();
        }
        catch (SessionExpiredException)
        {
            return await SignInAgainAsync();
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAskAsync(CancellationToken cancellationToken)
    {
        var question = (Question ?? string.Empty).Trim();
        if (question.Length == 0)
            return new JsonResult(new { error = "Enter a question first." }) { StatusCode = StatusCodes.Status400BadRequest };

        try
        {
            var history = History
                .Where(turn => !string.IsNullOrWhiteSpace(turn.Question) && !string.IsNullOrWhiteSpace(turn.Answer))
                .Select(turn => new ConversationTurnDto(turn.Question.Trim(), turn.Answer.Trim()))
                .TakeLast(MaxHistoryTurns)
                .ToArray();
            var response = await api.AskAsync(question, history, cancellationToken);
            return new JsonResult(new
            {
                answer = response.Answer,
                outcome = response.Outcome,
                sources = response.Sources
            });
        }
        catch (SessionExpiredException)
        {
            return new JsonResult(new
            {
                error = "Your sign-in session expired. Refresh the page and sign in again.",
                signIn = Url.Page("/SignIn")
            })
            { StatusCode = StatusCodes.Status401Unauthorized };
        }
        catch (ApiException ex)
        {
            return new JsonResult(new { error = ex.Message }) { StatusCode = ex.StatusCode };
        }
    }

    public async Task<IActionResult> OnPostFeedbackAsync(
        string question,
        string answer,
        string rating,
        string? comment,
        CancellationToken cancellationToken)
    {
        try
        {
            await api.SendFeedbackAsync(new FeedbackRequestDto(question, answer, rating, comment), cancellationToken);
            return new JsonResult(new { ok = true });
        }
        catch (SessionExpiredException)
        {
            return new JsonResult(new { error = "Your sign-in session expired." })
            { StatusCode = StatusCodes.Status401Unauthorized };
        }
        catch (ApiException ex)
        {
            return new JsonResult(new { error = ex.Message }) { StatusCode = ex.StatusCode };
        }
    }

    public async Task<IActionResult> OnPostClearHistoryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await api.ClearChatHistoryAsync(cancellationToken);
            TempData["Message"] = "Conversation history cleared.";
        }
        catch (SessionExpiredException)
        {
            return await SignInAgainAsync();
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
        }

        return RedirectToPage();
    }

    private async Task<IActionResult> SignInAgainAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/SignIn");
    }
}
