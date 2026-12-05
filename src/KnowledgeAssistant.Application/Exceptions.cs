namespace KnowledgeAssistant.Application;

/// <summary>Invalid or unsupported document supplied by a client. Maps to HTTP 400.</summary>
public sealed class DocumentValidationException(string message) : Exception(message);

/// <summary>A resource was not found or the caller is not allowed to know it exists. Maps to HTTP 404.</summary>
public sealed class ResourceNotFoundException(string message) : Exception(message);

/// <summary>A conflicting operation such as reindexing a document while it is being ingested.</summary>
public sealed class ConflictException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The configured LLM process/provider failed or is unavailable. Defaults to HTTP 503.</summary>
public sealed class LlmUnavailableException(string message, Exception? inner = null, int statusCode = 503) : Exception(message, inner)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>The embedding component is unavailable or returned an invalid vector. Maps to HTTP 503.</summary>
public sealed class EmbeddingUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
