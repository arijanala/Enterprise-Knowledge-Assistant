using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace KnowledgeAssistant.IntegrationTests;

public sealed class InMemoryStorage : IDocumentStorage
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
        Files.TryGetValue(storageKey, out var bytes)
            ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
            : throw new ResourceNotFoundException("Document content is not available.");

    public Task DeleteAsync(string storageKey, CancellationToken ct)
    {
        Files.Remove(storageKey);
        return Task.CompletedTask;
    }
}

public sealed class FakeEmbeddingClient(int dimensions = 384) : IEmbeddingClient
{
    private int _calls;
    public string ModelId => "fake-embedding";
    public int Dimensions => dimensions;
    public int Calls => Volatile.Read(ref _calls);

    public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        var vector = new float[dimensions];
        for (var i = 0; i < dimensions; i++) vector[i] = (text.Length + i) % 11 / 11f;
        return Task.FromResult(vector);
    }
}

public sealed class RecordingVectorStore : IVectorIndexWriter, IVectorAclWriter
{
    private readonly object _gate = new();
    private readonly List<(DocumentRecord Document, IReadOnlyList<DocumentGrant> Grants, IReadOnlyList<DocumentChunk> Chunks)> _upserts = new();
    private readonly List<(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants)> _aclUpdates = new();
    private readonly List<(string TenantId, Guid DocumentId)> _deletes = new();

    public int EnsureCalls { get; private set; }
    public IReadOnlyList<(DocumentRecord Document, IReadOnlyList<DocumentGrant> Grants, IReadOnlyList<DocumentChunk> Chunks)> Upserts => _upserts;
    public IReadOnlyList<(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants)> AclUpdates => _aclUpdates;
    public IReadOnlyList<(string TenantId, Guid DocumentId)> Deletes => _deletes;

    public Task EnsureCollectionAsync(CancellationToken ct)
    {
        EnsureCalls++;
        return Task.CompletedTask;
    }

    public Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct)
    {
        lock (_gate) _upserts.Add((document, grants, chunks));
        return Task.CompletedTask;
    }

    public Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        lock (_gate) _aclUpdates.Add((tenantId, documentId, grants));
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        lock (_gate) _deletes.Add((tenantId, documentId));
        return Task.CompletedTask;
    }
}

public sealed class FakeHostEnvironment(string contentRoot) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Testing";
    public string ApplicationName { get; set; } = "KnowledgeAssistant.IntegrationTests";
    public string ContentRootPath { get; set; } = contentRoot;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
