using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Application;

public sealed record AskRequest(string Question, int? Limit = null, IReadOnlyList<ConversationTurn>? History = null);
public sealed record ConversationTurn(string Question, string Answer);
/// <summary>
/// Citations point at the exact passages used for an answer. Snippet and ChunkIndex let the UI
/// show evidence instead of only a document name; older callers can still construct the record
/// with just the document id and name.
/// </summary>
public sealed record SourceReference(Guid DocumentId, string Name, string? Snippet = null, int? ChunkIndex = null);
public sealed record AskResponse(string Answer, IReadOnlyList<SourceReference> Sources, string Outcome);

/// <summary>Optional quality signal attached to an answer. Ratings are "up" or "down".</summary>
public sealed record AnswerFeedback(string Question, string Answer, string Rating, string? Comment);
public sealed record FeedbackEntry(Guid Id, string UserId, string Question, string Answer, string Rating, string? Comment, DateTimeOffset CreatedAt);

/// <summary>Append-only administrative audit event. Details never contain document or answer text.</summary>
public sealed record AuditEntry(Guid Id, string ActorId, string Action, string ResourceType, string? ResourceId, string? Detail, string? CorrelationId, DateTimeOffset CreatedAt);
public sealed record ChatTurnRecord(Guid Id, string Question, string Answer, string Outcome, DateTimeOffset CreatedAt);

/// <summary>One page of documents plus the unpaged match count for a pager.</summary>
public sealed record DocumentPage(IReadOnlyList<DocumentRecord> Items, int TotalCount);

public static class DocumentPaging
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;

    public static (int Skip, int Take) Normalize(int? skip, int? take) =>
        (Math.Max(0, skip ?? 0), Math.Clamp(take ?? DefaultPageSize, 1, MaxPageSize));

    public static IReadOnlyList<DocumentRecord> Filter(IEnumerable<DocumentRecord> documents, string? query)
    {
        var term = query?.Trim();
        var all = documents as IReadOnlyList<DocumentRecord> ?? documents.ToArray();
        if (string.IsNullOrEmpty(term)) return all;
        return all.Where(d =>
                d.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Department.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}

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

    /// <summary>
    /// Paged, optionally filtered listing. The default keeps any repository (including in-memory
    /// and test doubles) working; the PostgreSQL adapter overrides it with a database-side query.
    /// </summary>
    async Task<DocumentPage> ListReadablePageAsync(
        AccessScope scope, string? query, bool onlyReady, int skip, int take, CancellationToken ct)
    {
        IReadOnlyList<DocumentRecord> matches = DocumentPaging.Filter(await ListReadableAsync(scope, ct), query);
        if (onlyReady) matches = matches.Where(d => d.IsRetrievable).ToArray();
        return new DocumentPage(matches.Skip(skip).Take(take).ToArray(), matches.Count);
    }

    async Task<DocumentPage> ListAllPageAsync(
        string tenantId, string? query, int skip, int take, CancellationToken ct)
    {
        var matches = DocumentPaging.Filter(await ListAllAsync(tenantId, ct), query);
        return new DocumentPage(matches.Skip(skip).Take(take).ToArray(), matches.Count);
    }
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

public interface IAuditLog
{
    Task RecordAsync(string tenantId, string actorId, string action, string resourceType, string? resourceId,
        string? detail, string? correlationId, CancellationToken ct);
    Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct);
    Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct);
}

public interface IFeedbackStore
{
    Task SaveAsync(string tenantId, string userId, AnswerFeedback feedback, CancellationToken ct);
    Task<IReadOnlyList<FeedbackEntry>> ListAsync(string tenantId, int take, CancellationToken ct);
    Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct);
}

public interface IChatHistoryStore
{
    Task AppendAsync(string tenantId, string userId, string question, string answer, string outcome, CancellationToken ct);
    Task<IReadOnlyList<ChatTurnRecord>> ListAsync(string tenantId, string userId, int take, CancellationToken ct);
    Task ClearAsync(string tenantId, string userId, CancellationToken ct);
    Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct);
}
