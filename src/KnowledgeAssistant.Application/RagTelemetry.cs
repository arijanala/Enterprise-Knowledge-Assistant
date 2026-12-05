using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Shared OpenTelemetry instrumentation names. Infrastructure and application code record
/// durations and outcomes here; exporters are configured by the host.
/// </summary>
public static class RagTelemetry
{
    public const string ServiceName = "Aegis.Knowledge";
    public static readonly ActivitySource ActivitySource = new("Aegis.Knowledge.Rag", "1.0.0");
    public static readonly Meter Meter = new("Aegis.Knowledge.Rag", "1.0.0");

    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("rag.requests", description: "RAG requests by outcome");
    public static readonly Counter<long> SecurityRejections = Meter.CreateCounter<long>("rag.security_rejections", description: "Chunks rejected by the authoritative ACL recheck");
    public static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>("rag.request.duration", "s", "End-to-end RAG request duration");
    public static readonly Histogram<double> EmbeddingDuration = Meter.CreateHistogram<double>("rag.embedding.duration", "s", "Embedding call duration");
    public static readonly Histogram<double> RetrievalDuration = Meter.CreateHistogram<double>("rag.retrieval.duration", "s", "Vector search duration");
    public static readonly Histogram<double> GenerationDuration = Meter.CreateHistogram<double>("rag.generation.duration", "s", "LLM generation duration");
    public static readonly Histogram<int> RetrievedChunks = Meter.CreateHistogram<int>("rag.retrieved_chunks", description: "Number of chunks returned to the model");
    public static readonly Counter<long> IngestionDocuments = Meter.CreateCounter<long>("ingestion.documents", description: "Ingestion attempts by outcome");
    public static readonly Counter<long> OutboxMessages = Meter.CreateCounter<long>("outbox.messages", description: "Outbox dispatch attempts by outcome");
    public static readonly Histogram<int> IngestedChunks = Meter.CreateHistogram<int>("ingestion.chunks", description: "Chunks indexed per document");
}
