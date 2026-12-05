using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    ILogger<QdrantVectorStore> logger) : IVectorSearch, IVectorAclWriter, IVectorIndexWriter
{
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private volatile bool _ensured;
    private string Collection => options.Value.CollectionName;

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
            _ensured = true;
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        if (!scope.IsAdministrator && scope.UserIds.Count + scope.Groups.Count + scope.Roles.Count == 0) return [];

        var vector = await embeddings.EmbedAsync(question, isQuery: true, ct);
        var must = new List<object> { new { key = "tenant_id", match = new { value = scope.TenantId } } };
        var should = new List<object>();
        if (!scope.IsAdministrator)
        {
            foreach (var id in scope.UserIds) should.Add(new { key = "acl_user_ids", match = new { value = id } });
            foreach (var id in scope.Groups) should.Add(new { key = "acl_group_ids", match = new { value = id } });
            foreach (var id in scope.Roles) should.Add(new { key = "acl_role_ids", match = new { value = id } });
        }

        var body = new
        {
            vector,
            limit,
            with_payload = true,
            with_vector = false,
            filter = new { must, should }
        };
        using var response = await http.PostAsJsonAsync($"collections/{Collection}/points/search", body, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SearchEnvelope>(cancellationToken: ct) ?? new();
        return result.Result
            .Where(x => x.Payload is not null && x.Payload.DocumentId != Guid.Empty && !string.IsNullOrWhiteSpace(x.Payload.Text))
            .Select(x => new RetrievedChunk(x.Payload!.DocumentId, x.Payload.Name ?? "Document", x.Payload.Text!, x.Score))
            .ToArray();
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
