using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.IntegrationTests;

public sealed class IngestionPipelineTests
{
    private static IngestionOptions IngestionOptions() => new()
    {
        ChunkSizeChars = 120,
        ChunkOverlapChars = 20,
        MaxChunksPerDocument = 100,
        EmbeddingConcurrency = 2,
        MaxAttempts = 5,
        RetryDelaySeconds = 30,
        AllowedExtensions = [".pdf", ".docx", ".txt", ".md"]
    };

    [Fact]
    public async Task UploadClaimIngestTransitionsToReady()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var embeddings = new FakeEmbeddingClient();
        var options = Options.Create(IngestionOptions());
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), embeddings, vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);

        var bytes = Encoding.UTF8.GetBytes("# Vacation policy\n\nEmployees receive 25 vacation days each year.");
        using var content = new MemoryStream(bytes);
        var uploaded = await uploader.UploadAsync("tenant-a", "vacation.md", "HR", "text/markdown", content, bytes.Length, default);

        Assert.True(uploaded.Created);
        Assert.Equal(DocumentState.Pending, uploaded.Document.State);

        var claimed = await repository.ClaimPendingAsync(10, default);
        Assert.Single(claimed);
        Assert.Equal(DocumentState.Processing, claimed[0].State);
        Assert.Equal(1, claimed[0].Attempts);

        await handler.IngestAsync(claimed[0], default);

        var stored = await repository.GetAsync(uploaded.Document.Id, "tenant-a", default);
        Assert.NotNull(stored);
        Assert.Equal(DocumentState.Ready, stored!.State);
        Assert.Null(stored.FailureReason);
        Assert.Single(vector.Upserts);
        var upsert = vector.Upserts[0];
        Assert.Equal(uploaded.Document.Id, upsert.Document.Id);
        Assert.NotEmpty(upsert.Chunks);
        Assert.Equal(upsert.Chunks.Count, embeddings.Calls);
    }

    [Fact]
    public async Task DuplicateUploadReturnsExistingDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var options = Options.Create(IngestionOptions());
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var bytes = Encoding.UTF8.GetBytes("duplicate content");

        using var first = new MemoryStream(bytes);
        var firstResult = await uploader.UploadAsync("tenant-a", "policy.md", "HR", "text/markdown", first, bytes.Length, default);
        using var second = new MemoryStream(bytes);
        var secondResult = await uploader.UploadAsync("tenant-a", "policy.md", "HR", "text/markdown", second, bytes.Length, default);

        Assert.True(firstResult.Created);
        Assert.False(secondResult.Created);
        Assert.Equal(firstResult.Document.Id, secondResult.Document.Id);
        Assert.Single(storage.Files);
    }

    [Fact]
    public async Task UnsupportedExtensionIsRejected()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var uploader = new DocumentUploadService(
            repository, new InMemoryStorage(), TimeProvider.System, Options.Create(IngestionOptions()),
            NullLogger<DocumentUploadService>.Instance);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("MZ"));

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            uploader.UploadAsync("tenant-a", "malware.exe", "General", null, content, 2, default));
    }

    [Fact]
    public async Task IngestionFailureMarksFailedAndRequeueRestoresPending()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var options = Options.Create(IngestionOptions());
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), new FakeEmbeddingClient(), vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);

        var document = new DocumentRecord(
            Guid.NewGuid(), "tenant-a", "policy.csv", "HR", "tenant-a/x/policy.csv", DocumentState.Processing,
            DateTimeOffset.UtcNow, "text/csv", 5, "hash");
        storage.Files[document.StorageKey] = Encoding.UTF8.GetBytes("a,b");
        await repository.SaveAsync(document, default);

        await Assert.ThrowsAsync<DocumentValidationException>(() => handler.IngestAsync(document, default));

        var failed = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Failed, failed!.State);
        Assert.Contains("DocumentValidationException", failed.FailureReason);
        Assert.Empty(vector.Upserts);

        await repository.RequeueFailedAsync(DateTimeOffset.UtcNow.AddMinutes(1), 5, default);

        var requeued = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Pending, requeued!.State);
        Assert.Null(requeued.FailureReason);
    }

    [Fact]
    public async Task DeleteRemovesStoredFileAndAuthoritativeRow()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var options = Options.Create(IngestionOptions());
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var management = new DocumentManagementService(repository, storage, TimeProvider.System, NullLogger<DocumentManagementService>.Instance);
        var bytes = Encoding.UTF8.GetBytes("delete me");
        using var content = new MemoryStream(bytes);
        var uploaded = await uploader.UploadAsync("tenant-a", "delete.md", "HR", "text/markdown", content, bytes.Length, default);

        var deleted = await management.DeleteAsync(uploaded.Document.Id, "tenant-a", default);

        Assert.True(deleted);
        Assert.Empty(storage.Files);
        Assert.Null(await repository.GetAsync(uploaded.Document.Id, "tenant-a", default));
    }

    [Fact]
    public async Task LocalStorageRoundTripsAndRejectsTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "aegis-storage-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalFileDocumentStorage(
                Options.Create(new StorageOptions { RootPath = root }),
                new FakeHostEnvironment(root),
                NullLogger<LocalFileDocumentStorage>.Instance);

            var bytes = Encoding.UTF8.GetBytes("stored content");
            using var content = new MemoryStream(bytes);
            var key = await storage.SaveAsync("tenant-a", Guid.NewGuid(), "policy.md", content, default);

            Assert.DoesNotContain("..", key);
            await using var read = await storage.OpenReadAsync(key, default);
            using var reader = new StreamReader(read);
            Assert.Equal("stored content", await reader.ReadToEndAsync());

            await Assert.ThrowsAsync<ResourceNotFoundException>(() => storage.OpenReadAsync("../outside.txt", default));
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => storage.OpenReadAsync(Path.Combine(root, "absolute.txt"), default));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TextExtractorReadsMarkdownTextAndDocx()
    {
        var extractor = new DocumentTextExtractor();

        await using (var markdown = new MemoryStream(Encoding.UTF8.GetBytes("# Heading\n\nMarkdown body.")))
        {
            var text = await extractor.ExtractAsync(markdown, "policy.md", default);
            Assert.Contains("Heading", text);
            Assert.Contains("Markdown body", text);
        }

        await using (var plain = new MemoryStream(Encoding.UTF8.GetBytes("Plain text body.")))
        {
            var text = await extractor.ExtractAsync(plain, "policy.txt", default);
            Assert.Contains("Plain text body", text);
        }

        using var docxStream = new MemoryStream();
        using (var docx = WordprocessingDocument.Create(docxStream, WordprocessingDocumentType.Document))
        {
            var main = docx.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("DOCX policy text.")))));
            main.Document.Save();
        }
        docxStream.Position = 0;

        var docxText = await extractor.ExtractAsync(docxStream, "policy.docx", default);
        Assert.Contains("DOCX policy text", docxText);

        Assert.True(extractor.Supports("policy.pdf"));
        Assert.False(extractor.Supports("policy.csv"));
    }
}
