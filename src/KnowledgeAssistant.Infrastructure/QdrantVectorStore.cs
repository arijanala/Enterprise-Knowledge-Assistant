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
    ILogger<QdrantVectorStore> logger) : IVectorSearch, IVectorAclWriter, IVectorIndexWriter
{
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private volatile bool _ensured;
    private string Collection => options.Value.CollectionName;
    private RetrievalOptions Retrieval => retrievalOptions.Value;

    public async Task EnsureCollectionAsync(CancellationToken ct)
    {
        if (_ensured) return;
        await _ensureLock.WaitAsync(ct);
        try
        {
            if (_ensured) return;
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

            if (Retrieval.Hybrid)
            {
                var schema = new
                {
                    field_name = "text",
                    field_schema = new { type = "text", tokenizer = "word", lowercase = true, min_token_len = 2, max_token_len = 64 }
                };
                using var index = await http.PutAsJsonAsync($"collections/{Collection}/index", schema, ct);
                if (index.StatusCode != HttpStatusCode.Conflict)
                    index.EnsureSuccessStatusCode();
            }
            _ensured = true;
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        if (limit <= 0) return [];
        if (!scope.IsAdministrator && scope.UserIds.Count + scope.Groups.Count + scope.Roles.Count == 0) return [];

        await EnsureCollectionAsync(ct);
        var vector = await embeddings.EmbedAsync(question, isQuery: true, ct);
        var filter = BuildAccessFilter(scope);
        if (!Retrieval.Hybrid)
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
        var body = new { vector, limit, with_payload = true, with_vector = false, filter };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/search", body, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SearchEnvelope>(cancellationToken: ct) ?? new();
        return result.Result
            .Where(x => x.Payload is not null && x.Payload.DocumentId != Guid.Empty && !string.IsNullOrWhiteSpace(x.Payload.Text))
            .Select(x => new RetrievedChunk(x.Payload!.DocumentId, x.Payload.Name ?? "Document", x.Payload.Text!, x.Score))
            .ToArray();
    }

    private async Task<IReadOnlyList<RetrievedChunk>> SearchTextAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        const int pageSize = 128;
        var maxCandidates = Math.Clamp(Retrieval.MaxKeywordCandidates, 100, 5000);
        var hits = new List<RetrievedChunk>(Math.Min(maxCandidates, limit * 8));
        var filter = BuildAccessFilter(scope, includeText: question);
        JsonElement? offset = null;

        while (hits.Count < maxCandidates)
        {
            var body = new Dictionary<string, object?>
            {
                ["limit"] = Math.Min(pageSize, maxCandidates - hits.Count),
                ["with_payload"] = true,
                ["with_vector"] = false,
                ["filter"] = filter
            };
            if (offset.HasValue) body["offset"] = offset.Value;

            using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/scroll", body, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<ScrollEnvelope>(cancellationToken: ct)
                       ?? throw new InvalidOperationException("Qdrant returned an empty text-search page.");
            foreach (var point in page.Result?.Points ?? [])
            {
                if (point.Payload is null || point.Payload.DocumentId == Guid.Empty || string.IsNullOrWhiteSpace(point.Payload.Text)) continue;
                hits.Add(new RetrievedChunk(point.Payload.DocumentId, point.Payload.Name ?? "Document", point.Payload.Text, 0));
            }

            offset = page.Result?.NextPageOffset;
            if (page.Result is null || page.Result.Points.Count < pageSize || offset is null || offset.Value.ValueKind == JsonValueKind.Null) break;
        }

        return Bm25ChunkReranker.Score(question, hits)
            .Select((item, index) => (item.Chunk with { Score = item.Score }, item.Score, index))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.index)
            .Take(Math.Min(maxCandidates, Math.Max(limit * 5, limit)))
            .Select(item => item.Item1)
            .ToArray();
    }

    private static object BuildAccessFilter(AccessScope scope, string? includeText = null)
    {
        var must = new List<object>
        {
            new { key = "tenant_id", match = new { value = scope.TenantId } }
        };
        if (!string.IsNullOrWhiteSpace(includeText))
            must.Add(new { key = "text", match = new { text = includeText } });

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
        var fused = new Dictionary<string, (RetrievedChunk Chunk, double Score, int FirstRank)>();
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
                var key = $"{chunk.DocumentId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text)))}";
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
        await DeletePointsAsync(document.TenantId, document.Id, ct);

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

        using var response = await http.PutAsJsonAsync($"collections/{Collection}/points?wait=true", new { points }, ct);
        response.EnsureSuccessStatusCode();
        logger.LogInformation("Indexed {ChunkCount} chunks for document {DocumentId}", points.Length, document.Id);
    }

    public async Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        await DeletePointsAsync(tenantId, documentId, ct);
        logger.LogInformation("Deleted vector points for document {DocumentId}", documentId);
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
    }
}
