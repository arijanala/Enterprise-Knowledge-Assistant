using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAssistant.Infrastructure;

public sealed class KnowledgeDbContext(DbContextOptions<KnowledgeDbContext> options) : DbContext(options)
{
    public DbSet<DocumentRow> Documents => Set<DocumentRow>();
    public DbSet<GrantRow> Grants => Set<GrantRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();
    public DbSet<AuditEventRow> AuditEvents => Set<AuditEventRow>();
    public DbSet<AnswerFeedbackRow> AnswerFeedback => Set<AnswerFeedbackRow>();
    public DbSet<ChatMessageRow> ChatMessages => Set<ChatMessageRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<DocumentRow>(e =>
        {
            e.ToTable("documents");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(512).IsRequired();
            e.Property(x => x.Department).HasMaxLength(128).IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(1024).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(256);
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.FailureReason).HasMaxLength(1024);
            e.Property(x => x.State).HasConversion<int>();
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => new { x.State, x.CreatedAt });
            e.HasIndex(x => new { x.TenantId, x.ContentHash }).IsUnique().HasFilter("\"ContentHash\" IS NOT NULL");
        });

        b.Entity<GrantRow>(e =>
        {
            e.ToTable("document_grants");
            e.HasKey(x => new { x.DocumentId, x.PrincipalType, x.PrincipalId });
            e.Property(x => x.PrincipalId).HasMaxLength(256).IsRequired();
            e.Property(x => x.PrincipalType).HasConversion<int>();
            e.Property(x => x.Permission).HasConversion<int>();
            e.HasOne<DocumentRow>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.PrincipalType, x.PrincipalId });
        });

        b.Entity<OutboxRow>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<int>();
            e.Property(x => x.Payload).HasColumnType("text").IsRequired();
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.HasIndex(x => new { x.ProcessedAt, x.NextAttemptAt });
        });

        b.Entity<AuditEventRow>(e =>
        {
            e.ToTable("audit_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ActorId).HasMaxLength(256).IsRequired();
            e.Property(x => x.Action).HasMaxLength(64).IsRequired();
            e.Property(x => x.ResourceType).HasMaxLength(32).IsRequired();
            e.Property(x => x.ResourceId).HasMaxLength(256);
            e.Property(x => x.Detail).HasMaxLength(1024);
            e.Property(x => x.CorrelationId).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<AnswerFeedbackRow>(e =>
        {
            e.ToTable("answer_feedback");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(256).IsRequired();
            e.Property(x => x.Question).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Answer).HasColumnType("text").IsRequired();
            e.Property(x => x.Rating).HasMaxLength(8).IsRequired();
            e.Property(x => x.Comment).HasMaxLength(1000);
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<ChatMessageRow>(e =>
        {
            e.ToTable("chat_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(256).IsRequired();
            e.Property(x => x.Question).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Answer).HasColumnType("text").IsRequired();
            e.Property(x => x.Outcome).HasMaxLength(32).IsRequired();
            e.HasIndex(x => new { x.TenantId, x.UserId, x.CreatedAt });
            e.HasIndex(x => x.CreatedAt);
        });
    }
}

public sealed class DocumentRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Department { get; set; } = "";
    public string StorageKey { get; set; } = "";
    public DocumentState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? ContentType { get; set; }
    public long SizeBytes { get; set; }
    public string? ContentHash { get; set; }
    public string? FailureReason { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? ProcessingStartedAt { get; set; }
}

public sealed class GrantRow
{
    public Guid DocumentId { get; set; }
    public PrincipalType PrincipalType { get; set; }
    public string PrincipalId { get; set; } = "";
    public PermissionLevel Permission { get; set; }
}

public sealed class OutboxRow
{
    public Guid Id { get; set; }
    public OutboxMessageType Type { get; set; }
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastError { get; set; }
}

public sealed class AuditEventRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string Action { get; set; } = "";
    public string ResourceType { get; set; } = "";
    public string? ResourceId { get; set; }
    public string? Detail { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AnswerFeedbackRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Rating { get; set; } = "";
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ChatMessageRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Outcome { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
