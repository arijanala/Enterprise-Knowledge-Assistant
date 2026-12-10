using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using KnowledgeAssistant.Application;
using Microsoft.Extensions.Logging;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Local OCR fallback for scanned PDF pages: pdftoppm rasterizes the page and Tesseract reads it.
/// Both tools are optional at runtime; when they are missing the caller keeps the text PdfPig
/// extracted instead of failing the ingestion.
/// </summary>
internal static partial class PdfPageOcr
{
    // Rasterizing and OCR are CPU bound; one document at a time keeps the worker responsive.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<IReadOnlyDictionary<int, string>> RecognizeAsync(
        PdfOptions settings,
        ILogger? logger,
        byte[] pdfBytes,
        IReadOnlyList<int> pageNumbers,
        CancellationToken ct)
    {
        var recognized = new Dictionary<int, string>();
        if (pageNumbers.Count == 0) return recognized;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.OcrTimeoutSeconds, 1, 600)));

        try
        {
            await Gate.WaitAsync(budget.Token);
        }
        catch (OperationCanceledException)
        {
            logger?.LogWarning("OCR time budget expired while waiting for the OCR slot; keeping the text extracted directly from the PDF.");
            return recognized;
        }

        try
        {
            using var directory = new TemporaryDirectory();
            var pdfPath = Path.Combine(directory.Path, "source.pdf");
            await File.WriteAllBytesAsync(pdfPath, pdfBytes, budget.Token);

            foreach (var pageNumber in pageNumbers)
            {
                try
                {
                    var imagePrefix = Path.Combine(directory.Path, "page-" + pageNumber.ToString(CultureInfo.InvariantCulture));
                    await RunAsync(settings.PdfToPpmPath,
                        [
                            "-f", pageNumber.ToString(CultureInfo.InvariantCulture),
                            "-l", pageNumber.ToString(CultureInfo.InvariantCulture),
                            "-singlefile",
                            "-scale-to", settings.OcrMaxDimension.ToString(CultureInfo.InvariantCulture),
                            "-png", pdfPath, imagePrefix
                        ],
                        budget.Token);

                    var imagePath = imagePrefix + ".png";
                    if (!File.Exists(imagePath))
                    {
                        logger?.LogWarning("The PDF rasterizer produced no image for page {PageNumber}.", pageNumber);
                        continue;
                    }

                    var output = await RunAsync(settings.TesseractPath,
                        [imagePath, "stdout", "-l", settings.OcrLanguage, "--psm", "3"], budget.Token);
                    var text = Clean(output);
                    if (text.Length > 0) recognized[pageNumber] = text;
                }
                catch (Win32Exception ex)
                {
                    logger?.LogError(ex, "Local OCR tool is unavailable; keeping the text extracted directly from the PDF.");
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    logger?.LogWarning("OCR time budget of {TimeoutSeconds} seconds expired; keeping the text extracted so far.", settings.OcrTimeoutSeconds);
                    break;
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "OCR failed for PDF page {PageNumber}; keeping the text extracted directly from this page.", pageNumber);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger?.LogWarning("OCR time budget of {TimeoutSeconds} seconds expired; keeping the text extracted directly from the PDF.", settings.OcrTimeoutSeconds);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Local OCR could not run; keeping the text extracted directly from the PDF.");
        }
        finally
        {
            Gate.Release();
        }

        return recognized;
    }

    private static async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException($"Could not start OCR tool '{executable}'.");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(stdout, stderr);
            }
            catch { }
            throw;
        }

        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"OCR tool '{executable}' failed: {Trim(error)}");
        return output;
    }

    private static string Trim(string value) => value.Length <= 500 ? value : value[..500];

    /// <summary>Drops the standalone page-number lines OCR usually picks up from a footer.</summary>
    private static string Clean(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !PageNumberLine().IsMatch(line));
        return string.Join('\n', lines);
    }

    [GeneratedRegex(@"^[0-9]{1,4}$")]
    private static partial Regex PageNumberLine();

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("aegis-ocr-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
