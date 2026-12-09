using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.UnitTests;

public sealed class QdrantHybridSearchTests
{
    private static readonly Guid DenseOnlyDocument = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid HybridDocument = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task HybridSearchFusesRankingsAndKeepsTenantAndAclFiltersOnBothBranches()
    {
        var handler = new QdrantHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://qdrant/") };
        var retrieval = new RetrievalOptions { Hybrid = true, MaxKeywordCandidates = 100 };
        var store = new QdrantVectorStore(
            http,
            new FakeEmbeddingClient(),
            Options.Create(new QdrantOptions()),
            Options.Create(retrieval),
            NullLogger<QdrantVectorStore>.Instance);
        var scope = new AccessScope("tenant-a", new HashSet<string>(["user-1"]), new HashSet<string>(), new HashSet<string>(), false);

        var result = await store.SearchAsync("billing termination", scope, 2, CancellationToken.None);

        Assert.Equal(HybridDocument, result[0].DocumentId);
        Assert.Contains(result, chunk => chunk.DocumentId == DenseOnlyDocument);
        Assert.NotEqual(DenseOnlyDocument, result[0].DocumentId);
        Assert.Equal(2, handler.SearchFilters.Count);
        foreach (var filter in handler.SearchFilters)
        {
            var must = filter.GetProperty("must");
            Assert.Contains(must.EnumerateArray(), condition =>
                condition.GetProperty("key").GetString() == "tenant_id" &&
                condition.GetProperty("match").GetProperty("value").GetString() == "tenant-a");

            var should = filter.GetProperty("should");
            Assert.Contains(should.EnumerateArray(), condition =>
                condition.GetProperty("key").GetString() == "acl_user_ids" &&
                condition.GetProperty("match").GetProperty("value").GetString() == "user-1");
        }

        var lexicalQuery = handler.QueryBodies.Single();
        Assert.Equal("billing termination", lexicalQuery.GetProperty("query").GetProperty("text").GetString());
        Assert.Equal("text", lexicalQuery.GetProperty("using").GetString());
        Assert.Equal(10, lexicalQuery.GetProperty("limit").GetInt32());
        Assert.Equal(new[] { "document_id", "document_name", "text", "chunk_index" },
            lexicalQuery.GetProperty("with_payload").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal(0, handler.ScrollCalls);
        Assert.Contains(handler.TextIndexSchemas, schema =>
            schema.GetProperty("field_schema").GetProperty("scoring").GetProperty("type").GetString() == "bm25");
    }

    [Fact]
    public void ReciprocalRankFusionCombinesIndependentRankingsAndDeduplicatesChunks()
    {
        var first = new RetrievedChunk(DenseOnlyDocument, "dense.md", "Dense passage", 0.9);
        var shared = new RetrievedChunk(HybridDocument, "hybrid.md", "Shared passage", 0.8);
        var lexicalOnly = new RetrievedChunk(Guid.NewGuid(), "lexical.md", "Lexical passage", 0.7);

        var result = QdrantVectorStore.FuseRanks([first, shared], [shared, lexicalOnly], 3, 60);

        Assert.Equal(3, result.Count);
        Assert.Equal(shared.DocumentId, result[0].DocumentId);
        Assert.Equal(3, result.Select(chunk => (chunk.DocumentId, chunk.Text)).Distinct().Count());
    }

    private sealed class FakeEmbeddingClient : IEmbeddingClient
    {
        public string ModelId => "fake";
        public int Dimensions => 3;
        public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct) => Task.FromResult(new[] { 0.1f, 0.2f, 0.3f });
    }

    private sealed class QdrantHandler : HttpMessageHandler
    {
        public ConcurrentBag<JsonElement> SearchFilters { get; } = [];
        public ConcurrentBag<JsonElement> QueryBodies { get; } = [];
        public ConcurrentBag<JsonElement> TextIndexSchemas { get; } = [];
        public int ScrollCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Json("{\"result\":{\"status\":\"green\"}}");

            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/index", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (body.RootElement.GetProperty("field_name").GetString() == "text")
                    TextIndexSchemas.Add(body.RootElement.Clone());
                return Json("{\"result\":{\"status\":\"ok\"}}");
            }

            if (request.Method == HttpMethod.Put)
                return Json("{\"result\":{\"status\":\"ok\"}}");

            if (request.RequestUri!.AbsolutePath.EndsWith("/points/search", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                SearchFilters.Add(JsonDocument.Parse(body.RootElement.GetProperty("filter").GetRawText()).RootElement.Clone());
                return Json(new
                {
                    result = new[]
                    {
                        new { score = 0.99, payload = new { document_id = DenseOnlyDocument, document_name = "dense.md", text = "A semantic match with no exact terms." } },
                        new { score = 0.65, payload = new { document_id = HybridDocument, document_name = "hybrid.md", text = "The billing termination period is thirty days." } }
                    }
                });
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/points/query", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                QueryBodies.Add(body.RootElement.Clone());
                SearchFilters.Add(JsonDocument.Parse(body.RootElement.GetProperty("filter").GetRawText()).RootElement.Clone());
                return Json(new
                {
                    result = new
                    {
                        points = new[]
                        {
                            new { id = "1", score = 0.91, payload = new { document_id = HybridDocument, document_name = "hybrid.md", text = "The billing termination period is thirty days." } }
                        }
                    }
                });
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/points/scroll", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ScrollCalls);
                throw new InvalidOperationException("Hybrid lexical retrieval should use Qdrant's ranked BM25 query, not scroll.");
            }

            throw new InvalidOperationException($"Unexpected Qdrant request {request.Method} {request.RequestUri}.");
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
