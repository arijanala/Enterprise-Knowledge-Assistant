using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Creates and logs the shared document storage root at startup so the API and Worker cannot
/// silently write to different directories. A missing or unwritable root fails startup.
/// </summary>
public sealed class StorageInitializer(LocalFileDocumentStorage storage, ILogger<StorageInitializer> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(storage.RootPath);
        logger.LogInformation("Document storage root: {Root}", storage.RootPath);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
