using KnowledgeAssistant.Application;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Append-only audit trail for document lifecycle, ACL changes and chat activity.
/// Detail strings carry identifiers and counts only; never document or answer text.
/// </summary>
public sealed class PostgresAuditLog(KnowledgeDbContext db, TimeProvider clock) : IAuditLog
{
    public async Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct)
    {
        db.AuditEvents.Add(new AuditEventRow
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            Action = action.Length <= 64 ? action : action[..64],
            ResourceType = resourceType.Length <= 32 ? resourceType : resourceType[..32],
            ResourceId = Truncate(resourceId, 256),
            Detail = Truncate(detail, 1024),
            CorrelationId = Truncate(correlationId, 64),
            CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
        await db.AuditEvents.AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .OrderByDescending(e => e.CreatedAt)
            .Take(take)
            .Select(e => new AuditEntry(e.Id, e.ActorId, e.Action, e.ResourceType, e.ResourceId, e.Detail, e.CorrelationId, e.CreatedAt))
            .ToListAsync(ct);

    public async Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        await db.AuditEvents.Where(e => e.CreatedAt < olderThan).ExecuteDeleteAsync(ct);

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}

/// <summary>Stores explicit helpful/not-helpful signals for quality review.</summary>
public sealed class PostgresFeedbackStore(KnowledgeDbContext db, TimeProvider clock) : IFeedbackStore
{
    public async Task SaveAsync(string tenantId, string userId, AnswerFeedback feedback, CancellationToken ct)
    {
        db.AnswerFeedback.Add(new AnswerFeedbackRow
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Question = feedback.Question,
            Answer = feedback.Answer,
            Rating = feedback.Rating,
            Comment = feedback.Comment,
            CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<FeedbackEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
        await db.AnswerFeedback.AsNoTracking()
            .Where(f => f.TenantId == tenantId)
            .OrderByDescending(f => f.CreatedAt)
            .Take(take)
            .Select(f => new FeedbackEntry(f.Id, f.UserId, f.Question, f.Answer, f.Rating, f.Comment, f.CreatedAt))
            .ToListAsync(ct);

    public async Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        await db.AnswerFeedback.Where(f => f.CreatedAt < olderThan).ExecuteDeleteAsync(ct);
}

/// <summary>
/// Persists one row per answered turn so a reload restores the conversation. History remains
/// user- and tenant-scoped; it is never used as retrieval evidence.
/// </summary>
public sealed class PostgresChatHistoryStore(KnowledgeDbContext db, TimeProvider clock) : IChatHistoryStore
{
    public async Task AppendAsync(string tenantId, string userId, string question, string answer,
        string outcome, CancellationToken ct)
    {
        db.ChatMessages.Add(new ChatMessageRow
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Question = question,
            Answer = answer,
            Outcome = outcome,
            CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<ChatTurnRecord>> ListAsync(string tenantId, string userId, int take, CancellationToken ct) =>
        await db.ChatMessages.AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.UserId == userId)
            .OrderByDescending(m => m.CreatedAt)
            .Take(take)
            .Select(m => new ChatTurnRecord(m.Id, m.Question, m.Answer, m.Outcome, m.CreatedAt))
            .ToListAsync(ct);

    public async Task ClearAsync(string tenantId, string userId, CancellationToken ct) =>
        await db.ChatMessages.Where(m => m.TenantId == tenantId && m.UserId == userId).ExecuteDeleteAsync(ct);

    public async Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        await db.ChatMessages.Where(m => m.CreatedAt < olderThan).ExecuteDeleteAsync(ct);
}
