using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace KnowledgeAssistant.UnitTests;

public sealed class DocumentManagementServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static DocumentRecord Document(DocumentState state = DocumentState.Ready) =>
        new(Guid.NewGuid(), "tenant-a", "policy.pdf", "HR", "tenant-a/doc/policy.pdf", state, Now, "application/pdf", 10, "hash");

    private static AccessScope Scope(string subject = "user-alice", bool admin = false) =>
        new("tenant-a", new HashSet<string> { subject }, new HashSet<string>(), new HashSet<string> { "employee" }, admin);

    private static DocumentManagementService Service(IDocumentRepository repository) =>
        new(repository, new FakeStorage(), TimeProvider.System, NullLogger<DocumentManagementService>.Instance);

    [Fact]
    public async Task UnauthorizedUserCannotReadDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document();
        await repository.SaveAsync(document, default);

        var result = await Service(repository).GetAuthorizedAsync(document.Id, Scope("user-bob"), default);

        Assert.Null(result);
    }

    [Fact]
    public async Task ExplicitGrantAllowsRead()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document();
        await repository.SaveAsync(document, default);
        await repository.ReplaceGrantsAsync(document.Id, document.TenantId,
            [new DocumentGrant(document.Id, PrincipalType.User, "user-alice", PermissionLevel.Read)], default);

        var result = await Service(repository).GetAuthorizedAsync(document.Id, Scope(), default);

        Assert.NotNull(result);
        Assert.Equal(document.Id, result!.Id);
    }

    [Fact]
    public async Task AdministratorCanReadWithoutGrant()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document();
        await repository.SaveAsync(document, default);

        var result = await Service(repository).GetAuthorizedAsync(document.Id, Scope(admin: true), default);

        Assert.NotNull(result);
    }

    [Fact]
    public async Task BatchDocumentReadIsDeduplicatedAndTenantScoped()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var ownDocument = Document();
        var otherTenantDocument = ownDocument with { Id = Guid.NewGuid(), TenantId = "tenant-b" };
        await repository.SaveAsync(ownDocument, default);
        await repository.SaveAsync(otherTenantDocument, default);

        var result = await repository.GetManyAsync([ownDocument.Id, ownDocument.Id, otherTenantDocument.Id], "tenant-a", default);

        Assert.Single(result);
        Assert.Equal(ownDocument.Id, result[0].Id);
    }

    [Fact]
    public async Task DeleteRejectsDocumentBeingProcessed()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document(DocumentState.Processing);
        await repository.SaveAsync(document, default);

        await Assert.ThrowsAsync<ConflictException>(() => Service(repository).DeleteAsync(document.Id, document.TenantId, default));
    }

    [Fact]
    public async Task DeleteRemovesReadyDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document();
        await repository.SaveAsync(document, default);

        var deleted = await Service(repository).DeleteAsync(document.Id, document.TenantId, default);

        Assert.True(deleted);
        Assert.Null(await repository.GetAsync(document.Id, document.TenantId, default));
    }

    [Fact]
    public async Task DuplicateGrantIsRejected()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document();
        await repository.SaveAsync(document, default);
        var grants = new[]
        {
            new DocumentGrant(document.Id, PrincipalType.User, "user-alice", PermissionLevel.Read),
            new DocumentGrant(document.Id, PrincipalType.User, "user-alice", PermissionLevel.Read)
        };

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            Service(repository).SetPermissionsAsync(document.Id, document.TenantId, grants, default));
    }

    [Fact]
    public async Task ReindexRejectsProcessingDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = Document(DocumentState.Processing);
        await repository.SaveAsync(document, default);

        await Assert.ThrowsAsync<ConflictException>(() => Service(repository).ReindexAsync(document.Id, document.TenantId, default));
    }

    private sealed class FakeStorage : IDocumentStorage
    {
        private readonly Dictionary<string, byte[]> _files = new();
        public Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            var key = $"{tenantId}/{documentId:N}/{fileName}";
            _files[key] = buffer.ToArray();
            return Task.FromResult(key);
        }
        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream(_files[storageKey], writable: false));
        public Task DeleteAsync(string storageKey, CancellationToken ct)
        {
            _files.Remove(storageKey);
            return Task.CompletedTask;
        }
    }
}
