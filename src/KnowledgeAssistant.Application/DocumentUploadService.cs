using System.Security.Cryptography;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Validates, hashes and stores an uploaded document, then creates a durable Pending row.
/// The worker claims the row and performs extraction/embedding asynchronously.
/// </summary>
public sealed class DocumentUploadService(
    IDocumentRepository documents,
    IDocumentStorage storage,
    TimeProvider clock,
    IOptions<IngestionOptions> options,
    ILogger<DocumentUploadService> logger)
{
    public async Task<UploadedDocument> UploadAsync(
        string tenantId,
        string fileName,
        string? department,
        string? contentType,
        Stream content,
        long declaredLength,
        CancellationToken ct)
    {
        var safeName = Path.GetFileName(fileName).Trim();
        if (string.IsNullOrWhiteSpace(safeName) || safeName.Length > 512)
            throw new DocumentValidationException("A valid file name is required.");
        if (safeName is "." or "..")
            throw new DocumentValidationException("A valid file name is required.");

        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        var allowed = options.Value.AllowedExtensions.Select(e => e.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        if (!allowed.Contains(extension))
            throw new DocumentValidationException($"Unsupported document type '{extension}'.");

        var normalizedDepartment = string.IsNullOrWhiteSpace(department) ? "General" : department.Trim();
        if (normalizedDepartment.Length > 128)
            throw new DocumentValidationException("Department must be 128 characters or fewer.");

        var maxBytes = options.Value.MaxFileBytes;
        if (declaredLength > maxBytes)
            throw new DocumentValidationException($"Document exceeds the {maxBytes} byte limit.");

        var (buffer, hash, length) = await ReadBoundedAsync(content, maxBytes, ct);

        var existing = await documents.FindByContentHashAsync(tenantId, hash, ct);
        if (existing is not null)
        {
            RagTelemetry.IngestionDocuments.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
            return new UploadedDocument(existing, false);
        }

        var id = Guid.NewGuid();
        var storageKey = await storage.SaveAsync(tenantId, id, safeName, buffer, ct);
        var now = clock.GetUtcNow();
        var document = new DocumentRecord(
            id,
            tenantId,
            safeName,
            normalizedDepartment,
            storageKey,
            DocumentState.Pending,
            now,
            string.IsNullOrWhiteSpace(contentType) ? GuessContentType(extension) : contentType,
            length,
            hash,
            null,
            0,
            now);

        try
        {
            await documents.SaveAsync(document, ct);
        }
        catch
        {
            // Do not leave an orphaned file when the authoritative row cannot be created.
            try { await storage.DeleteAsync(storageKey, CancellationToken.None); } catch { }
            throw;
        }

        RagTelemetry.IngestionDocuments.Add(1, new KeyValuePair<string, object?>("outcome", "accepted"));
        logger.LogInformation("Document {DocumentId} accepted for ingestion ({SizeBytes} bytes)", id, length);
        return new UploadedDocument(document, true);
    }

    private static async Task<(MemoryStream Buffer, string Hash, long Length)> ReadBoundedAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new DocumentValidationException($"Document exceeds the {maxBytes} byte limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        if (total == 0)
            throw new DocumentValidationException("The uploaded document is empty.");
        buffer.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(buffer, ct)).ToLowerInvariant();
        buffer.Position = 0;
        return (buffer, hash, total);
    }

    private static string GuessContentType(string extension) => extension switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".md" => "text/markdown",
        _ => "text/plain"
    };
}
