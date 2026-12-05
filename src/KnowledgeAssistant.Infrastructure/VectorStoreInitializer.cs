using KnowledgeAssistant.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Best-effort Qdrant collection/index bootstrap. A failure is logged and readiness reports
/// unhealthy; ingestion and search still fail closed rather than using an unfiltered store.
/// </summary>
public sealed class VectorStoreInitializer(IServiceScopeFactory scopeFactory, ILogger<VectorStoreInitializer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var writer = scope.ServiceProvider.GetRequiredService<IVectorIndexWriter>();
            await writer.EnsureCollectionAsync(stoppingToken);
            logger.LogInformation("Vector store initialization completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Vector store initialization failed; readiness will report unhealthy until Qdrant is available");
        }
    }
}
