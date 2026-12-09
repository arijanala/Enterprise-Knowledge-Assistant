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
    private const string DeletingDuplicate =
        "A document with the same content is being deleted. Upload it again after the deletion completes.";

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

        await using var bufferTuple = await ReadBoundedBufferAsync(content, maxBytes, ct);
        var buffer = bufferTuple.Buffer;
        var hash = bufferTuple.Hash;
        var length = bufferTuple.Length;

        var existing = await documents.FindByContentHashAsync(tenantId, hash, ct);
        if (existing is not null)
        {
            // The (tenant, content hash) constraint still owns this hash until the deletion
            // commits, so a re-upload cannot succeed yet. Say that instead of failing later.
            if (existing.State == DocumentState.Deleting)
                throw new ConflictException(DeletingDuplicate);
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
            GuessContentType(extension),
            length,
            hash,
            null,
            0,
            now);

        try
        {
            await documents.SaveAsync(document, ct);
        }
        catch (ConflictException)
        {
            // Clean up the newly written file; another concurrent upload may have committed the same hash first.
            try { await storage.DeleteAsync(storageKey, CancellationToken.None); } catch { }
            var concurrent = await documents.FindByContentHashAsync(tenantId, hash, ct);
            if (concurrent is not null)
            {
                if (concurrent.State == DocumentState.Deleting)
                    throw new ConflictException(DeletingDuplicate);
                RagTelemetry.IngestionDocuments.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
                return new UploadedDocument(concurrent, false);
            }
            throw;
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

    private sealed class BoundedUploadBuffer(MemoryStream buffer, string hash, long length) : IAsyncDisposable
    {
        public MemoryStream Buffer { get; } = buffer;
        public string Hash { get; } = hash;
        public long Length { get; } = length;
        public ValueTask DisposeAsync() => Buffer.DisposeAsync();
    }

    private static async Task<BoundedUploadBuffer> ReadBoundedBufferAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        try
        {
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
            return new BoundedUploadBuffer(buffer, hash, total);
        }
        catch
        {
            await buffer.DisposeAsync();
            throw;
        }
    }

    private static string GuessContentType(string extension) => extension switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".md" => "text/markdown",
        _ => "text/plain"
    };
}
