using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAssistant.Infrastructure;

public static class OutboxJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed class PostgresDocumentRepository(KnowledgeDbContext db, TimeProvider clock) : IDocumentRepository
{
    public async Task<IReadOnlyList<DocumentRecord>> ListReadableAsync(AccessScope scope, CancellationToken ct)
    {
        var q = ReadableQuery(scope);
        if (q is null) return [];
        return await q.OrderByDescending(d => d.CreatedAt).Select(d => Map(d)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentRecord>> ListAllAsync(string tenantId, CancellationToken ct) =>
        await db.Documents.AsNoTracking().Where(d => d.TenantId == tenantId)
            .OrderByDescending(d => d.CreatedAt).Select(d => Map(d)).ToListAsync(ct);

    public async Task<DocumentPage> ListReadablePageAsync(
        AccessScope scope, string? query, bool onlyReady, int skip, int take, CancellationToken ct)
    {
        var q = ReadableQuery(scope);
        if (q is null) return new DocumentPage([], 0);
        if (onlyReady) q = q.Where(d => d.State == DocumentState.Ready);
        q = ApplySearch(q, query);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(d => d.CreatedAt)
            .Skip(skip).Take(take).Select(d => Map(d)).ToListAsync(ct);
        return new DocumentPage(items, total);
    }

    public async Task<DocumentPage> ListAllPageAsync(
        string tenantId, string? query, int skip, int take, CancellationToken ct)
    {
        var q = db.Documents.AsNoTracking().Where(d => d.TenantId == tenantId);
        q = ApplySearch(q, query);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(d => d.CreatedAt)
            .Skip(skip).Take(take).Select(d => Map(d)).ToListAsync(ct);
        return new DocumentPage(items, total);
    }

    private IQueryable<DocumentRow>? ReadableQuery(AccessScope scope)
    {
        var q = db.Documents.AsNoTracking().Where(d => d.TenantId == scope.TenantId);
        if (scope.IsAdministrator) return q;

        var users = scope.UserIds.ToArray();
        var groups = scope.Groups.ToArray();
        var roles = scope.Roles.ToArray();
        if (users.Length + groups.Length + roles.Length == 0) return null;
        return q.Where(d => db.Grants.Any(g => g.DocumentId == d.Id && g.Permission == PermissionLevel.Read &&
            (g.PrincipalType == PrincipalType.User && users.Contains(g.PrincipalId) ||
             g.PrincipalType == PrincipalType.Group && groups.Contains(g.PrincipalId) ||
             g.PrincipalType == PrincipalType.Role && roles.Contains(g.PrincipalId))));
    }

    private static IQueryable<DocumentRow> ApplySearch(IQueryable<DocumentRow> q, string? query)
    {
        var term = query?.Trim();
        if (string.IsNullOrEmpty(term)) return q;
        if (term.Length > 128) term = term[..128];
        var pattern = $"%{term}%";
        return q.Where(d => EF.Functions.ILike(d.Name, pattern) || EF.Functions.ILike(d.Department, pattern));
    }

    public async Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(IEnumerable<Guid> documentIds, CancellationToken ct)
    {
        var ids = documentIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        return await db.Grants.AsNoTracking().Where(g => ids.Contains(g.DocumentId))
            .Select(g => new DocumentGrant(g.DocumentId, g.PrincipalType, g.PrincipalId, g.Permission)).ToListAsync(ct);
    }

    public async Task<DocumentRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var d = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.TenantId == tenantId, ct);
        return d is null ? null : Map(d);
    }

