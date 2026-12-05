using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAssistant.Infrastructure;

public sealed class KnowledgeDbContext(DbContextOptions<KnowledgeDbContext> options) : DbContext(options)
{
    public DbSet<DocumentRow> Documents => Set<DocumentRow>();
    public DbSet<GrantRow> Grants => Set<GrantRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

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
