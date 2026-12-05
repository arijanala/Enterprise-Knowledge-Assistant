using KnowledgeAssistant.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>Used by `dotnet ef migrations` when no host is running.</summary>
public sealed class KnowledgeDbContextFactory : IDesignTimeDbContextFactory<KnowledgeDbContext>
{
    public KnowledgeDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Knowledge")
                         ?? "Host=localhost;Database=knowledge;Username=knowledge;Password=local-development-only";
        var options = new DbContextOptionsBuilder<KnowledgeDbContext>().UseNpgsql(connection).Options;
        return new KnowledgeDbContext(options);
    }
}
