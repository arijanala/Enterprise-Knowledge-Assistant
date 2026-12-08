using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using KnowledgeAssistant.Ui.Models;
using KnowledgeAssistant.Ui.Options;
using KnowledgeAssistant.Ui.Pages;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.UnitTests;

public sealed class ReviewRegressionTests
{
    [Fact]
    public async Task AskQuestionHandlerThrowsDocumentValidationExceptionForShortQuestion()
    {
        var handler = new AskQuestionHandler(
            new EmptyVectorSearch(),
            new InMemoryDocumentRepository(TimeProvider.System),
            new StubLlm(),
            new Bm25ChunkReranker(Options.Create(new RetrievalOptions())),
            Options.Create(new RetrievalOptions()),
            NullLogger<AskQuestionHandler>.Instance);

        var scope = new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            handler.HandleAsync(new AskRequest("hi"), scope, default));
    }

    [Fact]
    public async Task QdrantCollectionStateEnsuresCollectionOnlyOnceAcrossInstances()
    {
        var handler = new RecordingQdrantHandler();
        var state = new QdrantCollectionState();
        var qdrantOptions = Options.Create(new QdrantOptions { VectorSize = 4, CollectionName = "test-chunks" });
        var retrievalOptions = Options.Create(new RetrievalOptions { Hybrid = true });
        var embeddings = new StubEmbeddingClient(4);

        var first = new QdrantVectorStore(new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            embeddings, qdrantOptions, retrievalOptions, NullLogger<QdrantVectorStore>.Instance, state);
        var second = new QdrantVectorStore(new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            embeddings, qdrantOptions, retrievalOptions, NullLogger<QdrantVectorStore>.Instance, state);

        await first.EnsureCollectionAsync(default);
        var callsAfterFirst = handler.Requests.Count;
        await second.EnsureCollectionAsync(default);

        Assert.True(callsAfterFirst >= 6);
        Assert.Equal(callsAfterFirst, handler.Requests.Count);
    }

    [Fact]
    public async Task QdrantSearchTextFallsBackToStopwordFilteredScrollOnLegacyQdrant()
    {
        var handler = new RecordingQdrantHandler(simulateLegacyQdrant: true);
        var state = new QdrantCollectionState();
        var store = new QdrantVectorStore(
            new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            new StubEmbeddingClient(4),
            Options.Create(new QdrantOptions { VectorSize = 4, CollectionName = "test-chunks" }),
            Options.Create(new RetrievalOptions { Hybrid = true, DefaultLimit = 5 }),
            NullLogger<QdrantVectorStore>.Instance,
            state);
        var scope = new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

        var hits = await store.SearchAsync("What is the travel approval process?", scope, 5, default);

        Assert.False(state.SupportsServerBm25);
        Assert.NotEmpty(hits);
        var scrollRequest = Assert.Single(handler.Requests, r => r.Uri.EndsWith("points/scroll", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(scrollRequest.Body!);
        var must = json.RootElement.GetProperty("filter").GetProperty("must");
        Assert.Equal(2, must.GetArrayLength());
        var tokenShould = must[1].GetProperty("should");
        var terms = tokenShould.EnumerateArray()
            .Select(e => e.GetProperty("match").GetProperty("text").GetString())
            .ToArray();
        Assert.Contains("travel", terms);
        Assert.Contains("approval", terms);
        Assert.DoesNotContain("what", terms);
        Assert.DoesNotContain("the", terms);
    }

    [Fact]
    public async Task QdrantReplaceDocumentChunksBatchesUpsertsBeforeTrailingDelete()
    {
        var handler = new RecordingQdrantHandler();
        var state = new QdrantCollectionState { Ensured = true };
        var store = new QdrantVectorStore(
            new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            new StubEmbeddingClient(4),
            Options.Create(new QdrantOptions { VectorSize = 4, CollectionName = "test-chunks" }),
            Options.Create(new RetrievalOptions { Hybrid = true }),
            NullLogger<QdrantVectorStore>.Instance,
            state);
        var doc = new DocumentRecord(Guid.NewGuid(), "tenant-a", "large.txt", "Eng", "k", DocumentState.Processing, DateTimeOffset.UtcNow);
        var chunks = Enumerable.Range(0, 150)
            .Select(i => new DocumentChunk(i, $"Chunk {i}", new float[4]))
            .ToArray();

        await store.ReplaceDocumentChunksAsync(doc, [], chunks, default);

        var put1 = handler.Requests[0];
        var put2 = handler.Requests[1];
        var trailingDelete = handler.Requests[2];
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("points?wait=false", put1.Uri, StringComparison.Ordinal);
        Assert.Contains("points?wait=true", put2.Uri, StringComparison.Ordinal);
        Assert.Contains("points/delete?wait=true", trailingDelete.Uri, StringComparison.Ordinal);
        Assert.Contains("\"gte\":150", trailingDelete.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void QdrantFuseRanksDistinguishesIdenticalTextByChunkIndex()
    {
        var docId = Guid.NewGuid();
        var vector = new[]
        {
            new RetrievedChunk(docId, "doc.md", "Repeated header", 0.9, 0),
            new RetrievedChunk(docId, "doc.md", "Repeated header", 0.8, 3)
        };

        var fused = QdrantVectorStore.FuseRanks(vector, [], 5, 60);

        Assert.Equal(2, fused.Count);
    }

    [Fact]
    public async Task BgeEmbeddingClientBatchesTextsInSingleRequest()
    {
        var handler = new RecordingEmbeddingHandler();
        var client = new BgeEmbeddingClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://embed.test/") },
            Options.Create(new EmbeddingOptions { Dimensions = 3 }),
            NullLogger<BgeEmbeddingClient>.Instance);

        var vectors = await client.EmbedBatchAsync(["alpha", "beta", "gamma"], isQuery: false, default);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(3, vectors.Count);
        Assert.All(vectors, v => Assert.Equal(3, v.Length));
    }

    [Fact]
    public async Task DocumentUploadServiceDerivesMimeFromExtensionAndHandlesConcurrentConflict()
    {
        var existing = new DocumentRecord(Guid.NewGuid(), "tenant-a", "notes.txt", "General", "tenant-a/existing/notes.txt",
            DocumentState.Ready, DateTimeOffset.UtcNow, "text/plain", 5, "fakehash");
        var repo = new RacingDuplicateRepository(existing);
        var storage = new TrackingStorage();
        var service = new DocumentUploadService(
            repo, storage, TimeProvider.System, Options.Create(new IngestionOptions()), NullLogger<DocumentUploadService>.Instance);

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var result = await service.UploadAsync("tenant-a", "notes.txt", null, "text/html", content, 5, default);

        Assert.False(result.Created);
        Assert.Equal(existing.Id, result.Document.Id);
        Assert.Empty(storage.SavedKeys);
    }

    [Fact]
    public async Task IndexModelSignsOutCookieOnSessionExpiredException()
    {
        var authService = new RecordingAuthService();
        var services = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(authService)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity([new Claim("sub", "alice")], CookieAuthenticationDefaults.AuthenticationScheme);
        httpContext.User = new ClaimsPrincipal(identity);

        var api = new ApiClient(
            new HttpClient(new FailingHandler()) { BaseAddress = new Uri("http://api.test/") },
            new TokenService(
                new HttpContextAccessor { HttpContext = httpContext },
                Options.Create(new UiOptions()).AsMonitor(),
                new DummyHttpClientFactory(),
                new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(
                    Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions())),
                NullLogger<TokenService>.Instance));

        var model = new IndexModel(api)
        {
            PageContext = new Microsoft.AspNetCore.Mvc.RazorPages.PageContext { HttpContext = httpContext }
        };

        var result = await model.OnGetAsync(default);

        var redirect = Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("/SignIn", redirect.PageName);
        Assert.Contains(CookieAuthenticationDefaults.AuthenticationScheme, authService.SignedOutSchemes);
    }

    [Fact]
    public async Task DocumentTextExtractorPreservesDocxTabsAndBreaks()
    {
        await using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(
                new Body(
                    new Paragraph(
                        new Run(
                            new Text("First"),
                            new TabChar(),
                            new Text("Second"),
                            new Break(),
                            new Text("Third")))));
        }

        stream.Position = 0;
        var extractor = new DocumentTextExtractor();
        var text = await extractor.ExtractAsync(stream, "sample.docx", default);

        Assert.Equal("First Second Third", text);
    }

    [Fact]
    public async Task DocumentTextExtractorRejectsOversizedTextInput()
    {
        var oversized = new string('a', DocumentTextExtractor.MaxExtractedChars + 1);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(oversized));
        var extractor = new DocumentTextExtractor();

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            extractor.ExtractAsync(stream, "huge.txt", default));
    }

    [Fact]
    public void Bm25ChunkRerankerReadsOptionsDynamically()
    {
        var opts = new MutableOptions<RetrievalOptions>(new RetrievalOptions { RrfRankConstant = 60, RerankWeight = 1.5 });
        var reranker = new Bm25ChunkReranker(opts);
        var c1 = new RetrievedChunk(Guid.NewGuid(), "a.md", "travel approval policy", 0.9, 0);
        var c2 = new RetrievedChunk(Guid.NewGuid(), "b.md", "travel policy travel policy", 0.8, 1);

        var first = reranker.Rerank("travel policy", [c1, c2], 2);
        opts.Value = new RetrievalOptions { RrfRankConstant = 60, RerankWeight = 0.1 };
        var second = reranker.Rerank("travel policy", [c1, c2], 2);

        Assert.NotEqual(first[0].Score, second[0].Score);
    }

    private sealed class EmptyVectorSearch : IVectorSearch
    {
        public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetrievedChunk>>([]);
    }

    private sealed class StubLlm : ILlmClient
    {
        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct) =>
            Task.FromResult(new LlmResponse("ok", "stub"));
    }

    private sealed class StubEmbeddingClient(int dims) : IEmbeddingClient
    {
        public string ModelId => "stub";
        public int Dimensions => dims;
        public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct) =>
            Task.FromResult(new float[dims]);
        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, bool isQuery, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<float[]>>(texts.Select(_ => new float[dims]).ToArray());
    }

    private sealed class RecordingQdrantHandler(bool simulateLegacyQdrant = false) : HttpMessageHandler
    {
        public List<(string Method, string Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var uri = request.RequestUri?.PathAndQuery ?? "";
            Requests.Add((request.Method.Method, uri, body));

            if (simulateLegacyQdrant && uri.EndsWith("/index", StringComparison.Ordinal) &&
                body?.Contains("bm25", StringComparison.OrdinalIgnoreCase) == true)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status\":{\"error\":\"Unsupported scoring\"}}", Encoding.UTF8, "application/json")
                };

            if (request.Method == HttpMethod.Get && uri.Contains("collections/", StringComparison.Ordinal))
                return JsonResponse(new { result = new { status = "green" } });

            if (uri.EndsWith("points/search", StringComparison.Ordinal))
                return JsonResponse(new { result = Array.Empty<object>() });

            if (uri.EndsWith("points/query", StringComparison.Ordinal))
            {
                if (simulateLegacyQdrant)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                var docId = Guid.NewGuid();
                return JsonResponse(new
                {
                    result = new
                    {
                        points = new[]
                        {
                            new { id = "1", score = 0.91, payload = new { document_id = docId, document_name = "travel.md", text = "Travel approval process requires manager sign-off.", chunk_index = 2 } }
                        }
                    }
                });
            }

            if (uri.EndsWith("points/scroll", StringComparison.Ordinal))
            {
                var docId = Guid.NewGuid();
                return JsonResponse(new
                {
                    result = new
                    {
                        points = new[]
                        {
                            new
                            {
                                score = 0.0,
                                payload = new
                                {
                                    document_id = docId,
                                    document_name = "travel.md",
                                    text = "Travel approval process requires manager sign-off.",
                                    chunk_index = 2
                                }
                            }
                        },
                        next_page_offset = (object?)null
                    }
                });
            }

            return JsonResponse(new { status = "ok" });
        }

        private static HttpResponseMessage JsonResponse(object payload) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
    }

    private sealed class RecordingEmbeddingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var count = doc.RootElement.GetProperty("inputs").GetArrayLength();
            var vectors = Enumerable.Range(0, count).Select(_ => new[] { 0.1f, 0.2f, 0.3f }).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(vectors), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class RacingDuplicateRepository(DocumentRecord existing) : IDocumentRepository
    {
        private bool _saved;
        public Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct) =>
            Task.FromResult<DocumentRecord?>(_saved ? existing : null);
        public Task SaveAsync(DocumentRecord document, CancellationToken ct)
        {
            _saved = true;
            throw new ConflictException("Duplicate");
        }
        public Task<IReadOnlyList<DocumentRecord>> ListReadableAsync(AccessScope scope, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentRecord>>([]);
        public Task<IReadOnlyList<DocumentRecord>> ListAllAsync(string tenantId, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentRecord>>([]);
        public Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(IEnumerable<Guid> documentIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentGrant>>([]);
        public Task<DocumentRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct) => Task.FromResult<DocumentRecord?>(null);
        public Task<IReadOnlyList<DocumentRecord>> GetManyAsync(IEnumerable<Guid> ids, string tenantId, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentRecord>>([]);
        public Task<IReadOnlyList<DocumentRecord>> ClaimPendingAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentRecord>>([]);
        public Task RequeueStaleProcessingAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
        public Task RequeueFailedAsync(DateTimeOffset olderThan, int maxAttempts, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> TryTransitionStateAsync(Guid id, string tenantId, DocumentState expectedState, int expectedAttempts, DocumentState state, string? failureReason, CancellationToken ct) => Task.FromResult(false);
        public Task ReplaceGrantsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, string tenantId, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(string tenantId, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrincipalSummary>>([]);
    }

    private sealed class TrackingStorage : IDocumentStorage
    {
        public HashSet<string> SavedKeys { get; } = [];
        public Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct)
        {
            var key = $"{tenantId}/{documentId:N}/{fileName}";
            SavedKeys.Add(key);
            return Task.FromResult(key);
        }
        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(string storageKey, CancellationToken ct)
        {
            SavedKeys.Remove(storageKey);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAuthService : IAuthenticationService
    {
        public List<string?> SignedOutSchemes { get; } = [];
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignedOutSchemes.Add(scheme);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Should fail before calling API");
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class MutableOptions<T>(T value) : IOptions<T> where T : class
    {
        public T Value { get; set; } = value;
    }
}

file static class OptionsMonitorExtensions
{
    public static IOptionsMonitor<T> AsMonitor<T>(this IOptions<T> options) where T : class =>
        new StaticOptionsMonitor<T>(options.Value);

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
