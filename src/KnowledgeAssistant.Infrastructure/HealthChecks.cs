using System.Diagnostics;
using System.Text;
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
            // Probe with a real embedding so a wrong model or vector size fails readiness
            // instead of surfacing later as ingestion and query failures.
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

public sealed class OpenCodeHealthCheckCache
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public string? Key { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public HealthCheckResult? Result { get; set; }
}

public sealed class OpenCodeHealthCheck(
    IOptions<OpenCodeOptions> options,
    OpenCodeHealthCheckCache cache,
    TimeProvider clock) : IHealthCheck
{
    private static readonly TimeSpan HealthyCacheDuration = TimeSpan.FromSeconds(30);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var value = options.Value;
        if (string.IsNullOrWhiteSpace(value.Model))
            return HealthCheckResult.Unhealthy("OpenCode model is not configured.");

        var executable = OpenCodeCliClient.ResolveExecutable(value.Executable);
        var cacheKey = $"{executable}|{value.Model}";
        var now = clock.GetUtcNow();
        if (cache.Result is { } cached && cache.Key == cacheKey && now < cache.ExpiresAt)
            return cached;

        await cache.Gate.WaitAsync(cancellationToken);
        try
        {
            now = clock.GetUtcNow();
            if (cache.Result is { } latest && cache.Key == cacheKey && now < cache.ExpiresAt)
                return latest;

            var startInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("--version");

            using var process = Process.Start(startInfo);
            if (process is null)
                return HealthCheckResult.Unhealthy("OpenCode CLI did not start.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            // Drain both pipes while the process runs; reading only after exit can deadlock.
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                await ObserveAsync(stdout);
                await ObserveAsync(stderr);
                return HealthCheckResult.Unhealthy("OpenCode CLI --version timed out.");
            }

            var output = await stdout;
            var error = await stderr;
            var detail = (string.IsNullOrWhiteSpace(output) ? error : output)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            if (detail.Length > 200) detail = detail[..200];

            if (process.ExitCode == 0)
            {
                var healthy = HealthCheckResult.Healthy(string.IsNullOrWhiteSpace(detail)
                    ? "OpenCode CLI is reachable."
                    : $"OpenCode CLI is reachable ({detail}).");
                cache.Key = cacheKey;
                cache.Result = healthy;
                cache.ExpiresAt = clock.GetUtcNow() + HealthyCacheDuration;
                return healthy;
            }

            return HealthCheckResult.Unhealthy($"OpenCode CLI --version exited with code {process.ExitCode}.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("OpenCode CLI could not be started.", ex);
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private static async Task ObserveAsync(Task<string> task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }
}
