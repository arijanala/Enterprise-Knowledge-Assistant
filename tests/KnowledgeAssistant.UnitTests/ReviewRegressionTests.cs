using System.Globalization;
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
using Microsoft.Extensions.Diagnostics.HealthChecks;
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
                Options.Create(new CookieAuthenticationOptions()).AsMonitor(),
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

    [Fact]
    public async Task QdrantHybridSearchMergesTheSameChunkFromBothBranches()
    {
        var handler = new MergedChunkQdrantHandler();
        var store = new QdrantVectorStore(
            new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            new StubEmbeddingClient(4),
            Options.Create(new QdrantOptions { VectorSize = 4, CollectionName = "test-chunks" }),
            Options.Create(new RetrievalOptions { Hybrid = true, DefaultLimit = 5 }),
            NullLogger<QdrantVectorStore>.Instance,
            new QdrantCollectionState { Ensured = true });
        var scope = new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

        var hits = await store.SearchAsync("same chunk text", scope, 5, default);

        // Both branches return chunk 3 of the same document; fusion must collapse it to one hit.
        var merged = Assert.Single(hits);
        Assert.Equal(3, merged.ChunkIndex);
        var textQuery = Assert.Single(handler.Requests, r => r.Uri.EndsWith("points/query", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(textQuery.Body!);
        var payloadFields = json.RootElement.GetProperty("with_payload").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("chunk_index", payloadFields);
    }

    [Fact]
    public async Task QdrantDegradesToVectorOnlySearchWhenNoTextIndexCanBeCreated()
    {
        var handler = new RejectingTextIndexHandler();
        var state = new QdrantCollectionState();
        var store = new QdrantVectorStore(
            new HttpClient(handler) { BaseAddress = new Uri("http://qdrant.test/") },
            new StubEmbeddingClient(4),
            Options.Create(new QdrantOptions { VectorSize = 4, CollectionName = "test-chunks" }),
            Options.Create(new RetrievalOptions { Hybrid = true, DefaultLimit = 5 }),
            NullLogger<QdrantVectorStore>.Instance,
            state);
        var scope = new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

        var hits = await store.SearchAsync("travel approval", scope, 5, default);

        Assert.True(state.Ensured);
        Assert.True(state.TextSearchDisabled);
        Assert.NotEmpty(hits);
        Assert.DoesNotContain(handler.Requests, uri =>
            uri.EndsWith("points/query", StringComparison.Ordinal) || uri.EndsWith("points/scroll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DocumentUploadServiceReportsConflictWhileTheDuplicateIsBeingDeleted()
    {
        var deleting = new DocumentRecord(Guid.NewGuid(), "tenant-a", "notes.txt", "General", "tenant-a/x/notes.txt",
            DocumentState.Deleting, DateTimeOffset.UtcNow, "text/plain", 5, "fakehash");
        var repo = new DuplicateRepository(deleting);
        var storage = new TrackingStorage();
        var service = new DocumentUploadService(
            repo, storage, TimeProvider.System, Options.Create(new IngestionOptions()), NullLogger<DocumentUploadService>.Instance);

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var error = await Assert.ThrowsAsync<ConflictException>(() =>
            service.UploadAsync("tenant-a", "notes.txt", null, "text/plain", content, 5, default));

        Assert.Contains("being deleted", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, repo.SaveCalls);
        Assert.Empty(storage.SavedKeys);
    }

    [Fact]
    public async Task DocumentUploadServiceReportsConflictWhenTheRacingDuplicateIsBeingDeleted()
    {
        var deleting = new DocumentRecord(Guid.NewGuid(), "tenant-a", "notes.txt", "General", "tenant-a/x/notes.txt",
            DocumentState.Deleting, DateTimeOffset.UtcNow, "text/plain", 5, "fakehash");
        var repo = new RacingDuplicateRepository(deleting);
        var storage = new TrackingStorage();
        var service = new DocumentUploadService(
            repo, storage, TimeProvider.System, Options.Create(new IngestionOptions()), NullLogger<DocumentUploadService>.Instance);

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var error = await Assert.ThrowsAsync<ConflictException>(() =>
            service.UploadAsync("tenant-a", "notes.txt", null, "text/plain", content, 5, default));

        Assert.Contains("being deleted", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(storage.SavedKeys);
    }

    [Fact]
    public async Task DistributedCacheTicketStoreDropsACorruptEntryInsteadOfThrowing()
    {
        var cache = new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(
            Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions()));
        var store = new DistributedCacheTicketStore(cache);
        var options = new Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions();

        // Bytes that are not a serialized ticket at all.
        await cache.SetAsync("aegis-ui-ticket:garbage", Encoding.UTF8.GetBytes("not-a-serialized-ticket"), options);
        Assert.Null(await store.RetrieveAsync("garbage"));

        // A real ticket cut short, so the deserializer throws part-way through.
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")], "aegis-ui"));
        var properties = new AuthenticationProperties();
        properties.UpdateTokenValue("access_token", "token");
        var serialized = TicketSerializer.Default.Serialize(
            new AuthenticationTicket(principal, properties, "aegis-ui"));
        await cache.SetAsync("aegis-ui-ticket:truncated", serialized[..8], options);

        Assert.Null(await store.RetrieveAsync("truncated"));
        Assert.Null(await cache.GetAsync("aegis-ui-ticket:truncated"));
    }

    [Fact]
    public async Task OpenCodeHealthCheckCachesAFailureSoProbesDoNotRespawnTheProcess()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableTimeProvider(now);
        var cache = new OpenCodeHealthCheckCache();
        var check = new OpenCodeHealthCheck(
            Options.Create(new OpenCodeOptions { Model = "test-model", Executable = "aegis-missing-opencode-binary-xyz" }),
            cache,
            clock);
        const string key = "aegis-missing-opencode-binary-xyz|test-model";

        var first = await check.CheckHealthAsync(new HealthCheckContext());
        var cachedFirst = cache.TryGet(key, clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = await check.CheckHealthAsync(new HealthCheckContext());
        var cachedSecond = cache.TryGet(key, clock.GetUtcNow());

        Assert.Equal(HealthStatus.Unhealthy, first.Status);
        Assert.Equal(HealthStatus.Unhealthy, second.Status);
        Assert.NotNull(cachedFirst);
        Assert.NotNull(cachedSecond);
        // The second probe reused the cached failure instead of spawning the process again.
        Assert.Equal(cachedFirst!.ExpiresAt, cachedSecond!.ExpiresAt);
        Assert.Null(cache.TryGet(key, now.AddSeconds(6)));
    }

    [Fact]
    public async Task OpenCodeHealthCheckCachePublishesConsistentSnapshotsToConcurrentReaders()
    {
        var cache = new OpenCodeHealthCheckCache();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(1);

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
                cache.Publish(new CachedHealthResult("opencode|model", HealthCheckResult.Healthy("ok"), expiresAt));
        });
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                if (cache.TryGet("opencode|model", DateTimeOffset.UtcNow) is not { } result) continue;
                Assert.Equal(HealthStatus.Healthy, result.Result.Status);
            }
        })).ToArray();

        await Task.WhenAll([.. readers, writer]);

        Assert.NotNull(cache.TryGet("opencode|model", DateTimeOffset.UtcNow));
        Assert.Null(cache.TryGet("other-model", DateTimeOffset.UtcNow));
        Assert.Null(cache.TryGet("opencode|model", expiresAt.AddSeconds(1)));
    }

    [Fact]
    public async Task TokenServiceRefreshesOncePerSessionAndReusesTheRefreshedTicket()
    {
        var store = new InMemoryTicketStore();
        // StoreTokens is what SaveTokens does in the real handler; UpdateTokenValue only
        // changes a token that already exists.
        var properties = new AuthenticationProperties();
        properties.StoreTokens(
        [
            new AuthenticationToken { Name = "access_token", Value = "stale-token" },
            new AuthenticationToken { Name = "refresh_token", Value = "refresh-1" },
            new AuthenticationToken
            {
                Name = "expires_at",
                Value = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("o", CultureInfo.InvariantCulture)
            }
        ]);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")], "aegis-ui"));
        await store.RenewAsync("session-1", new AuthenticationTicket(principal, properties, "aegis-ui"));

        var authService = new StoreBackedAuthService(store, "aegis-ui");
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(authService)
                .BuildServiceProvider()
        };
        httpContext.Request.Headers.Cookie = "aegis-ui=session-1";

        var oidc = new OidcTokenHandler();
        var tokenService = new TokenService(
            new HttpContextAccessor { HttpContext = httpContext },
            Options.Create(new UiOptions { Authority = "http://oidc.test", ClientId = "knowledge-ui" }).AsMonitor(),
            Options.Create(new CookieAuthenticationOptions
            {
                Cookie = new CookieBuilder { Name = "aegis-ui" },
                SessionStore = store
            }).AsMonitor(),
            new FixedHttpClientFactory(oidc),
            new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(
                Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions())),
            NullLogger<TokenService>.Instance);

        var tokens = await Task.WhenAll(
            tokenService.GetAccessTokenAsync(default),
            tokenService.GetAccessTokenAsync(default));

        // One Keycloak call proves the second request read the refreshed ticket from the store.
        Assert.Equal(1, oidc.TokenCalls);
        Assert.All(tokens, token => Assert.Equal("fresh-token", token));
        // No new session key: the refreshed ticket replaced the existing one.
        Assert.Equal(0, authService.SignInCalls);
        Assert.NotNull(await store.RetrieveAsync("session-1"));
    }

    private sealed class MergedChunkQdrantHandler : HttpMessageHandler
    {
        private static readonly Guid DocumentId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        public List<(string Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.PathAndQuery ?? "";
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((uri, body));

            if (request.Method == HttpMethod.Get)
                return Json(new { result = new { status = "green" } });

            var payload = new
            {
                document_id = DocumentId,
                document_name = "policy.md",
                text = "Same chunk text",
                chunk_index = 3
            };

            if (uri.EndsWith("points/search", StringComparison.Ordinal))
                return Json(new { result = new[] { new { score = 0.9, payload } } });

            if (uri.EndsWith("points/query", StringComparison.Ordinal))
                return Json(new { result = new { points = new[] { new { id = "1", score = 4.2, payload } } } });

            return Json(new { result = new { status = "ok" } });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    private sealed class RejectingTextIndexHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.PathAndQuery ?? "";
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(uri);

            if (request.Method == HttpMethod.Get)
                return Json(new { result = new { status = "green" } });

            if (request.Method == HttpMethod.Put && uri.EndsWith("/index", StringComparison.Ordinal) &&
                body?.Contains("\"text\"", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status\":{\"error\":\"Unsupported text index\"}}", Encoding.UTF8, "application/json")
                };

            if (request.Method == HttpMethod.Put)
                return Json(new { result = new { status = "ok" } });

            if (uri.EndsWith("points/search", StringComparison.Ordinal))
                return Json(new
                {
                    result = new[]
                    {
                        new
                        {
                            score = 0.9,
                            payload = new { document_id = Guid.NewGuid(), document_name = "vector.md", text = "Vector only passage", chunk_index = 0 }
                        }
                    }
                });

            return Json(new { result = new { status = "ok" } });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    private sealed class DuplicateRepository(DocumentRecord existing) : IDocumentRepository
    {
        public int SaveCalls { get; private set; }
        public Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct) =>
            Task.FromResult<DocumentRecord?>(existing);
        public Task SaveAsync(DocumentRecord document, CancellationToken ct)
        {
            SaveCalls++;
            throw new ConflictException("A document with the same content already exists.");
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

    /// <summary>
    /// In-memory <see cref="ITicketStore"/> double. It copies each ticket so a request only sees
    /// updated tokens after the store is written again, like the distributed store does.
    /// </summary>
    private sealed class InMemoryTicketStore : ITicketStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, AuthenticationTicket> _entries = new();

        public async Task<string> StoreAsync(AuthenticationTicket ticket)
        {
            var key = Guid.NewGuid().ToString("N");
            await RenewAsync(key, ticket);
            return key;
        }

        public Task RenewAsync(string key, AuthenticationTicket ticket)
        {
            var copy = Clone(ticket);
            lock (_gate) _entries[key] = copy;
            return Task.CompletedTask;
        }

        public Task<AuthenticationTicket?> RetrieveAsync(string key)
        {
            AuthenticationTicket? copy;
            lock (_gate) copy = _entries.TryGetValue(key, out var ticket) ? Clone(ticket) : null;
            return Task.FromResult(copy);
        }

        public Task RemoveAsync(string key)
        {
            lock (_gate) _entries.Remove(key);
            return Task.CompletedTask;
        }

        public AuthenticationTicket? Read(string key)
        {
            lock (_gate) return _entries.TryGetValue(key, out var ticket) ? Clone(ticket) : null;
        }

        private static AuthenticationTicket Clone(AuthenticationTicket ticket)
        {
            var properties = new AuthenticationProperties
            {
                RedirectUri = ticket.Properties.RedirectUri,
                IsPersistent = ticket.Properties.IsPersistent,
                IssuedUtc = ticket.Properties.IssuedUtc,
                ExpiresUtc = ticket.Properties.ExpiresUtc
            };
            foreach (var (name, value) in ticket.Properties.Items) properties.Items[name] = value;
            foreach (var (name, value) in ticket.Properties.Parameters) properties.Parameters[name] = value;
            return new AuthenticationTicket(
                new ClaimsPrincipal(ticket.Principal.Identities), properties, ticket.AuthenticationScheme);
        }
    }

    private sealed class StoreBackedAuthService(ITicketStore store, string cookieName) : IAuthenticationService
    {
        public int SignInCalls { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            var key = context.Request.Cookies[cookieName];
            if (string.IsNullOrEmpty(key)) return Task.FromResult(AuthenticateResult.NoResult());
            var ticket = store.RetrieveAsync(key).GetAwaiter().GetResult();
            return Task.FromResult(ticket is null ? AuthenticateResult.NoResult() : AuthenticateResult.Success(ticket));
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignInCalls++;
            var key = context.Request.Cookies[cookieName];
            if (string.IsNullOrEmpty(key)) return Task.CompletedTask;
            return store.RenewAsync(key, new AuthenticationTicket(principal, properties!, scheme ?? cookieName));
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private sealed class OidcTokenHandler : HttpMessageHandler
    {
        private int _tokenCalls;
        public int TokenCalls => Volatile.Read(ref _tokenCalls);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            if (uri.Contains("openid-configuration", StringComparison.Ordinal))
                return Json(new { token_endpoint = "http://oidc.test/token" });

            Interlocked.Increment(ref _tokenCalls);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains("grant_type=refresh_token", body, StringComparison.Ordinal);
            return Json(new
            {
                access_token = "fresh-token",
                expires_in = 300,
                refresh_token = "refresh-2",
                token_type = "Bearer"
            });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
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
