using System.Diagnostics;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Orchestrates the secure RAG sequence:
/// authorize -> ACL-filtered retrieval -> authoritative PostgreSQL recheck -> generation.
/// The vector store is never trusted as the final authorization decision.
/// </summary>
public sealed class AskQuestionHandler(
    IVectorSearch search,
    IDocumentRepository documents,
    ILlmClient llm,
    IChunkReranker reranker,
    IOptions<RetrievalOptions> options,
    ILogger<AskQuestionHandler> logger)
{
    public const string NoEvidence = "I couldn't find sufficient information in the documents you are authorized to access.";

    public async Task<AskResponse> HandleAsync(AskRequest request, AccessScope scope, CancellationToken ct)
    {
        var result = await HandleDetailedAsync(request, scope, ct);
        return new AskResponse(result.Answer, result.Sources, result.Outcome);
    }

    private static string Truncate(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars];

    /// <summary>Short, whitespace-normalized evidence excerpt used for passage-level citations.</summary>
    private static string BuildSnippet(string text, int maxChars = 320)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxChars) return collapsed;
        var cut = collapsed.LastIndexOf(' ', maxChars);
        return string.Concat(cut > 0 ? collapsed.AsSpan(0, cut) : collapsed.AsSpan(0, maxChars), "…");
    }

    /// <summary>
    /// Bounds caller-supplied history before it reaches the model. The limits are enforced here
    /// rather than in the endpoint so every caller (API, evaluation) sees the same rules.
    /// </summary>
    private static IReadOnlyList<ConversationTurn> PrepareHistory(
        IReadOnlyList<ConversationTurn>? requested, RetrievalOptions retrievalOptions)
    {
        if (requested is null || requested.Count == 0 || retrievalOptions.ConversationMaxTurns == 0)
            return [];

        if (requested.Count > retrievalOptions.ConversationMaxTurns)
            throw new DocumentValidationException(
                $"At most {retrievalOptions.ConversationMaxTurns} prior turns are allowed.");

        var bounded = new List<ConversationTurn>(requested.Count);
        var characters = 0;
        foreach (var turn in requested)
        {
            var questionText = (turn.Question ?? string.Empty).Trim();
            var answerText = (turn.Answer ?? string.Empty).Trim();
            if (questionText.Length == 0 || answerText.Length == 0) continue;
            characters += questionText.Length + answerText.Length;
            bounded.Add(new ConversationTurn(questionText, answerText));
        }

        if (characters > retrievalOptions.ConversationMaxChars)
            throw new DocumentValidationException(
                $"Conversation history exceeds the {retrievalOptions.ConversationMaxChars}-character limit.");

        return bounded;
    }

    public async Task<RagResult> HandleDetailedAsync(AskRequest request, AccessScope scope, CancellationToken ct)
    {
        var question = request.Question.Trim();
        if (question.Length is < 3 or > 2000)
            throw new DocumentValidationException("Question must be between 3 and 2000 characters.");

        var started = Stopwatch.GetTimestamp();
        var retrievalOptions = options.Value;
        var history = PrepareHistory(request.History, retrievalOptions);

        // A follow-up such as "and for managers?" carries its subject in the previous turn.
        // Blend only the latest turn into the retrieval query; reranking below still uses the
        // current question so stale subjects do not outrank this turn's evidence.
        var retrievalQuestion = history.Count == 0
            ? question
            : $"{question}\n{history[^1].Question}\n{Truncate(history[^1].Answer, 500)}";
        var limit = Math.Clamp(request.Limit ?? retrievalOptions.DefaultLimit, 1, retrievalOptions.MaxLimit);
        var candidateLimit = retrievalOptions.Hybrid || retrievalOptions.Rerank
            ? Math.Min(retrievalOptions.MaxCandidateChunks, Math.Max(limit, limit * retrievalOptions.CandidateMultiplier))
            : limit;

        using var activity = RagTelemetry.ActivitySource.StartActivity("rag.ask");
        activity?.SetTag("tenant.id", scope.TenantId);
        activity?.SetTag("rag.retrieval.limit", limit);
        activity?.SetTag("rag.retrieval.candidate_limit", candidateLimit);
        activity?.SetTag("rag.retrieval.hybrid", retrievalOptions.Hybrid);
        activity?.SetTag("rag.retrieval.rerank", retrievalOptions.Rerank);
        activity?.SetTag("rag.prompt.version", retrievalOptions.PromptVersion);
        activity?.SetTag("rag.history.turns", history.Count);

        try
        {
            var retrievalStarted = Stopwatch.GetTimestamp();
            var chunks = await search.SearchAsync(retrievalQuestion, scope, candidateLimit, ct);
            RagTelemetry.RetrievalDuration.Record(Stopwatch.GetElapsedTime(retrievalStarted).TotalSeconds);
            activity?.SetTag("rag.retrieved_chunks", chunks.Count);

            // PostgreSQL is authoritative. Recheck every point before any passage reaches the model.
            // This makes ACL revocation effective even if a Qdrant payload update is delayed.
            var candidateIds = chunks.Select(c => c.DocumentId).Distinct().ToArray();
            var records = (await documents.GetManyAsync(candidateIds, scope.TenantId, ct))
                .ToDictionary(document => document.Id);

            var grants = await documents.GetGrantsAsync(records.Keys, ct);
            var authorizedList = new List<RetrievedChunk>(chunks.Count);
            var aclRejected = 0;
            foreach (var chunk in chunks)
            {
                if (!records.TryGetValue(chunk.DocumentId, out var document))
                {
                    aclRejected++;
                    continue;
                }
                if (!document.IsRetrievable)
                {
                    // Documents mid-reindex or non-Ready are filtered out without raising a security alert.
                    continue;
                }
                if (!scope.CanRead(document, grants))
                {
                    aclRejected++;
                    continue;
                }
                authorizedList.Add(chunk);
            }
            var authorizedCandidates = authorizedList.ToArray();

            if (aclRejected > 0)
            {
                // A mismatch means either vector ACL lag or an attempted cross-tenant/ACL bypass.
                // Log identifiers only; never log passage text.
                RagTelemetry.SecurityRejections.Add(aclRejected, new KeyValuePair<string, object?>("tenant.id", scope.TenantId));
                logger.LogWarning("Rejected {RejectedChunkCount} retrieved chunks after authoritative ACL recheck", aclRejected);
            }

            var authorizedCandidatesIds = authorizedCandidates.Select(c => c.DocumentId).Distinct().ToArray();
            activity?.SetTag("rag.authorized_candidate_chunks", authorizedCandidates.Length);
            activity?.SetTag("rag.authorized_candidate_documents", authorizedCandidatesIds.Length);

            if (authorizedCandidates.Length == 0)
            {
                RagTelemetry.Requests.Add(1, new KeyValuePair<string, object?>("outcome", "no_evidence"));
                RagTelemetry.RequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
                return new RagResult(NoEvidence, [], "no_evidence", candidateIds, [], [], chunks.Count, 0);
            }

            var authorized = retrievalOptions.Rerank
                ? reranker.Rerank(question, authorizedCandidates, limit)
                : authorizedCandidates.Take(limit).ToArray();
            var authorizedIds = authorized.Select(c => c.DocumentId).Distinct().ToArray();
            activity?.SetTag("rag.authorized_chunks", authorized.Count);
            activity?.SetTag("rag.authorized_documents", authorizedIds.Length);

            var generationStarted = Stopwatch.GetTimestamp();
            var response = await llm.GenerateAsync(
                new LlmRequest(question, authorized, retrievalOptions.PromptVersion, history), ct);
            RagTelemetry.GenerationDuration.Record(Stopwatch.GetElapsedTime(generationStarted).TotalSeconds);
            RagTelemetry.RetrievedChunks.Record(authorized.Count);

            // One citation per authorized passage, with an excerpt and chunk index so the UI can
            // show the evidence that grounded the answer rather than only a document name.
            var sources = authorized
                .Select(c => new SourceReference(
                    c.DocumentId,
                    records[c.DocumentId].Name,
                    BuildSnippet(c.Text),
                    c.ChunkIndex))
                .ToArray();

            RagTelemetry.Requests.Add(1, new KeyValuePair<string, object?>("outcome", "answered"));
            RagTelemetry.RequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            activity?.SetTag("rag.model", response.Model);
            logger.LogInformation("RAG request completed with {ChunkCount} authorized chunks and model {Model}", authorized.Count, response.Model);
            return new RagResult(response.Answer, sources, "answered", candidateIds, authorizedIds, authorized, chunks.Count, authorized.Count);
        }
        catch (Exception ex)
        {
            RagTelemetry.Requests.Add(1, new KeyValuePair<string, object?>("outcome", "error"));
            RagTelemetry.RequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
    }
}
