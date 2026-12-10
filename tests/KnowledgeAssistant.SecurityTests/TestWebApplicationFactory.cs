using System.Security.Claims;
using System.Text.Encodings.Web;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.SecurityTests;

public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Sub", out var subject) || string.IsNullOrWhiteSpace(subject))
            return Task.FromResult(AuthenticateResult.NoResult());

        var tenant = Request.Headers["X-Test-Tenant"].ToString();
        var roles = Split(Request.Headers["X-Test-Roles"].ToString());
        var groups = Split(Request.Headers["X-Test-Groups"].ToString());
        var claims = new List<Claim>
        {
            new("sub", subject.ToString()),
            new("tenant_id", tenant),
            new("preferred_username", subject.ToString())
        };
        claims.AddRange(roles.Select(role => new Claim("roles", role)));
        claims.AddRange(groups.Select(group => new Claim("groups", group)));
        var identity = new ClaimsIdentity(claims, SchemeName, "preferred_username", "roles");
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    private static string[] Split(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    public InMemoryDocumentRepository Repository { get; } = new(TimeProvider.System);
    public FakeVectorSearch VectorSearch { get; } = new();
    public FakeLlmClient Llm { get; } = new();
    public FakeEmbeddingClient Embeddings { get; } = new();
    public FakeVectorWriter VectorWriter { get; } = new();
    public InMemoryDocumentStorage Storage { get; } = new();
    public FakeTextExtractor Extractor { get; } = new();
    public InMemoryAuditLog Audit { get; } = new();
    public InMemoryFeedbackStore Feedback { get; } = new();
    public InMemoryChatHistoryStore ChatHistory { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:AutoMigrate", "false");
        builder.UseSetting("OpenCode:Model", "test-model");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDocumentRepository>();
            services.RemoveAll<IVectorSearch>();
            services.RemoveAll<ILlmClient>();
            services.RemoveAll<IEmbeddingClient>();
            services.RemoveAll<IVectorAclWriter>();
            services.RemoveAll<IVectorIndexWriter>();
            services.RemoveAll<IDocumentStorage>();
            services.RemoveAll<IDocumentTextExtractor>();
            services.RemoveAll<IAuditLog>();
            services.RemoveAll<IFeedbackStore>();
            services.RemoveAll<IChatHistoryStore>();

            services.AddSingleton<IDocumentRepository>(Repository);
            services.AddSingleton<IVectorSearch>(VectorSearch);
            services.AddSingleton<ILlmClient>(Llm);
            services.AddSingleton<IEmbeddingClient>(Embeddings);
            services.AddSingleton<IVectorAclWriter>(VectorWriter);
            services.AddSingleton<IVectorIndexWriter>(VectorWriter);
            services.AddSingleton<IDocumentStorage>(Storage);
            services.AddSingleton<IDocumentTextExtractor>(Extractor);
            services.AddSingleton<IAuditLog>(Audit);
            services.AddSingleton<IFeedbackStore>(Feedback);
            services.AddSingleton<IChatHistoryStore>(ChatHistory);

            services.AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        });
    }

    public HttpClient Client(string subject = "alice", string tenant = "tenant-a", string roles = "employee", string groups = "")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Sub", subject);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant);
        client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (!string.IsNullOrWhiteSpace(groups)) client.DefaultRequestHeaders.Add("X-Test-Groups", groups);
        return client;
    }
}

public sealed class FakeVectorSearch : IVectorSearch
{
    public List<RetrievedChunk> Chunks { get; } = new();
    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        if (Failure is not null) throw Failure;
        return Task.FromResult<IReadOnlyList<RetrievedChunk>>(Chunks.Take(limit).ToArray());
    }
}

public sealed class FakeLlmClient : ILlmClient
{
    public string Answer { get; set; } = "Grounded answer.";
    public Exception? Failure { get; set; }
    public LlmRequest? LastRequest { get; private set; }

    public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
    {
        LastRequest = request;
        if (Failure is not null) throw Failure;
        return Task.FromResult(new LlmResponse(Answer, "fake-model"));
    }
}

public sealed class FakeEmbeddingClient : IEmbeddingClient
{
    public string ModelId => "BAAI/bge-small-en-v1.5";
    public int Dimensions => 384;
    public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct) => Task.FromResult(new float[Dimensions]);
}

public sealed class FakeVectorWriter : IVectorAclWriter, IVectorIndexWriter
{
    public List<(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants)> AclUpdates { get; } = new();
    public List<(string TenantId, Guid DocumentId)> Deletes { get; } = new();
    public int Ensured { get; private set; }

