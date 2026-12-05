using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using KnowledgeAssistant.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Infrastructure;

public sealed class BgeEmbeddingClient(
    HttpClient http,
    IOptions<EmbeddingOptions> options,
    ILogger<BgeEmbeddingClient> logger) : IEmbeddingClient
{
    public string ModelId => options.Value.ModelId;
    public int Dimensions => options.Value.Dimensions;

    public async Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var input = isQuery ? options.Value.QueryInstruction + text : text;
            using var response = await http.PostAsJsonAsync("embed", new { inputs = input }, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Embedding service returned status {StatusCode}", (int)response.StatusCode);
                throw new EmbeddingUnavailableException("Embedding service is unavailable.");
            }
            var vectors = await response.Content.ReadFromJsonAsync<float[][]>(cancellationToken: ct)
                          ?? throw new EmbeddingUnavailableException("Embedding service returned no vector.");
            if (vectors.Length != 1 || vectors[0].Length != Dimensions)
                throw new EmbeddingUnavailableException($"Expected one {Dimensions}-dimensional embedding vector.");
            return vectors[0];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (EmbeddingUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new EmbeddingUnavailableException("Embedding service is unavailable.", ex);
        }
        finally
        {
            RagTelemetry.EmbeddingDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }
}

/// <summary>
/// Bounded OpenCode CLI adapter. Process invocation, timeouts, output limits, cancellation and
/// error mapping stay in this infrastructure type; application handlers only see ILlmClient.
/// The prompt is passed as a single argument, so it never appears in a shell command line.
/// </summary>
public sealed class OpenCodeCliClient(
    IOptions<OpenCodeOptions> options,
    ILogger<OpenCodeCliClient> logger) : ILlmClient
{
    private readonly SemaphoreSlim _slots = new(Math.Clamp(options.Value.MaxConcurrency, 1, 16));

    public async Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
    {
        var model = options.Value.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw new LlmUnavailableException("OpenCode model is not configured.");

        await _slots.WaitAsync(ct);
        try
        {
            var executable = string.IsNullOrWhiteSpace(options.Value.Executable) ? "opencode" : options.Value.Executable;
            var prompt = request.BuildPrompt();
            using var process = new Process { StartInfo = BuildStartInfo(executable, model, prompt) };
            try
            {
                if (!process.Start()) throw new LlmUnavailableException("LLM provider process did not start.");
            }
            catch (Exception ex) when (ex is not LlmUnavailableException)
            {
                throw new LlmUnavailableException("LLM provider process could not be started.", ex);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 5, 600)));
            var stdoutTask = ReadBoundedAsync(process.StandardOutput, options.Value.MaxOutputChars, timeout.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, 4096, timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException("OpenCode generation timed out.");
            }

            var (output, outputTruncated) = await AwaitOutputAsync(stdoutTask);
            var (error, _) = await AwaitOutputAsync(stderrTask);

            if (outputTruncated)
                throw new LlmUnavailableException("LLM provider output exceeded the configured limit.");
            if (process.ExitCode != 0)
            {
                logger.LogWarning("OpenCode exited with code {ExitCode}; stderr length {StderrLength}", process.ExitCode, error.Length);
                throw new LlmUnavailableException("LLM provider is unavailable.");
            }
            if (string.IsNullOrWhiteSpace(output))
                throw new LlmUnavailableException("LLM provider returned an empty answer.");

            return new LlmResponse(output.Trim(), model);
        }
        finally
        {
            _slots.Release();
        }
    }

    private static ProcessStartInfo BuildStartInfo(string executable, string model, string prompt)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(model);
        startInfo.ArgumentList.Add(prompt);
        return startInfo;
    }

    private static async Task<(string Value, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        long total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (sb.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - sb.Length);
                sb.Append(buffer, 0, take);
            }
        }
        return (sb.ToString(), total > maxChars);
    }

    private static async Task<(string Value, bool Truncated)> AwaitOutputAsync(Task<(string Value, bool Truncated)> task)
    {
        try { return await task; }
        catch (OperationCanceledException) { return ("", false); }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { /* best effort; the process may have exited between the check and kill */ }
    }
}
