using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Infrastructure;

public sealed class QdrantCollectionState
{
    public SemaphoreSlim Lock { get; } = new(1, 1);
    public volatile bool Ensured;
    public volatile bool SupportsServerBm25 = true;
    /// <summary>Set when no text index can be created, so search degrades to vector-only.</summary>
    public volatile bool TextSearchDisabled;
}

/// <summary>
/// Qdrant adapter for ACL-filtered search, chunk upserts, payload ACL updates and deletes.
/// Tenant equality is always a mandatory filter; ACL principals are an OR predicate evaluated
/// inside Qdrant before any vector payload leaves the store.
/// </summary>
public sealed class QdrantVectorStore(
    HttpClient http,
    IEmbeddingClient embeddings,
    IOptions<QdrantOptions> options,
    IOptions<RetrievalOptions> retrievalOptions,
    ILogger<QdrantVectorStore> logger,
    QdrantCollectionState? collectionState = null) : IVectorSearch, IVectorAclWriter, IVectorIndexWriter
{
    private const int UpsertBatchSize = 128;
    private readonly QdrantCollectionState _state = collectionState ?? new QdrantCollectionState();
    private string Collection => options.Value.CollectionName;
    private RetrievalOptions Retrieval => retrievalOptions.Value;

    public async Task EnsureCollectionAsync(CancellationToken ct)
    {
        if (_state.Ensured) return;
        await _state.Lock.WaitAsync(ct);
        try
        {
            if (_state.Ensured) return;
            using var get = await http.GetAsync($"collections/{Collection}", ct);
            if (get.StatusCode == HttpStatusCode.NotFound)
            {
                var create = new { vectors = new { size = options.Value.VectorSize, distance = "Cosine" } };
                using var response = await http.PutAsJsonAsync($"collections/{Collection}", create, ct);
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Conflict))
                    response.EnsureSuccessStatusCode();
                logger.LogInformation("Created Qdrant collection {Collection}", Collection);
            }
            else
            {
                get.EnsureSuccessStatusCode();
            }

            foreach (var field in new[] { "tenant_id", "document_id", "acl_user_ids", "acl_group_ids", "acl_role_ids" })
            {
                using var index = await http.PutAsJsonAsync($"collections/{Collection}/index", new { field_name = field, field_schema = "keyword" }, ct);
                if (index.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict) continue;
                index.EnsureSuccessStatusCode();
            }

            using (var chunkIndex = await http.PutAsJsonAsync($"collections/{Collection}/index", new { field_name = "chunk_index", field_schema = "integer" }, ct))
            {
                if (chunkIndex.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Conflict))
                    chunkIndex.EnsureSuccessStatusCode();
            }

            if (Retrieval.Hybrid) await EnsureTextIndexAsync(ct);
            _state.Ensured = true;
        }
        finally
        {
            _state.Lock.Release();
        }
    }

    /// <summary>
    /// Creates the full-text index the lexical branch needs. A rejected index must not break the
    /// collection: hybrid search is turned off for this process and search continues vector-only.
    /// </summary>
    private async Task EnsureTextIndexAsync(CancellationToken ct)
    {
        try
        {
            var bm25Schema = new
            {
                field_name = "text",
                field_schema = new
                {
                    type = "text",
                    tokenizer = "word",
                    lowercase = true,
                    min_token_len = 2,
                    max_token_len = 64,
                    scoring = new { type = "bm25" }
                }
            };
            using var index = await http.PutAsJsonAsync($"collections/{Collection}/index", bm25Schema, ct);
            if (index.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity))
            {
                if (index.StatusCode != HttpStatusCode.Conflict) index.EnsureSuccessStatusCode();
                return;
            }

            // Qdrant < 1.20 (e.g. v1.16.2 in local Compose) does not support payload scoring:bm25.
            _state.SupportsServerBm25 = false;
            var fallbackSchema = new
            {
                field_name = "text",
                field_schema = new
                {
                    type = "text",
                    tokenizer = "word",
                    lowercase = true,
                    min_token_len = 2,
                    max_token_len = 64
                }
            };
            using var fallbackIndex = await http.PutAsJsonAsync($"collections/{Collection}/index", fallbackSchema, ct);
            if (fallbackIndex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound)
            {
                DisableTextSearch("Qdrant rejected both the BM25 and the plain full-text index for the 'text' field.");
                return;
            }
            if (fallbackIndex.StatusCode != HttpStatusCode.Conflict) fallbackIndex.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            DisableTextSearch($"Text index creation failed: {ex.Message}");
        }
    }

    private void DisableTextSearch(string reason)
    {
        _state.TextSearchDisabled = true;
        logger.LogWarning(
            "Hybrid text search is disabled; search degrades to vector-only results. {Reason}",
            reason);
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        if (limit <= 0) return [];
        if (!scope.IsAdministrator && scope.UserIds.Count + scope.Groups.Count + scope.Roles.Count == 0) return [];

        await EnsureCollectionAsync(ct);
        var vector = await embeddings.EmbedAsync(question, isQuery: true, ct);
        var filter = BuildAccessFilter(scope);
        if (!Retrieval.Hybrid || _state.TextSearchDisabled)
            return await SearchVectorAsync(vector, filter, limit, ct);

        // Both candidate sources use the same tenant and ACL predicate. No cross-tenant
        // passage is pulled into the application process for fusion or reranking.
        var vectorTask = SearchVectorAsync(vector, filter, limit, ct);
        var textTask = SearchTextAsync(question, scope, limit, ct);
        await Task.WhenAll(vectorTask, textTask);
        return FuseRanks(vectorTask.Result, textTask.Result, limit, Retrieval.RrfRankConstant);
    }

    private async Task<IReadOnlyList<RetrievedChunk>> SearchVectorAsync(float[] vector, object filter, int limit, CancellationToken ct)
    {
        var body = new { vector, limit, with_payload = new[] { "document_id", "document_name", "text", "chunk_index" }, with_vector = false, filter };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/search", body, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SearchEnvelope>(cancellationToken: ct) ?? new();
        return result.Result
            .Where(x => x.Payload is not null && x.Payload.DocumentId != Guid.Empty && !string.IsNullOrWhiteSpace(x.Payload.Text))
            .Select(x => new RetrievedChunk(x.Payload!.DocumentId, x.Payload.Name ?? "Document", x.Payload.Text!, x.Score, x.Payload.ChunkIndex))
            .ToArray();
    }

    private async Task<IReadOnlyList<RetrievedChunk>> SearchTextAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        var maxCandidates = Math.Clamp(Retrieval.MaxKeywordCandidates, 50, 5000);
        if (_state.SupportsServerBm25)
        {
            var requestedLimit = Math.Clamp((long)limit * 5, 1, maxCandidates);
            var body = new
            {
                query = new { text = question },
                @using = "text",
                limit = (int)requestedLimit,
                // chunk_index is part of the fusion key, so the text branch must request it.
                with_payload = new[] { "document_id", "document_name", "text", "chunk_index" },
                with_vector = false,
                filter = BuildAccessFilter(scope)
            };
            using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/query", body, ct);
            if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity))
            {
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<QueryEnvelope>(cancellationToken: ct)
                             ?? throw new InvalidOperationException("Qdrant returned an empty text-search response.");
                return (result.Result?.Points ?? [])
                    .Where(point => point.Payload is not null && point.Payload.DocumentId != Guid.Empty && !string.IsNullOrWhiteSpace(point.Payload.Text))
                    .Select(point => new RetrievedChunk(point.Payload!.DocumentId, point.Payload.Name ?? "Document", point.Payload.Text!, point.Score, point.Payload.ChunkIndex))
                    .ToArray();
            }

            // Fall back to bounded token-filtered scroll on older Qdrant versions (e.g. v1.16.2).
            _state.SupportsServerBm25 = false;
        }

        return await SearchTextScrollFallbackAsync(question, scope, limit, maxCandidates, ct);
    }

    private async Task<IReadOnlyList<RetrievedChunk>> SearchTextScrollFallbackAsync(
        string question,
        AccessScope scope,
        int limit,
        int maxCandidates,
        CancellationToken ct)
    {
        var queryTerms = Bm25ChunkReranker.Tokenize(question).Distinct(StringComparer.Ordinal).Take(12).ToArray();
        if (queryTerms.Length == 0) return [];

        const int pageSize = 64;
        var boundedCandidates = Math.Min(maxCandidates, Math.Max(limit * 15, 60));
        var hits = new List<RetrievedChunk>(boundedCandidates);
        var filter = BuildAccessFilter(scope, queryTerms);
        JsonElement? offset = null;

        while (hits.Count < boundedCandidates)
        {
            var remaining = boundedCandidates - hits.Count;
            var take = Math.Min(pageSize, remaining);
            var body = new Dictionary<string, object?>
            {
                ["limit"] = take,
                ["with_payload"] = new[] { "document_id", "document_name", "text", "chunk_index" },
                ["with_vector"] = false,
                ["filter"] = filter
            };
            if (offset.HasValue) body["offset"] = offset.Value;

            using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/scroll", body, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<ScrollEnvelope>(cancellationToken: ct)
                       ?? throw new InvalidOperationException("Qdrant returned an empty text-search page.");
            var points = page.Result?.Points ?? [];
            foreach (var point in points)
            {
                if (point.Payload is null || point.Payload.DocumentId == Guid.Empty || string.IsNullOrWhiteSpace(point.Payload.Text)) continue;
                hits.Add(new RetrievedChunk(point.Payload.DocumentId, point.Payload.Name ?? "Document", point.Payload.Text, 0, point.Payload.ChunkIndex));
            }

            offset = page.Result?.NextPageOffset;
            if (page.Result is null || points.Count < take || offset is null || offset.Value.ValueKind == JsonValueKind.Null) break;
        }

        return Bm25ChunkReranker.Score(question, hits)
            .Select((item, index) => (Chunk: item.Chunk with { Score = item.Score }, item.Score, index))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.index)
            .Take(Math.Min(boundedCandidates, Math.Max(limit * 5, limit)))
            .Select(item => item.Chunk)
            .ToArray();
    }

    private static object BuildAccessFilter(AccessScope scope, IReadOnlyList<string>? textTerms = null)
    {
        var must = new List<object>
        {
            new { key = "tenant_id", match = new { value = scope.TenantId } }
        };
        if (textTerms is { Count: > 0 })
        {
            must.Add(new
            {
                should = textTerms.Select(term => (object)new { key = "text", match = new { text = term } }).ToArray()
            });
        }

        var filter = new Dictionary<string, object> { ["must"] = must };
        if (!scope.IsAdministrator)
        {
            var should = new List<object>();
            should.AddRange(scope.UserIds.Select(id => (object)new { key = "acl_user_ids", match = new { value = id } }));
            should.AddRange(scope.Groups.Select(id => (object)new { key = "acl_group_ids", match = new { value = id } }));
            should.AddRange(scope.Roles.Select(id => (object)new { key = "acl_role_ids", match = new { value = id } }));
            if (should.Count == 0) throw new InvalidOperationException("ACL filter cannot be empty for a non-administrator.");
            filter["should"] = should;
        }
        return filter;
    }

    internal static IReadOnlyList<RetrievedChunk> FuseRanks(
        IReadOnlyList<RetrievedChunk> vectorHits,
        IReadOnlyList<RetrievedChunk> textHits,
        int limit,
        int rankConstant)
    {
        var fused = new Dictionary<(Guid DocumentId, int ChunkIndex, string Text), (RetrievedChunk Chunk, double Score, int FirstRank)>();
        AddRanked(vectorHits);
        AddRanked(textHits);
        return fused.Values.OrderByDescending(item => item.Score)
            .ThenBy(item => item.FirstRank)
            .Take(limit)
            .Select(item => item.Chunk with { Score = Math.Round(item.Score, 6) })
            .ToArray();

        void AddRanked(IReadOnlyList<RetrievedChunk> ranked)
        {
            for (var index = 0; index < ranked.Count; index++)
            {
                var chunk = ranked[index];
                var key = (chunk.DocumentId, chunk.ChunkIndex, chunk.Text);
                var contribution = 1d / (rankConstant + index + 1);
                if (fused.TryGetValue(key, out var current))
                    fused[key] = (current.Chunk, current.Score + contribution, Math.Min(current.FirstRank, index));
                else fused[key] = (chunk, contribution, index);
            }
        }
    }

    public async Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["acl_user_ids"] = grants.Where(g => g.PrincipalType == PrincipalType.User).Select(g => g.PrincipalId).Distinct().ToArray(),
            ["acl_group_ids"] = grants.Where(g => g.PrincipalType == PrincipalType.Group).Select(g => g.PrincipalId).Distinct().ToArray(),
            ["acl_role_ids"] = grants.Where(g => g.PrincipalType == PrincipalType.Role).Select(g => g.PrincipalId).Distinct().ToArray()
        };
        var body = new
        {
            payload,
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId.ToString() } }
                }
            }
        };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/payload?wait=true", body, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogWarning("Qdrant collection {Collection} is missing while updating ACL for document {DocumentId}", Collection, documentId);
            return;
        }
        response.EnsureSuccessStatusCode();
    }

    public async Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct)
    {
        if (chunks.Count == 0) throw new DocumentValidationException("No chunks were produced for the document.");
        foreach (var chunk in chunks)
        {
            if (chunk.Vector.Length != options.Value.VectorSize)
                throw new EmbeddingUnavailableException($"Expected a {options.Value.VectorSize}-dimensional vector but received {chunk.Vector.Length}.");
        }

        await EnsureCollectionAsync(ct);

        var aclUsers = grants.Where(g => g.PrincipalType == PrincipalType.User).Select(g => g.PrincipalId).Distinct().ToArray();
        var aclGroups = grants.Where(g => g.PrincipalType == PrincipalType.Group).Select(g => g.PrincipalId).Distinct().ToArray();
        var aclRoles = grants.Where(g => g.PrincipalType == PrincipalType.Role).Select(g => g.PrincipalId).Distinct().ToArray();
        var indexedAt = DateTimeOffset.UtcNow.ToString("O");

        var points = chunks.Select(chunk => new
        {
            id = DeterministicPointId(document.Id, chunk.Index),
            vector = chunk.Vector,
            payload = new Dictionary<string, object?>
            {
                ["tenant_id"] = document.TenantId,
                ["document_id"] = document.Id.ToString(),
                ["document_name"] = document.Name,
                ["department"] = document.Department,
                ["chunk_index"] = chunk.Index,
                ["text"] = chunk.Text,
                ["content_hash"] = document.ContentHash,
                ["embedding_model"] = embeddings.ModelId,
                ["acl_user_ids"] = aclUsers,
                ["acl_group_ids"] = aclGroups,
                ["acl_role_ids"] = aclRoles,
                ["indexed_at"] = indexedAt
            }
        }).ToArray();

        // Upsert in bounded batches before deleting stale trailing chunks so transient upsert
        // errors never leave an existing document unindexed or hit the 10s HTTP attempt timeout.
        for (var offset = 0; offset < points.Length; offset += UpsertBatchSize)
        {
            var batch = points.Skip(offset).Take(UpsertBatchSize).ToArray();
            var isFinalBatch = offset + UpsertBatchSize >= points.Length;
            var wait = isFinalBatch ? "true" : "false";
            using var response = await http.PutAsJsonAsync($"collections/{Collection}/points?wait={wait}", new { points = batch }, ct);
            response.EnsureSuccessStatusCode();
        }

        await DeleteTrailingPointsAsync(document.TenantId, document.Id, chunks.Count, ct);
        logger.LogInformation("Indexed {ChunkCount} chunks for document {DocumentId}", points.Length, document.Id);
    }

    public async Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        await DeletePointsAsync(tenantId, documentId, ct);
        logger.LogInformation("Deleted vector points for document {DocumentId}", documentId);
    }

    private async Task DeleteTrailingPointsAsync(string tenantId, Guid documentId, int chunkCount, CancellationToken ct)
    {
        var body = new
        {
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId.ToString() } },
                    new { key = "chunk_index", range = new { gte = chunkCount } }
                }
            }
        };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/delete?wait=true", body, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        response.EnsureSuccessStatusCode();
    }

    private async Task DeletePointsAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        var body = new
        {
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId.ToString() } }
                }
            }
        };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/delete?wait=true", body, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        response.EnsureSuccessStatusCode();
    }

    private static string DeterministicPointId(Guid documentId, int chunkIndex)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{documentId:N}:{chunkIndex}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    private sealed class SearchEnvelope
    {
        [JsonPropertyName("result")] public List<Point> Result { get; set; } = [];
    }

    private sealed class QueryEnvelope
    {
        [JsonPropertyName("result")] public QueryResult? Result { get; set; }
    }

    private sealed class QueryResult
    {
        [JsonPropertyName("points")] public List<Point> Points { get; set; } = [];
    }

    private sealed class ScrollEnvelope
    {
        [JsonPropertyName("result")] public ScrollResult? Result { get; set; }
    }

    private sealed class ScrollResult
    {
        [JsonPropertyName("points")] public List<Point> Points { get; set; } = [];
        [JsonPropertyName("next_page_offset")] public JsonElement? NextPageOffset { get; set; }
    }

    private sealed class Point
    {
        [JsonPropertyName("score")] public double Score { get; set; }
        [JsonPropertyName("payload")] public Payload? Payload { get; set; }
    }

    private sealed class Payload
    {
        [JsonPropertyName("document_id")] public Guid DocumentId { get; set; }
        [JsonPropertyName("document_name")] public string? Name { get; set; }
        [JsonPropertyName("text")] public string? Text { get; set; }
        [JsonPropertyName("chunk_index")] public int ChunkIndex { get; set; }
    }
}