    public Task EnsureCollectionAsync(CancellationToken ct) { Ensured++; return Task.CompletedTask; }
    public Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct) => Task.CompletedTask;
    public Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        AclUpdates.Add((tenantId, documentId, grants));
        return Task.CompletedTask;
    }
    public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        Deletes.Add((tenantId, documentId));
        return Task.CompletedTask;
    }
}

public sealed class InMemoryDocumentStorage : IDocumentStorage
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public async Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var key = $"{tenantId}/{documentId:N}/{fileName}";
        Files[key] = buffer.ToArray();
        return key;
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct) =>
        Task.FromResult<Stream>(new MemoryStream(Files[storageKey], writable: false));

    public Task DeleteAsync(string storageKey, CancellationToken ct)
    {
        Files.Remove(storageKey);
        return Task.CompletedTask;
    }
}

public sealed class FakeTextExtractor : IDocumentTextExtractor
{
    public bool Supports(string fileName) => true;
    public Task<string> ExtractAsync(Stream content, string fileName, CancellationToken ct) => Task.FromResult("Extracted policy text.");
}

public sealed class InMemoryAuditLog : IAuditLog
{
    private readonly List<(string TenantId, AuditEntry Entry)> _entries = [];

    public IReadOnlyList<AuditEntry> Entries
    {
        get { lock (_entries) return _entries.Select(x => x.Entry).ToArray(); }
    }

    public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct)
    {
        lock (_entries)
        {
            _entries.Add((tenantId, new AuditEntry(Guid.NewGuid(), actorId, action, resourceType,
                resourceId, detail, correlationId, DateTimeOffset.UtcNow)));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct)
    {
        lock (_entries)
        {
            return Task.FromResult<IReadOnlyList<AuditEntry>>(_entries
                .Where(x => x.TenantId == tenantId)
                .Select(x => x.Entry)
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToArray());
        }
    }

    public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_entries) _entries.RemoveAll(x => x.Entry.CreatedAt < olderThan);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryFeedbackStore : IFeedbackStore
{
    private readonly List<(string TenantId, string UserId, FeedbackEntry Entry)> _entries = [];

    public IReadOnlyList<FeedbackEntry> Entries
    {
        get { lock (_entries) return _entries.Select(x => x.Entry).ToArray(); }
    }

    public Task SaveAsync(string tenantId, string userId, AnswerFeedback feedback, CancellationToken ct)
    {
        lock (_entries)
        {
            _entries.Add((tenantId, userId, new FeedbackEntry(Guid.NewGuid(), userId, feedback.Question,
                feedback.Answer, feedback.Rating, feedback.Comment, DateTimeOffset.UtcNow)));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeedbackEntry>> ListAsync(string tenantId, int take, CancellationToken ct)
    {
        lock (_entries)
        {
            return Task.FromResult<IReadOnlyList<FeedbackEntry>>(_entries
                .Where(x => x.TenantId == tenantId)
                .Select(x => x.Entry)
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToArray());
        }
    }

    public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_entries) _entries.RemoveAll(x => x.Entry.CreatedAt < olderThan);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryChatHistoryStore : IChatHistoryStore
{
    private readonly List<(string TenantId, string UserId, ChatTurnRecord Entry)> _entries = [];

    public IReadOnlyList<ChatTurnRecord> Entries
    {
        get { lock (_entries) return _entries.Select(x => x.Entry).ToArray(); }
    }

    public Task AppendAsync(string tenantId, string userId, string question, string answer,
        string outcome, CancellationToken ct)
    {
        lock (_entries)
        {
            _entries.Add((tenantId, userId, new ChatTurnRecord(Guid.NewGuid(), question, answer,
                outcome, DateTimeOffset.UtcNow)));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChatTurnRecord>> ListAsync(string tenantId, string userId, int take, CancellationToken ct)
    {
        lock (_entries)
        {
            return Task.FromResult<IReadOnlyList<ChatTurnRecord>>(_entries
                .Where(x => x.TenantId == tenantId && x.UserId == userId)
                .Select(x => x.Entry)
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToArray());
        }
    }

    public Task ClearAsync(string tenantId, string userId, CancellationToken ct)
    {
        lock (_entries) _entries.RemoveAll(x => x.TenantId == tenantId && x.UserId == userId);
        return Task.CompletedTask;
    }

    public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_entries) _entries.RemoveAll(x => x.Entry.CreatedAt < olderThan);
        return Task.CompletedTask;
    }
}
