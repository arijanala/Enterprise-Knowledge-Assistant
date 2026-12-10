using KnowledgeAssistant.Ui.Models;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[Authorize(Roles = "administrator")]
public sealed class AdminModel(ApiClient api) : PageModel
{
    public const int PageSize = 10;

    public IReadOnlyList<AdminDocumentDto> Documents { get; private set; } = [];
    public IReadOnlyList<PrincipalDto> Principals { get; private set; } = [];
    public IReadOnlyList<AuditEntryDto> Audit { get; private set; } = [];
    public IReadOnlyList<FeedbackEntryDto> Feedback { get; private set; } = [];
    public string? ErrorMessage { get; private set; }
    public string? Query { get; private set; }
    public int Skip { get; private set; }
    public int TotalCount { get; private set; }
    public bool HasPrevious => Skip > 0;
    public bool HasNext => Skip + Documents.Count < TotalCount;
    public int PreviousSkip => Math.Max(0, Skip - PageSize);
    public int NextSkip => Skip + PageSize;

    public async Task<IActionResult> OnGetAsync(string? q, int skip, CancellationToken cancellationToken)
    {
        Query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        Skip = Math.Max(0, skip);
        try
        {
            var page = await api.GetAdminDocumentsAsync(Query, Skip, PageSize, cancellationToken);
            Documents = page.Items;
            TotalCount = page.TotalCount;
            Principals = await api.GetPrincipalsAsync(cancellationToken);
            Audit = await api.GetAuditAsync(100, cancellationToken);
            Feedback = await api.GetFeedbackAsync(50, cancellationToken);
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

    public async Task<IActionResult> OnPostPermissionsAsync(Guid id, string? grants, CancellationToken cancellationToken)
    {
        try
        {
            var permissions = GrantLineParser.Parse(grants);
            await api.SetPermissionsAsync(id, permissions, cancellationToken);
            TempData["Message"] = permissions.Count == 0
                ? "All grants removed. Only tenant administrators can read this document now."
                : $"Saved {permissions.Count} grant(s).";
        }
        catch (FormatException ex)
        {
            TempData["Error"] = ex.Message;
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

    public async Task<IActionResult> OnPostReindexAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await api.ReindexAsync(id, cancellationToken);
            TempData["Message"] = "Reindex queued.";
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

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await api.DeleteAsync(id, cancellationToken);
            TempData[deleted ? "Message" : "Error"] = deleted
                ? "Document deleted and removed from the index."
                : "The document was not found.";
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

    public static string FormatGrants(IReadOnlyList<GrantDto> grants) =>
        string.Join('\n', grants.Select(grant => $"{grant.PrincipalType}:{grant.PrincipalId}"));

    private async Task<IActionResult> SignInAgainAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/SignIn");
    }
}
