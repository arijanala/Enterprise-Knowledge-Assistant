using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        var vectors = await EmbedBatchAsync([text], isQuery, ct);
        return vectors[0];
    }

    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, bool isQuery, CancellationToken ct)
    {
        if (texts.Count == 0) return [];

        var started = Stopwatch.GetTimestamp();
        try
        {
            var inputs = isQuery
                ? texts.Select(t => options.Value.QueryInstruction + t).ToArray()
                : texts as string[] ?? texts.ToArray();
            using var response = await http.PostAsJsonAsync("embed", new { inputs }, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Embedding service returned status {StatusCode}", (int)response.StatusCode);
                throw new EmbeddingUnavailableException("Embedding service is unavailable.");
            }
            var vectors = await response.Content.ReadFromJsonAsync<float[][]>(cancellationToken: ct)
                          ?? throw new EmbeddingUnavailableException("Embedding service returned no vector.");
            if (vectors.Length != texts.Count || vectors.Any(v => v.Length != Dimensions))
                throw new EmbeddingUnavailableException($"Expected {texts.Count} {Dimensions}-dimensional embedding vector(s).");
            return vectors;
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
/// Bounded OpenCode CLI adapter. Prompts go over stdin, output is parsed from JSONL, and all
/// process lifecycle/error handling stays in infrastructure.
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
            var executable = ResolveExecutable(options.Value.Executable);
            var prompt = request.BuildPrompt();
            var configuredDirectory = options.Value.WorkingDirectory;
            var baseDirectory = string.IsNullOrWhiteSpace(configuredDirectory)
                ? Path.GetTempPath()
                : Path.GetFullPath(configuredDirectory);
            var workingDirectory = Path.Combine(baseDirectory, "aegis-opencode-" + Guid.NewGuid().ToString("N"));
            var agentName = "rag-answer-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(workingDirectory);
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "opencode.json"), CreateToolRestrictedConfig(agentName), ct);
            var process = new Process { StartInfo = BuildStartInfo(executable, model, workingDirectory, agentName) };
            Task<(string Value, bool Truncated)>? stdoutTask = null;
            Task<(string Value, bool Truncated)>? stderrTask = null;
            try
            {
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
                stdoutTask = ReadBoundedAsync(process.StandardOutput, options.Value.MaxOutputChars, timeout.Token, () => Kill(process));
                stderrTask = ReadBoundedAsync(process.StandardError, 4096, timeout.Token);

                try
                {
                    await process.StandardInput.WriteAsync(prompt.AsMemory(), timeout.Token);
                }
                catch (IOException)
                {
                    // The process may exit before it consumes the complete prompt. Its exit
                    // code and captured output below provide the useful failure classification.
                }
                finally
                {
                    try { process.StandardInput.Close(); } catch { }
                }

                await process.WaitForExitAsync(timeout.Token);
                var (output, outputTruncated) = await stdoutTask;
                var (error, _) = await stderrTask;

                var detected = process.ExitCode != 0
                    ? DetectProviderFailure(error) ?? DetectOutputFailure(output)
                    : null;
                if (detected is not null)
                    throw new LlmUnavailableException(detected.Value.Message, statusCode: detected.Value.StatusCode);
                if (outputTruncated)
                    throw new LlmUnavailableException("LLM provider output exceeded the configured limit.", statusCode: (int)HttpStatusCode.BadGateway);
                if (process.ExitCode != 0)
                {
                    logger.LogWarning(
                        "OpenCode exited with code {ExitCode}; stderr length {StderrLength}; provider error {ProviderError}",
                        process.ExitCode, error.Length, DescribeOutputFailure(output));
                    throw new LlmUnavailableException("LLM provider is unavailable.");
                }

                var answer = string.Equals(options.Value.Format, "json", StringComparison.OrdinalIgnoreCase)
                    ? ParseOpenCodeJsonOutput(output)
                    : output.Trim();
                if (string.IsNullOrWhiteSpace(answer))
                    throw new LlmUnavailableException("LLM provider returned no usable text.", statusCode: (int)HttpStatusCode.BadGateway);

                logger.LogInformation("OpenCode generation completed using model {Model}", model);
                return new LlmResponse(answer, model);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                    await WaitForExitBestEffortAsync(process);
                    await ObserveOutputAsync(stdoutTask);
                    await ObserveOutputAsync(stderrTask);
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException("OpenCode generation timed out.");
            }
            finally
            {
                process.Dispose();
                try { Directory.Delete(workingDirectory, recursive: true); }
                catch (IOException ex) { logger.LogDebug(ex, "OpenCode temporary directory cleanup skipped"); }
                catch (UnauthorizedAccessException ex) { logger.LogDebug(ex, "OpenCode temporary directory cleanup skipped"); }
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    internal static string CreateToolRestrictedConfig(string agentName) => JsonSerializer.Serialize(new
    {
        @agents = new Dictionary<string, object>
        {
            [agentName] = new
            {
                description = "Generates grounded RAG answers with no useful tools available.",
                mode = "primary",
                // Rules are evaluated in order and the last match wins; agent rules are
                // appended after the base policy.
                permissions = new object[]
                {
                    new { action = "*", resource = "*", effect = "deny" },
                    // OpenCode's free provider rejects an agent whose tool list is empty
                    // with a synthetic rate-limit error (HTTP 429), so one rule must stay
                    // enabled. Reads are limited to the throwaway working directory's own
                    // config file; every other path and tool remains denied.
                    new { action = "read", resource = "opencode.json", effect = "allow" }
                }
            }
        }
    });

    private ProcessStartInfo BuildStartInfo(string executable, string model, string workingDirectory, string agentName)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--agent");
        startInfo.ArgumentList.Add(agentName);
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(model);
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add(options.Value.Format.ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(options.Value.LogLevel))
        {
            startInfo.ArgumentList.Add("--log-level");
            startInfo.ArgumentList.Add(options.Value.LogLevel.ToLowerInvariant());
        }
        if (options.Value.NoColor)
        {
            startInfo.Environment["NO_COLOR"] = "1";
            startInfo.Environment["CLICOLOR"] = "0";
        }
        return startInfo;
    }

    private static async Task<(string Value, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct, Action? onLimitReached = null)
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
            if (total > maxChars && total - read <= maxChars) onLimitReached?.Invoke();
        }
        return (sb.ToString(), total > maxChars);
    }

    internal static string ParseOpenCodeJsonOutput(string stdout)
    {
        var text = new StringBuilder();
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.GetString() != "text" ||
                    !root.TryGetProperty("part", out var part) || part.ValueKind != JsonValueKind.Object ||
                    !part.TryGetProperty("type", out var partType) || partType.GetString() != "text" ||
                    !part.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
                    continue;
                if (text.Length > 0) text.Append('\n');
                text.Append(value.GetString());
            }
            catch (JsonException)
            {
                // Ignore non-JSON CLI diagnostics; provider errors are classified separately.
            }
        }
        return text.ToString().Trim();
    }

    internal static (int StatusCode, string Message)? DetectProviderFailure(string stderr)
    {
        if (Regex.IsMatch(stderr, "free usage limit reached|rate.?limit|usage limit|\\b429\\b", RegexOptions.IgnoreCase))
            return (429, "OpenCode provider rate limit reached. Try again later.");
        if (Regex.IsMatch(stderr, "AI_APIAuthError|Unauthorized|\\b401\\b", RegexOptions.IgnoreCase))
            return (503, "OpenCode provider authentication failed.");
        if (Regex.IsMatch(stderr, "AI_APICallError|provider.*unavailable|\\b502\\b", RegexOptions.IgnoreCase))
            return (502, "OpenCode provider could not complete the request.");
        return null;
    }

    /// <summary>
    /// With <c>--format json</c> the CLI writes provider failures to standard output as
    /// <c>{"type":"error","error":{...}}</c> events, so stderr is often empty. Classify those
    /// events as well, otherwise a rate limit is reported as a generic 503.
    /// </summary>
    internal static (int StatusCode, string Message)? DetectOutputFailure(string stdout)
    {
        var failure = FindOutputFailure(stdout);
        if (failure is null) return null;

        var (type, status, _) = failure.Value;
        if (status == 429 || type.Contains("free-limit", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("rate", StringComparison.OrdinalIgnoreCase))
            return (429, "OpenCode provider rate limit reached. Try again later.");
        if (status == 401 || type.Contains("auth", StringComparison.OrdinalIgnoreCase))
            return (503, "OpenCode provider authentication failed.");
        if (status >= 500 || type.StartsWith("provider.", StringComparison.OrdinalIgnoreCase))
            return (502, "OpenCode provider could not complete the request.");
        return null;
    }

    internal static string DescribeOutputFailure(string stdout)
    {
        var failure = FindOutputFailure(stdout);
        return failure is null ? "none" : $"{failure.Value.Type} ({failure.Value.Status})";
    }

    private static (string Type, int Status, string Message)? FindOutputFailure(string stdout)
    {
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.GetString() != "error" ||
                    !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                    continue;
                var errorType = error.TryGetProperty("type", out var typeValue) ? typeValue.GetString() ?? "" : "";
                var status = error.TryGetProperty("status", out var statusValue) && statusValue.TryGetInt32(out var parsed) ? parsed : 0;
                var message = error.TryGetProperty("message", out var messageValue) ? messageValue.GetString() ?? "" : "";
                return (errorType, status, message);
            }
            catch (JsonException)
            {
                // Ignore non-JSON diagnostics.
            }
        }
        return null;
    }

    internal static string ResolveExecutable(string configured)
    {
        var environmentPath = Environment.GetEnvironmentVariable("OPENCODE_CLI_PATH");
        var isDefaultName = string.IsNullOrWhiteSpace(configured) || configured.Equals("opencode", StringComparison.OrdinalIgnoreCase) || configured.Equals("opencode.exe", StringComparison.OrdinalIgnoreCase);
        if (!isDefaultName) return configured;
        if (!string.IsNullOrWhiteSpace(environmentPath)) return environmentPath;

        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPDATA")))
        {
            var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules");
            foreach (var candidate in new[]
                     {
                         Path.Combine(npm, "@opencode", "cli", "bin", "opencode.exe"),
                         Path.Combine(npm, "opencode-ai", "bin", "opencode.exe"),
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "opencode.exe")
                     })
                if (File.Exists(candidate)) return candidate;
        }
        return OperatingSystem.IsWindows() ? "opencode.exe" : "opencode";
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { /* best effort; the process may have exited between the check and kill */ }
    }

    private static async Task WaitForExitBestEffortAsync(Process process)
    {
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(grace.Token); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }

    private static async Task ObserveOutputAsync(Task<(string Value, bool Truncated)>? output)
    {
        if (output is null) return;
        try { await output; }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }
}
