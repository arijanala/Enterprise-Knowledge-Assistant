using KnowledgeAssistant.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Infrastructure;

public static class HealthCheckExtensions
{
    /// <param name="includeLlm">
    /// The worker never calls the LLM, so it excludes the OpenCode probe. The API includes it.
    /// </param>
    public static IServiceCollection AddKnowledgeHealthChecks(this IServiceCollection services, bool includeLlm = true)
    {
        var builder = services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"], timeout: TimeSpan.FromSeconds(5))
            .AddCheck<QdrantHealthCheck>("qdrant", tags: ["ready"], timeout: TimeSpan.FromSeconds(5))
            .AddCheck<EmbeddingHealthCheck>("embedding", tags: ["ready"], timeout: TimeSpan.FromSeconds(15));
        if (includeLlm)
            builder.AddCheck<OpenCodeHealthCheck>("opencode", tags: ["ready"], timeout: TimeSpan.FromSeconds(5));
        return services;
    }
}

public sealed class PostgresHealthCheck(KnowledgeDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            return await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy("PostgreSQL is reachable.")
                : HealthCheckResult.Unhealthy("PostgreSQL is not reachable.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL check failed.", ex);
        }
    }
}

public sealed class QdrantHealthCheck(IHttpClientFactory httpClientFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = httpClientFactory.CreateClient("qdrant");
            using var response = await client.GetAsync("readyz", cancellationToken);
            return response.IsSuccessStatusCode
                ? HealthCheckResult.Healthy("Qdrant is ready.")
                : HealthCheckResult.Unhealthy($"Qdrant returned {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Qdrant check failed.", ex);
        }
    }
}

public sealed class EmbeddingHealthCheck(IEmbeddingClient embeddings) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var vector = await embeddings.EmbedAsync("health", isQuery: false, cancellationToken);
            return vector.Length == embeddings.Dimensions
                ? HealthCheckResult.Healthy("Embedding service returned the expected vector size.")
                : HealthCheckResult.Unhealthy("Embedding service returned an unexpected vector size.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Embedding check failed.", ex);
        }
    }
}

public sealed class OpenCodeHealthCheck(IOptions<OpenCodeOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var value = options.Value;
        if (string.IsNullOrWhiteSpace(value.Model))
            return Task.FromResult(HealthCheckResult.Unhealthy("OpenCode model is not configured."));
        if (string.IsNullOrWhiteSpace(value.Executable))
            return Task.FromResult(HealthCheckResult.Unhealthy("OpenCode executable is not configured."));
        if (Path.IsPathRooted(value.Executable))
            return Task.FromResult(File.Exists(value.Executable)
                ? HealthCheckResult.Healthy("OpenCode executable is present.")
                : HealthCheckResult.Unhealthy("OpenCode executable was not found."));

        var found = FindOnPath(value.Executable);
        return Task.FromResult(found is not null
            ? HealthCheckResult.Healthy("OpenCode executable is on PATH.")
            : HealthCheckResult.Unhealthy("OpenCode executable was not found on PATH."));
    }

    private static string? FindOnPath(string executable)
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { executable, executable + ".exe", executable + ".cmd", executable + ".bat" }
            : new[] { executable };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in candidates)
            {
                var path = Path.Combine(directory, candidate);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }
}
