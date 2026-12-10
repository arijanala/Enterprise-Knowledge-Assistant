namespace KnowledgeAssistant.Application;

public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";
    public long MaxFileBytes { get; set; } = 25 * 1024 * 1024;
    public int ChunkSizeChars { get; set; } = 1200;
    public int ChunkOverlapChars { get; set; } = 200;
    public int MaxChunksPerDocument { get; set; } = 2000;
    public int EmbeddingConcurrency { get; set; } = 2;
    public int EmbeddingBatchSize { get; set; } = 16;
    public int MaxAttempts { get; set; } = 5;
    public int RetryDelaySeconds { get; set; } = 30;
    public int ProcessingLeaseSeconds { get; set; } = 900;
    public string[] AllowedExtensions { get; set; } = [".pdf", ".docx", ".txt", ".md"];
}

/// <summary>
/// PDF extraction settings. OCR is only used for pages that carry no text layer, so text PDFs
/// keep the fast PdfPig path.
/// </summary>
public sealed class PdfOptions
{
    public const string SectionName = "Pdf";
    /// <summary>Rasterize and OCR pages PdfPig returns no text for.</summary>
    public bool OcrFallback { get; set; } = true;
    /// <summary>Longest edge, in pixels, that the page is rasterized to before OCR.</summary>
    public int OcrMaxDimension { get; set; } = 2400;
    /// <summary>Total OCR budget per document, including time waiting for the OCR slot.</summary>
    public int OcrTimeoutSeconds { get; set; } = 180;
    public string OcrLanguage { get; set; } = "eng";
    public string PdfToPpmPath { get; set; } = "pdftoppm";
    public string TesseractPath { get; set; } = "tesseract";
}

public sealed class RetrievalOptions
{
    public const string SectionName = "Retrieval";
    public int DefaultLimit { get; set; } = 5;
    public int MaxLimit { get; set; } = 10;
    /// <summary>Combine dense vector and indexed full-text candidate rankings with RRF.</summary>
    public bool Hybrid { get; set; } = true;
    /// <summary>Apply a local BM25 rerank after the authoritative ACL recheck.</summary>
    public bool Rerank { get; set; } = true;
    public int CandidateMultiplier { get; set; } = 4;
    public int MaxCandidateChunks { get; set; } = 50;
    public int MaxKeywordCandidates { get; set; } = 150;
    public int RrfRankConstant { get; set; } = 60;
    public double RerankWeight { get; set; } = 1.5;
    /// <summary>Prior turns a client may send for follow-up questions. 0 disables conversation memory.</summary>
    public int ConversationMaxTurns { get; set; } = 3;
    /// <summary>Combined character budget for the accepted prior turns.</summary>
    public int ConversationMaxChars { get; set; } = 6000;
    public string PromptVersion { get; set; } = RagPromptBuilder.CurrentVersion;
}

public sealed class OpenCodeOptions
{
    public const string SectionName = "OpenCode";
    /// <summary>Optional executable override. Empty auto-resolves PATH, OPENCODE_CLI_PATH, or the npm install.</summary>
    public string Executable { get; set; } = "";
    public string? Model { get; set; }
    public string Format { get; set; } = "json";
    public string LogLevel { get; set; } = "ERROR";
    public bool NoColor { get; set; } = true;
    /// <summary>Empty creates and cleans a per-request temporary working directory.</summary>
    public string WorkingDirectory { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 90;
    public int MaxConcurrency { get; set; } = 2;
    public int MaxOutputChars { get; set; } = 64 * 1024;
    public string PromptVersion { get; set; } = RagPromptBuilder.CurrentVersion;
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";
    public string RootPath { get; set; } = "data/documents";
}

public sealed class QdrantOptions
{
    public const string SectionName = "Qdrant";
    public string BaseUrl { get; set; } = "http://localhost:6333/";
    public string CollectionName { get; set; } = "knowledge-chunks";
    public int VectorSize { get; set; } = 384;
    public string? ApiKey { get; set; }
}

public sealed class EmbeddingOptions
{
    public const string SectionName = "Embedding";
    public string BaseUrl { get; set; } = "http://localhost:7997/";
    public string ModelId { get; set; } = "BAAI/bge-small-en-v1.5";
    public int Dimensions { get; set; } = 384;
    public string QueryInstruction { get; set; } = "Represent this sentence for searching relevant passages: ";
}

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";
    public int PollIntervalSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 2;
    public int OutboxBatchSize { get; set; } = 20;
    public int OutboxMaxAttempts { get; set; } = 10;
    public string MetricsUrl { get; set; } = "http://localhost:5225";
}

/// <summary>
/// Data-retention windows for operational records. 0 disables purging for that record type;
/// document storage is owned by the document lifecycle and is never removed by this worker.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";
    public int AuditDays { get; set; } = 365;
    public int ChatDays { get; set; } = 30;
    public int FeedbackDays { get; set; } = 365;
    public int PurgeIntervalMinutes { get; set; } = 60;
}
