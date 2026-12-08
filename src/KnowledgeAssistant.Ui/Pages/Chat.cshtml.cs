using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[Authorize]
public sealed class ChatModel(ApiClient api) : PageModel
{
    [BindProperty]
    public string Question { get; set; } = string.Empty;

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAskAsync(CancellationToken cancellationToken)
    {
        var question = (Question ?? string.Empty).Trim();
        if (question.Length == 0)
            return new JsonResult(new { error = "Enter a question first." }) { StatusCode = StatusCodes.Status400BadRequest };

        try
        {
            var response = await api.AskAsync(question, cancellationToken);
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
}
