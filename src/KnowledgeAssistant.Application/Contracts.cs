using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Application;

public sealed record AskRequest(string Question, int? Limit = null, IReadOnlyList<ConversationTurn>? History = null);
public sealed record ConversationTurn(string Question, string Answer);
public sealed record SourceReference(Guid DocumentId, string Name);
public sealed record AskResponse(string Answer, IReadOnlyList<SourceReference> Sources, string Outcome);

/// <summary>
/// History is caller-supplied context for resolving references ("that policy"). It is never
/// evidence: retrieval and generation still depend on freshly authorized chunks only.
/// </summary>
public sealed record LlmRequest(
    string Question,
    IReadOnlyList<RetrievedChunk> Context,
    string PromptVersion,
    IReadOnlyList<ConversationTurn>? History = null)
{
    public string BuildPrompt() => RagPromptBuilder.Build(this);
}
public sealed record LlmResponse(string Answer, string Model);

/// <summary>
/// Detailed result used by the API and by the deterministic evaluation runner. Candidate
/// documents are what the vector store returned; authorized documents are what survived the
/// authoritative PostgreSQL ACL recheck.
/// </summary>
public sealed record RagResult(
    string Answer,
    IReadOnlyList<SourceReference> Sources,
    string Outcome,
    IReadOnlyList<Guid> CandidateDocumentIds,
    IReadOnlyList<Guid> AuthorizedDocumentIds,
    IReadOnlyList<RetrievedChunk> AuthorizedChunks,
    int RetrievedChunkCount,
    int AuthorizedChunkCount);

public sealed record PrincipalSummary(PrincipalType PrincipalType, string PrincipalId, int GrantCount);
public sealed record UploadedDocument(DocumentRecord Document, bool Created);

public sealed record DocumentAclPayload(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants);
public sealed record DocumentDeletedPayload(string TenantId, Guid DocumentId);

public interface IDocumentRepository
{
    Task<IReadOnlyList<DocumentRecord>> ListReadableAsync(AccessScope scope, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ListAllAsync(string tenantId, CancellationToken ct);
    Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(IEnumerable<Guid> documentIds, CancellationToken ct);
    Task<DocumentRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> GetManyAsync(IEnumerable<Guid> ids, string tenantId, CancellationToken ct);
    Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct);
    Task SaveAsync(DocumentRecord document, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ClaimPendingAsync(int max, CancellationToken ct);
    Task RequeueStaleProcessingAsync(DateTimeOffset olderThan, CancellationToken ct);
    Task RequeueFailedAsync(DateTimeOffset olderThan, int maxAttempts, CancellationToken ct);
    Task<bool> TryTransitionStateAsync(Guid id, string tenantId, DocumentState expectedState, int expectedAttempts,
        DocumentState state, string? failureReason, CancellationToken ct);
    Task ReplaceGrantsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct);
    Task DeleteAsync(Guid id, string tenantId, CancellationToken ct);
    Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(string tenantId, CancellationToken ct);
}

public interface IVectorSearch
{
    Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct);
}

/// <summary>Ranks only passages that have already passed the authoritative tenant and ACL check.</summary>
public interface IChunkReranker
{
    IReadOnlyList<RetrievedChunk> Rerank(string question, IReadOnlyList<RetrievedChunk> candidates, int limit);
}

public interface IVectorAclWriter
{
    Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct);
    Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct);
}

public interface IVectorIndexWriter
{
    Task EnsureCollectionAsync(CancellationToken ct);
    Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct);
    Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct);
}

public interface IEmbeddingClient
{
    string ModelId { get; }
    int Dimensions { get; }
    Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct);
    async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, bool isQuery, CancellationToken ct)
    {
        var vectors = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
            vectors[i] = await EmbedAsync(texts[i], isQuery, ct);
        return vectors;
    }
}

public interface ILlmClient
{
    Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct);
}

public interface IDocumentStorage
{
    Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct);
    Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct);
    Task DeleteAsync(string storageKey, CancellationToken ct);
}

public interface IDocumentTextExtractor
{
    bool Supports(string fileName);
    Task<string> ExtractAsync(Stream content, string fileName, CancellationToken ct);
}

public interface ITextChunker
{
    IReadOnlyList<string> Chunk(string text);
}

public interface IOutboxStore
{
    Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct);
    Task MarkProcessedAsync(Guid id, CancellationToken ct);
    Task MarkFailedAsync(Guid id, string error, DateTimeOffset nextAttemptAt, CancellationToken ct);
}
