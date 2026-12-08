using KnowledgeAssistant.Ui.Models;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[Authorize]
public sealed class DocumentsModel(ApiClient api) : PageModel
{
    public IReadOnlyList<DocumentDto> Documents { get; private set; } = [];
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Documents = await api.GetDocumentsAsync(cancellationToken);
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

    public async Task<IActionResult> OnPostUploadAsync(
        IFormFile? file,
        string? department,
        CancellationToken cancellationToken)
    {
        if (!IsAdministrator)
            return Forbid();

        if (file is null || file.Length == 0)
        {
            TempData["Error"] = "Choose a PDF, DOCX, TXT or Markdown file to upload.";
            return RedirectToPage();
        }

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await api.UploadAsync(
                stream,
                file.FileName,
                file.ContentType ?? "application/octet-stream",
                department,
                cancellationToken);

            TempData["Message"] = result.Duplicate
                ? $"'{result.Document.Name}' is already in the corpus (duplicate content hash)."
                : $"Uploaded '{result.Document.Name}'. Ingestion is queued.";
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
        if (!IsAdministrator)
            return Forbid();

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

    public async Task<IActionResult> OnPostReindexAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!IsAdministrator)
            return Forbid();

        try
        {
            await api.ReindexAsync(id, cancellationToken);
            TempData["Message"] = "Reindex queued. The worker will rebuild the document chunks.";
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

    public async Task<IActionResult> OnGetDownloadAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var download = await api.DownloadAsync(id, cancellationToken);
            if (download is null)
                return NotFound();

            return File(download.Content, download.ContentType, download.FileName);
        }
        catch (SessionExpiredException)
        {
            return await SignInAgainAsync();
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage();
        }
    }

    private async Task<IActionResult> SignInAgainAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/SignIn");
    }
}
