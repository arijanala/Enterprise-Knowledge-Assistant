using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using KnowledgeAssistant.Application;
using UglyToad.PdfPig;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>Dispatches to PdfPig, Open XML or plain-text extraction based on file extension.</summary>
public sealed partial class DocumentTextExtractor : IDocumentTextExtractor
{
    public const int MaxExtractedChars = 5_000_000;
    public const int MaxPdfPages = 2_000;
    public const long MaxDocxUncompressedBytes = 100 * 1024 * 1024;
    public const int MaxZipEntries = 10_000;

    public bool Supports(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".pdf" or ".docx" or ".txt" or ".md";

    public async Task<string> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (content.CanSeek) content.Position = 0;
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var text = extension switch
        {
            ".pdf" => ExtractPdf(content, ct),
            ".docx" => ExtractDocx(content, ct),
            ".txt" or ".md" => await ReadTextAsync(content, ct),
            _ => throw new DocumentValidationException($"Unsupported document type '{extension}'.")
        };
        return Normalize(text);
    }

    private static string ExtractPdf(Stream content, CancellationToken ct)
    {
        var sb = new StringBuilder();
        using var document = PdfDocument.Open(content);
        if (document.NumberOfPages > MaxPdfPages)
            throw new DocumentValidationException($"PDF exceeds the {MaxPdfPages} page limit.");

        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(page.Text)) continue;
            if (sb.Length + page.Text.Length > MaxExtractedChars)
                throw new DocumentValidationException($"Extracted text exceeds the {MaxExtractedChars} character limit.");
            sb.AppendLine(page.Text);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string ExtractDocx(Stream content, CancellationToken ct)
    {
        ValidateDocxArchiveBounds(content);

        using var document = WordprocessingDocument.Open(content, false);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null) return "";
        var sb = new StringBuilder();
        foreach (var paragraph in body.Descendants<Paragraph>())
        {
            ct.ThrowIfCancellationRequested();
            var lineBuilder = new StringBuilder();
            foreach (var element in paragraph.Descendants())
            {
                switch (element)
                {
                    case Text text:
                        lineBuilder.Append(text.Text);
                        break;
                    case TabChar:
                    case Break:
                        lineBuilder.Append(' ');
                        break;
                }
            }
            var line = lineBuilder.ToString();
            if (!string.IsNullOrWhiteSpace(line))
            {
                if (sb.Length + line.Length > MaxExtractedChars)
                    throw new DocumentValidationException($"Extracted text exceeds the {MaxExtractedChars} character limit.");
                sb.AppendLine(line);
            }
        }
        return sb.ToString();
    }

    private static void ValidateDocxArchiveBounds(Stream content)
    {
        if (!content.CanSeek) return;
        var startPosition = content.Position;
        try
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaxZipEntries)
                throw new DocumentValidationException($"DOCX archive exceeds the {MaxZipEntries} entry limit.");
            long totalUncompressed = 0;
            foreach (var entry in archive.Entries)
            {
                totalUncompressed += entry.Length;
                if (totalUncompressed > MaxDocxUncompressedBytes)
                    throw new DocumentValidationException($"DOCX uncompressed contents exceed the {MaxDocxUncompressedBytes} byte limit.");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentValidationException($"Invalid DOCX archive: {ex.Message}");
        }
        finally
        {
            content.Position = startPosition;
        }
    }

    private static async Task<string> ReadTextAsync(Stream content, CancellationToken ct)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var sb = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (sb.Length + read > MaxExtractedChars)
                throw new DocumentValidationException($"Extracted text exceeds the {MaxExtractedChars} character limit.");
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }

    private static string Normalize(string text)
    {
        var value = text.Replace("\r\n", "\n").Replace('\r', '\n');
        value = HorizontalWhitespace().Replace(value, " ");
        value = BlankLines().Replace(value, "\n\n");
        return value.Trim();
    }

    [GeneratedRegex("[ \\t]+")]
    private static partial Regex HorizontalWhitespace();

    [GeneratedRegex("\\n{3,}")]
    private static partial Regex BlankLines();
}

/// <summary>
/// Sentence-aware character chunker with overlap. It never emits a chunk larger than the
/// configured size and splits very long sentences at word boundaries.
/// </summary>
public sealed partial class TextChunker(Microsoft.Extensions.Options.IOptions<IngestionOptions> options) : ITextChunker
{
    public IReadOnlyList<string> Chunk(string text)
    {
        var max = Math.Clamp(options.Value.ChunkSizeChars, 200, 8000);
        var overlap = Math.Clamp(options.Value.ChunkOverlapChars, 0, max / 2);
        var normalized = text.Replace("\r\n", "\n").Trim();
        if (normalized.Length == 0) return [];
        if (normalized.Length <= max) return [normalized];

        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in SentenceBoundary().Split(normalized))
        {
            if (string.IsNullOrWhiteSpace(sentence)) continue;
            foreach (var piece in SplitLong(sentence.Trim(), max))
            {
                if (current.Length > 0 && current.Length + piece.Length + 1 > max)
                {
                    var completed = current.ToString().Trim();
                    if (completed.Length > 0) chunks.Add(completed);
                    current.Clear();
                    if (overlap > 0)
                    {
                        var tail = TailAtWordBoundary(completed, overlap);
                        if (tail.Length > 0) current.Append(tail).Append(' ');
                    }
                }
                // A long sentence piece can fill the window by itself; retain only the overlap
                // that still fits so the configured maximum is never exceeded.
                if (current.Length > 0 && current.Length + piece.Length + 1 > max)
                {
                    var allowed = Math.Max(0, max - piece.Length - 1);
                    var tail = allowed > 0 ? TailAtWordBoundary(current.ToString().Trim(), allowed) : "";
                    current.Clear();
                    if (tail.Length > 0) current.Append(tail).Append(' ');
                }
                current.Append(piece).Append(' ');
            }
        }

        var last = current.ToString().Trim();
        if (last.Length > 0) chunks.Add(last);
        return chunks;
    }

    private static IEnumerable<string> SplitLong(string sentence, int max)
    {
        if (sentence.Length <= max) { yield return sentence; yield break; }
        var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var word in words)
        {
            if (word.Length > max)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                for (var i = 0; i < word.Length; i += max)
                    yield return word.Substring(i, Math.Min(max, word.Length - i));
                continue;
            }
            if (sb.Length > 0 && sb.Length + word.Length + 1 > max)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(word);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private static string TailAtWordBoundary(string value, int overlap)
    {
        if (value.Length <= overlap) return value;
        var start = value.Length - overlap;
        var space = value.IndexOf(' ', start);
        if (space >= 0 && space < value.Length - 1) start = space + 1;
        else
        {
            var previous = value.LastIndexOf(' ', Math.Min(start, value.Length - 1));
            if (previous >= 0) start = previous + 1;
        }
        return value[start..].Trim();
    }

    [GeneratedRegex("(?<=[.!?])\\s+|\\n{2,}")]
    private static partial Regex SentenceBoundary();
}
