using System.Collections.Concurrent;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Infrastructure;

// Development adapter only. Replace with the PostgreSQL implementation before production deployment.
public sealed class InMemoryDocumentRepository(TimeProvider clock) : IDocumentRepository
{
    private readonly ConcurrentDictionary<Guid, DocumentRecord> _documents = new();
    private readonly ConcurrentDictionary<Guid, DocumentGrant[]> _grants = new();
    private readonly object _gate = new();

    public Task<IReadOnlyList<DocumentRecord>> ListReadableAsync(AccessScope scope, CancellationToken ct)
    {
        IReadOnlyList<DocumentRecord> result = _documents.Values
            .Where(d => scope.CanRead(d, _grants.GetValueOrDefault(d.Id, [])))
            .OrderByDescending(d => d.CreatedAt)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<DocumentRecord>> ListAllAsync(string tenantId, CancellationToken ct)
    {
        IReadOnlyList<DocumentRecord> result = _documents.Values
            .Where(d => d.TenantId == tenantId)
            .OrderByDescending(d => d.CreatedAt)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(IEnumerable<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DocumentGrant>>(ids.Distinct().SelectMany(id => _grants.GetValueOrDefault(id, [])).ToArray());

    public Task<DocumentRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct) =>
        Task.FromResult(_documents.TryGetValue(id, out var d) && d.TenantId == tenantId ? d : null);

    public Task<IReadOnlyList<DocumentRecord>> GetManyAsync(IEnumerable<Guid> ids, string tenantId, CancellationToken ct)
    {
        var requested = ids.ToHashSet();
        IReadOnlyList<DocumentRecord> result = _documents.Values
            .Where(d => d.TenantId == tenantId && requested.Contains(d.Id))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct) =>
        Task.FromResult(_documents.Values.FirstOrDefault(d => d.TenantId == tenantId && d.ContentHash == contentHash));

    public Task SaveAsync(DocumentRecord document, CancellationToken ct)
    {
        _documents[document.Id] = document;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DocumentRecord>> ClaimPendingAsync(int max, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var claimed = _documents.Values
                .Where(d => d.State == DocumentState.Pending)
                .OrderBy(d => d.CreatedAt)
                .Take(max)
                .Select(d => d with
                {
                    State = DocumentState.Processing,
                    Attempts = d.Attempts + 1,
                    ProcessingStartedAt = now,
                    UpdatedAt = now,
                    FailureReason = null
                })
                .ToArray();
            foreach (var document in claimed) _documents[document.Id] = document;
            return Task.FromResult<IReadOnlyList<DocumentRecord>>(claimed);
        }
    }

    public Task RequeueStaleProcessingAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var document in _documents.Values.Where(d => d.State == DocumentState.Processing && d.ProcessingStartedAt is not null && d.ProcessingStartedAt < olderThan).ToArray())
                _documents[document.Id] = document with { State = DocumentState.Pending, UpdatedAt = clock.GetUtcNow(), FailureReason = "Processing lease expired." };
        }
        return Task.CompletedTask;
    }

    public Task RequeueFailedAsync(DateTimeOffset olderThan, int maxAttempts, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var document in _documents.Values.Where(d => d.State == DocumentState.Failed && d.Attempts < maxAttempts && (d.UpdatedAt is null || d.UpdatedAt < olderThan)).ToArray())
                _documents[document.Id] = document with { State = DocumentState.Pending, UpdatedAt = clock.GetUtcNow(), FailureReason = null };
        }
        return Task.CompletedTask;
    }

    public Task<bool> TryTransitionStateAsync(Guid id, string tenantId, DocumentState expectedState, int expectedAttempts,
        DocumentState state, string? failureReason, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_documents.TryGetValue(id, out var document) && document.TenantId == tenantId &&
                document.State == expectedState && document.Attempts == expectedAttempts)
            {
                var now = clock.GetUtcNow();
                _documents[id] = document with
                {
                    State = state,
                    FailureReason = failureReason,
                    UpdatedAt = now,
                    ProcessingStartedAt = state == DocumentState.Processing ? now : null
                };
                return Task.FromResult(true);
            }
        }
        return Task.FromResult(false);
    }

    public Task ReplaceGrantsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        if (!_documents.TryGetValue(id, out var doc) || doc.TenantId != tenantId) throw new KeyNotFoundException();
        if (grants.Any(x => x.DocumentId != id)) throw new ArgumentException("Grant document ID mismatch.");
        _grants[id] = grants.ToArray();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, string tenantId, CancellationToken ct)
    {
        if (!_documents.TryGetValue(id, out var doc) || doc.TenantId != tenantId || doc.State != DocumentState.Deleting)
            throw new KeyNotFoundException();
        _documents.TryRemove(id, out _);
        _grants.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(string tenantId, CancellationToken ct)
    {
        var result = (from grant in _grants
                      join document in _documents on grant.Key equals document.Key
                      where document.Value.TenantId == tenantId
                      from g in grant.Value
                      group g by new { g.PrincipalType, g.PrincipalId } into grp
                      select new PrincipalSummary(grp.Key.PrincipalType, grp.Key.PrincipalId, grp.Count()))
            .ToArray();
        return Task.FromResult<IReadOnlyList<PrincipalSummary>>(result);
    }
}