    public async Task<IReadOnlyList<DocumentRecord>> GetManyAsync(IEnumerable<Guid> ids, string tenantId, CancellationToken ct)
    {
        var documentIds = ids.Distinct().ToArray();
        if (documentIds.Length == 0) return [];
        return await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenantId && documentIds.Contains(d.Id))
            .Select(d => Map(d))
            .ToListAsync(ct);
    }

    public async Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct)
    {
        var d = await db.Documents.AsNoTracking()
            .FirstOrDefaultAsync(d => d.TenantId == tenantId && d.ContentHash == contentHash, ct);
        return d is null ? null : Map(d);
    }

    public async Task SaveAsync(DocumentRecord d, CancellationToken ct)
    {
        db.Documents.Add(new DocumentRow
        {
            Id = d.Id,
            TenantId = d.TenantId,
            Name = d.Name,
            Department = d.Department,
            StorageKey = d.StorageKey,
            State = d.State,
            CreatedAt = d.CreatedAt,
            ContentType = d.ContentType,
            SizeBytes = d.SizeBytes,
            ContentHash = d.ContentHash,
            FailureReason = d.FailureReason,
            Attempts = d.Attempts,
            UpdatedAt = d.UpdatedAt ?? d.CreatedAt,
            ProcessingStartedAt = d.ProcessingStartedAt
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw new ConflictException("A document with the same content already exists.", ex);
        }
    }

    public async Task<IReadOnlyList<DocumentRecord>> ClaimPendingAsync(int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Documents
            .FromSqlInterpolated($"SELECT * FROM documents WHERE \"State\" = {(int)DocumentState.Pending} ORDER BY \"CreatedAt\" LIMIT {max} FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var row in rows)
        {
            row.State = DocumentState.Processing;
            row.Attempts++;
            row.ProcessingStartedAt = now;
            row.UpdatedAt = now;
            row.FailureReason = null;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public async Task RequeueStaleProcessingAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.Documents
            .Where(d => d.State == DocumentState.Processing && d.ProcessingStartedAt != null && d.ProcessingStartedAt < olderThan)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.State, DocumentState.Pending)
                .SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.FailureReason, "Processing lease expired; requeued."), ct);
    }

    public async Task RequeueFailedAsync(DateTimeOffset olderThan, int maxAttempts, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.Documents
            .Where(d => d.State == DocumentState.Failed && d.Attempts < maxAttempts && (d.UpdatedAt == null || d.UpdatedAt < olderThan))
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.State, DocumentState.Pending)
                .SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.FailureReason, (string?)null), ct);
    }

    public async Task<bool> TryTransitionStateAsync(Guid id, string tenantId, DocumentState expectedState, int expectedAttempts,
        DocumentState state, string? failureReason, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var updated = await db.Documents
            .Where(d => d.Id == id && d.TenantId == tenantId && d.State == expectedState && d.Attempts == expectedAttempts)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.State, state)
                .SetProperty(d => d.FailureReason, failureReason)
                .SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.ProcessingStartedAt, state == DocumentState.Processing ? now : (DateTimeOffset?)null), ct);
        return updated == 1;
    }

    public async Task ReplaceGrantsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Documents.AnyAsync(d => d.Id == id && d.TenantId == tenantId, ct))
            throw new KeyNotFoundException();
        if (grants.Any(g => g.DocumentId != id))
            throw new ArgumentException("Grant document ID mismatch.");

        await db.Grants.Where(g => g.DocumentId == id).ExecuteDeleteAsync(ct);
        db.Grants.AddRange(grants.Select(g => new GrantRow
        {
            DocumentId = id,
            PrincipalType = g.PrincipalType,
            PrincipalId = g.PrincipalId,
            Permission = g.Permission
        }));

        // Transactional outbox: the relational ACL change and the vector ACL update intent are
        // committed atomically. The worker retries Qdrant until it acknowledges the change.
        var payload = new DocumentAclPayload(tenantId, id, grants);
        db.Outbox.Add(new OutboxRow
        {
            Id = Guid.NewGuid(),
            Type = OutboxMessageType.DocumentAclUpdated,
            Payload = JsonSerializer.Serialize(payload, OutboxJson.Options),
            CreatedAt = clock.GetUtcNow(),
            NextAttemptAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteAsync(Guid id, string tenantId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.Documents.FirstOrDefaultAsync(d => d.Id == id && d.TenantId == tenantId, ct)
                  ?? throw new KeyNotFoundException();
        if (row.State != DocumentState.Deleting)
            throw new InvalidOperationException("A document must enter the deleting state before it can be removed.");
        db.Outbox.Add(new OutboxRow
        {
            Id = Guid.NewGuid(),
            Type = OutboxMessageType.DocumentDeleted,
            Payload = JsonSerializer.Serialize(new DocumentDeletedPayload(tenantId, id), OutboxJson.Options),
            CreatedAt = clock.GetUtcNow(),
            NextAttemptAt = clock.GetUtcNow()
        });
        db.Documents.Remove(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(string tenantId, CancellationToken ct)
    {
        var query = from g in db.Grants.AsNoTracking()
                    join d in db.Documents.AsNoTracking() on g.DocumentId equals d.Id
                    where d.TenantId == tenantId
                    group g by new { g.PrincipalType, g.PrincipalId } into grp
                    orderby grp.Key.PrincipalType, grp.Key.PrincipalId
                    select new PrincipalSummary(grp.Key.PrincipalType, grp.Key.PrincipalId, grp.Count());
        return await query.ToListAsync(ct);
    }

    private static DocumentRecord Map(DocumentRow d) => new(
        d.Id, d.TenantId, d.Name, d.Department, d.StorageKey, d.State, d.CreatedAt,
        d.ContentType, d.SizeBytes, d.ContentHash, d.FailureReason, d.Attempts, d.UpdatedAt, d.ProcessingStartedAt);
}

public sealed class PostgresOutboxStore(KnowledgeDbContext db, TimeProvider clock) : IOutboxStore
{
    public async Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Outbox
            .FromSqlInterpolated($"SELECT * FROM outbox_messages WHERE \"ProcessedAt\" IS NULL AND \"NextAttemptAt\" <= {now} AND (\"LeaseUntil\" IS NULL OR \"LeaseUntil\" < {now}) ORDER BY \"CreatedAt\" LIMIT {max} FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        foreach (var row in rows) row.LeaseUntil = now.AddMinutes(5);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return rows.Select(r => new OutboxMessage(r.Id, r.Type, r.Payload, r.Attempts, r.CreatedAt)).ToArray();
    }

    public async Task MarkProcessedAsync(Guid id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.Outbox.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.ProcessedAt, now)
            .SetProperty(o => o.LeaseUntil, (DateTimeOffset?)null)
            .SetProperty(o => o.LastError, (string?)null), ct);
    }

    public async Task MarkFailedAsync(Guid id, string error, DateTimeOffset nextAttemptAt, CancellationToken ct)
    {
        if (error.Length > 1024) error = error[..1024];
        await db.Outbox.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Attempts, o => o.Attempts + 1)
            .SetProperty(o => o.LastError, error)
            .SetProperty(o => o.NextAttemptAt, nextAttemptAt)
            .SetProperty(o => o.LeaseUntil, (DateTimeOffset?)null), ct);
    }
}
