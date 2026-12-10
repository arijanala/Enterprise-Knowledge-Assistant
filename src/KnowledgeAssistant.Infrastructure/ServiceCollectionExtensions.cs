using KnowledgeAssistant.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddKnowledgeInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IngestionOptions>().Bind(configuration.GetSection(IngestionOptions.SectionName))
            .Validate(o => o.MaxFileBytes > 0 && o.ChunkSizeChars >= 200 && o.ChunkOverlapChars >= 0 && o.ChunkOverlapChars < o.ChunkSizeChars,
                "Ingestion chunk and file limits are invalid.")
            .ValidateOnStart();
        services.AddOptions<RetrievalOptions>().Bind(configuration.GetSection(RetrievalOptions.SectionName))
            .Validate(o => o.DefaultLimit > 0 && o.MaxLimit >= o.DefaultLimit &&
                           o.CandidateMultiplier is >= 1 and <= 10 && o.MaxCandidateChunks >= o.MaxLimit &&
                           o.MaxKeywordCandidates is >= 20 and <= 5000 && o.RrfRankConstant > 0 &&
                           o.RerankWeight is >= 0.1 and <= 5 &&
                           o.ConversationMaxTurns is >= 0 and <= 10 &&
                           o.ConversationMaxChars is >= 0 and <= 200_000 &&
                           RagPromptBuilder.KnownVersions.Contains(o.PromptVersion),
                "Retrieval limits, candidate pool, fusion settings or prompt version are invalid.")
            .ValidateOnStart();
        services.AddOptions<PdfOptions>().Bind(configuration.GetSection(PdfOptions.SectionName))
            .Validate(o => o.OcrMaxDimension is >= 600 and <= 5000 &&
                           o.OcrTimeoutSeconds is >= 1 and <= 600 &&
                           IsValidOcrLanguage(o.OcrLanguage) &&
                           !string.IsNullOrWhiteSpace(o.PdfToPpmPath) &&
                           !string.IsNullOrWhiteSpace(o.TesseractPath),
                "PDF OCR settings are invalid.")
            .ValidateOnStart();
        services.AddOptions<OpenCodeOptions>().Bind(configuration.GetSection(OpenCodeOptions.SectionName))
            .Validate(o => o.TimeoutSeconds is >= 5 and <= 600 && o.MaxConcurrency is >= 1 and <= 16 && o.MaxOutputChars > 0 && (o.Format.Equals("json", StringComparison.OrdinalIgnoreCase) || o.Format.Equals("text", StringComparison.OrdinalIgnoreCase)),
                "OpenCode timeout, concurrency, output limit or format is invalid.")
            .ValidateOnStart();
        services.AddOptions<StorageOptions>().Bind(configuration.GetSection(StorageOptions.SectionName));
        services.AddOptions<QdrantOptions>().Bind(configuration.GetSection(QdrantOptions.SectionName))
            .Validate(o => o.VectorSize > 0 && !string.IsNullOrWhiteSpace(o.CollectionName), "Qdrant configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<EmbeddingOptions>().Bind(configuration.GetSection(EmbeddingOptions.SectionName))
            .Validate(o => o.Dimensions > 0 && !string.IsNullOrWhiteSpace(o.ModelId), "Embedding configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));
        services.AddOptions<RetentionOptions>().Bind(configuration.GetSection(RetentionOptions.SectionName))
            .Validate(o => o.AuditDays is >= 0 and <= 3650 &&
                           o.ChatDays is >= 0 and <= 3650 &&
                           o.FeedbackDays is >= 0 and <= 3650 &&
                           o.PurgeIntervalMinutes is >= 5 and <= 1440,
                "Retention windows or purge interval are invalid.")
            .ValidateOnStart();

        var connection = configuration.GetConnectionString("Knowledge")
                         ?? "Host=localhost;Database=knowledge;Username=knowledge;Password=local-development-only";
        services.AddDbContext<KnowledgeDbContext>(o => o.UseNpgsql(connection));

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IDocumentRepository, PostgresDocumentRepository>();
        services.AddScoped<IOutboxStore, PostgresOutboxStore>();
        services.AddScoped<OutboxDispatcher>();
        services.AddScoped<IAuditLog, PostgresAuditLog>();
        services.AddScoped<IFeedbackStore, PostgresFeedbackStore>();
        services.AddScoped<IChatHistoryStore, PostgresChatHistoryStore>();

        services.AddSingleton<LocalFileDocumentStorage>();
        services.AddSingleton<IDocumentStorage>(sp => sp.GetRequiredService<LocalFileDocumentStorage>());
        services.AddSingleton<IDocumentTextExtractor, DocumentTextExtractor>();
        services.AddSingleton<ITextChunker, TextChunker>();
        services.AddSingleton<IChunkReranker, Bm25ChunkReranker>();
        services.AddHostedService<StorageInitializer>();

        services.AddHttpClient<IEmbeddingClient, BgeEmbeddingClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
        }).AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(250);
            options.Retry.UseJitter = true;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(45);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.MinimumThroughput = 5;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });

        services.AddHttpClient("qdrant", (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<QdrantOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            if (!string.IsNullOrWhiteSpace(options.ApiKey)) client.DefaultRequestHeaders.Add("api-key", options.ApiKey);
        }).AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(200);
            options.Retry.UseJitter = true;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.MinimumThroughput = 5;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<OpenCodeHealthCheckCache>();
        services.AddSingleton<QdrantCollectionState>();
        services.AddScoped(sp => new QdrantVectorStore(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("qdrant"),
            sp.GetRequiredService<IEmbeddingClient>(),
            sp.GetRequiredService<IOptions<QdrantOptions>>(),
            sp.GetRequiredService<IOptions<RetrievalOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<QdrantVectorStore>>(),
            sp.GetRequiredService<QdrantCollectionState>()));
        services.AddScoped<IVectorSearch>(sp => sp.GetRequiredService<QdrantVectorStore>());
        services.AddScoped<IVectorAclWriter>(sp => sp.GetRequiredService<QdrantVectorStore>());
        services.AddScoped<IVectorIndexWriter>(sp => sp.GetRequiredService<QdrantVectorStore>());

        services.AddSingleton<ILlmClient, OpenCodeCliClient>();
        services.AddHostedService<VectorStoreInitializer>();
        services.AddScoped<AskQuestionHandler>();
        services.AddScoped<DocumentUploadService>();
        services.AddScoped<DocumentIngestionHandler>();
        services.AddScoped<DocumentManagementService>();

        return services;
    }

    /// <summary>Tesseract language names are short tokens such as <c>eng</c> or <c>deu+eng</c>.</summary>
    private static bool IsValidOcrLanguage(string? value) =>
        value is { Length: > 0 and <= 32 } && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '+' or '-');
}
