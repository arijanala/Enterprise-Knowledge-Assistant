using KnowledgeAssistant.Ui.Models;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[AllowAnonymous]
public sealed class IndexModel(ApiClient api) : PageModel
{
    public IReadOnlyList<DocumentDto> Documents { get; private set; } = [];
    public string? ErrorMessage { get; private set; }
    public bool IsSignedIn => User.Identity?.IsAuthenticated == true;
    public bool IsAdministrator => User.IsInRole("administrator");
    public int ReadyCount => Documents.Count(document => string.Equals(document.State, "Ready", StringComparison.OrdinalIgnoreCase));
    public int DepartmentCount => Documents.Select(document => document.Department).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn)
            return Page();

        try
        {
            Documents = await api.GetDocumentsAsync(cancellationToken);
        }
        catch (SessionExpiredException)
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
        }

        return Page();
    }
}
