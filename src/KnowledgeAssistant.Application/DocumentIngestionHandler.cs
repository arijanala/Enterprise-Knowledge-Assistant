using System.Diagnostics;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Durable ingestion pipeline: extract text, chunk, embed and replace the document's vector
/// points. The document state is only set to Ready after Qdrant acknowledges the upsert.
/// </summary>
public sealed class DocumentIngestionHandler(
    IDocumentRepository documents,
    IDocumentStorage storage,
    IDocumentTextExtractor extractor,
    ITextChunker chunker,
    IEmbeddingClient embeddings,
    IVectorIndexWriter vectorIndex,
    IOptions<IngestionOptions> options,
    ILogger<DocumentIngestionHandler> logger)
{
    public async Task IngestAsync(DocumentRecord document, CancellationToken ct)
    {
        using var activity = RagTelemetry.ActivitySource.StartActivity("ingestion.document");
        activity?.SetTag("tenant.id", document.TenantId);
        activity?.SetTag("document.id", document.Id);
        activity?.SetTag("document.size_bytes", document.SizeBytes);

        try
        {
            if (!extractor.Supports(document.Name))
                throw new DocumentValidationException($"No text extractor supports '{Path.GetExtension(document.Name)}'.");

            await using var content = await storage.OpenReadAsync(document.StorageKey, ct);
            var text = await extractor.ExtractAsync(content, document.Name, ct);
            if (string.IsNullOrWhiteSpace(text))
                throw new DocumentValidationException("No extractable text was found in the document.");

            var chunks = chunker.Chunk(text);
            if (chunks.Count == 0)
                throw new DocumentValidationException("The document did not produce any chunks.");
            if (chunks.Count > options.Value.MaxChunksPerDocument)
                throw new DocumentValidationException($"The document produced more than {options.Value.MaxChunksPerDocument} chunks.");

            var vectors = new DocumentChunk[chunks.Count];
            var batchSize = Math.Clamp(options.Value.EmbeddingBatchSize, 1, 64);
            var batches = Enumerable.Range(0, chunks.Count).Chunk(batchSize).ToArray();
            await Parallel.ForEachAsync(
                batches,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Value.EmbeddingConcurrency), CancellationToken = ct },
                async (batch, token) =>
                {
                    var inputs = batch.Select(index => chunks[index]).ToArray();
                    var batchVectors = await embeddings.EmbedBatchAsync(inputs, isQuery: false, token);
                    for (var i = 0; i < batch.Length; i++)
                    {
                        var index = batch[i];
                        vectors[index] = new DocumentChunk(index, chunks[index], batchVectors[i]);
                    }
                });

            var preUpsert = await documents.GetAsync(document.Id, document.TenantId, ct);
            if (preUpsert is null || preUpsert.State != DocumentState.Processing || preUpsert.Attempts != document.Attempts)
            {
                logger.LogInformation("Skipping vector upsert for document {DocumentId}; lease or lifecycle state changed", document.Id);
                return;
            }

            var grants = await documents.GetGrantsAsync([document.Id], ct);
            await vectorIndex.ReplaceDocumentChunksAsync(document, grants, vectors, ct);
            var transitioned = await documents.TryTransitionStateAsync(document.Id, document.TenantId,
                DocumentState.Processing, document.Attempts, DocumentState.Ready, null, ct);
            if (!transitioned)
            {
                var current = await documents.GetAsync(document.Id, document.TenantId, ct);
                if (current is null || current.State == DocumentState.Deleting)
                    await vectorIndex.DeleteDocumentAsync(document.TenantId, document.Id, ct);
                throw new InvalidOperationException("The ingestion lease expired or the document changed before ingestion could complete.");
            }

            RagTelemetry.IngestionDocuments.Add(1, new KeyValuePair<string, object?>("outcome", "ready"));
            RagTelemetry.IngestedChunks.Record(vectors.Length, new KeyValuePair<string, object?>("tenant.id", document.TenantId));
            logger.LogInformation("Document {DocumentId} ingested with {ChunkCount} chunks", document.Id, vectors.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = $"{ex.GetType().Name}: {ex.Message}";
            if (reason.Length > 500) reason = reason[..500];
            try
            {
                await documents.TryTransitionStateAsync(document.Id, document.TenantId,
                    DocumentState.Processing, document.Attempts, DocumentState.Failed, reason, CancellationToken.None);
            }
            catch (Exception stateEx)
            {
                logger.LogError(stateEx, "Failed to persist failure state for document {DocumentId}", document.Id);
            }

            RagTelemetry.IngestionDocuments.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            logger.LogError(ex, "Document {DocumentId} ingestion failed", document.Id);
            throw;
        }
    }
}
