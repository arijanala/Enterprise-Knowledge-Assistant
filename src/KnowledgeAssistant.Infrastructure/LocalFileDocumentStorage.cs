using System.Text.RegularExpressions;
using KnowledgeAssistant.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Local filesystem document storage. Storage keys are tenant-scoped relative paths and are
/// resolved under the configured root; path traversal is rejected before any file access.
/// </summary>
public sealed partial class LocalFileDocumentStorage : IDocumentStorage
{
    private readonly string _root;
    private readonly ILogger<LocalFileDocumentStorage> _logger;

    public string RootPath => _root;

    public LocalFileDocumentStorage(IOptions<StorageOptions> options, IHostEnvironment environment, ILogger<LocalFileDocumentStorage> logger)
    {
        _root = Path.GetFullPath(Path.IsPathRooted(options.Value.RootPath)
            ? options.Value.RootPath
            : Path.Combine(environment.ContentRootPath, options.Value.RootPath));
        _logger = logger;
    }

    public async Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct)
    {
        var directory = Path.Combine(_root, SafeSegment(tenantId), documentId.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, SafeFileName(fileName));
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(file, ct);
        return Path.GetRelativePath(_root, path).Replace('\\', '/');
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct)
    {
        var path = Resolve(storageKey);
        if (!File.Exists(path)) throw new ResourceNotFoundException("Document content is not available.");
        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task DeleteAsync(string storageKey, CancellationToken ct)
    {
        var path = Resolve(storageKey);
        if (File.Exists(path)) File.Delete(path);
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            try { Directory.Delete(directory); }
            catch (IOException ex) { _logger.LogDebug(ex, "Storage directory cleanup skipped"); }
        }
        return Task.CompletedTask;
    }

    private string Resolve(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || Path.IsPathRooted(storageKey))
            throw new ResourceNotFoundException("Document content is not available.");
        var path = Path.GetFullPath(Path.Combine(_root, storageKey));
        var rootWithSeparator = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) && !string.Equals(path, _root, StringComparison.OrdinalIgnoreCase))
            throw new ResourceNotFoundException("Document content is not available.");
        return path;
    }

    private static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new DocumentValidationException("Invalid file name.");
        return name;
    }

    private static string SafeSegment(string value)
    {
        var segment = SegmentPattern().Replace(value, "_");
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..") return "_";
        return segment.Length > 128 ? segment[..128] : segment;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex SegmentPattern();
}
