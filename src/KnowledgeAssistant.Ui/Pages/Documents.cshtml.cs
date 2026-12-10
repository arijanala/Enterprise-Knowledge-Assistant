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
    public const int PageSize = 25;
    public const int MaxUploadBatch = 10;

    public IReadOnlyList<DocumentDto> Documents { get; private set; } = [];
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");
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
            var page = await api.GetDocumentsAsync(Query, Skip, PageSize, cancellationToken);
            Documents = page.Items;
            TotalCount = page.TotalCount;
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
        List<IFormFile>? files,
        string? department,
        CancellationToken cancellationToken)
    {
        if (!IsAdministrator)
            return Forbid();

        var uploads = (files ?? []).Where(file => file.Length > 0).ToArray();
        if (uploads.Length == 0)
        {
            TempData["Error"] = "Choose at least one PDF, DOCX, TXT or Markdown file to upload.";
            return RedirectToPage();
        }
        if (uploads.Length > MaxUploadBatch)
        {
            TempData["Error"] = $"Upload at most {MaxUploadBatch} files at a time.";
            return RedirectToPage();
        }

        var accepted = new List<string>();
        var failed = new List<string>();
        foreach (var file in uploads)
        {
            try
            {
                await using var stream = file.OpenReadStream();
                var result = await api.UploadAsync(
                    stream,
                    file.FileName,
                    file.ContentType ?? "application/octet-stream",
                    department,
                    cancellationToken);

                accepted.Add(result.Duplicate
                    ? $"'{result.Document.Name}' was already in the corpus."
                    : $"Queued '{result.Document.Name}'.");
            }
            catch (SessionExpiredException)
            {
                return await SignInAgainAsync();
            }
            catch (ApiException ex)
            {
                failed.Add($"{file.FileName}: {ex.Message}");
            }
        }

        if (accepted.Count > 0)
            TempData["Message"] = string.Join(" ", accepted);
        if (failed.Count > 0)
            TempData["Error"] = string.Join(" ", failed);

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
        var download = await TryDownloadAsync(id, cancellationToken);
        if (download is null)
            return NotFound();

        return File(download.Content, download.ContentType, download.FileName);
    }

    /// <summary>Opens the stored file inline so browsers render PDFs and text without downloading.</summary>
    public async Task<IActionResult> OnGetPreviewAsync(Guid id, CancellationToken cancellationToken)
    {
        var download = await TryDownloadAsync(id, cancellationToken);
        if (download is null)
            return NotFound();

        return File(download.Content, download.ContentType);
    }

    private async Task<DownloadDto?> TryDownloadAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return await api.DownloadAsync(id, cancellationToken);
        }
        catch (SessionExpiredException)
        {
            return null;
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return null;
        }
    }

    private async Task<IActionResult> SignInAgainAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/SignIn");
    }
}
