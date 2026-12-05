using KnowledgeAssistant.Application;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

public sealed class SafeExceptionHandler(ILogger<SafeExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        // The client disconnected; there is no response to write.
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
            return true;

        var (status, title, detail) = exception switch
        {
            UnauthorizedAccessException => (StatusCodes.Status401Unauthorized, "Unauthorized", (string?)null),
            DocumentValidationException validation => (StatusCodes.Status400BadRequest, "Invalid document", validation.Message),
            ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request", (string?)null),
            ResourceNotFoundException => (StatusCodes.Status404NotFound, "Not found", (string?)null),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "Not found", (string?)null),
            ConflictException conflict => (StatusCodes.Status409Conflict, "Conflict", conflict.Message),
            LlmUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Language model unavailable", "The language model provider is unavailable. Try again later."),
            EmbeddingUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Embedding service unavailable", "The embedding service is unavailable. Try again later."),
            TimeoutException => (StatusCodes.Status504GatewayTimeout, "Generation timed out", "The language model request timed out."),
            HttpRequestException => (StatusCodes.Status503ServiceUnavailable, "Dependency unavailable", "A required service is unavailable. Try again later."),
            DbUpdateException => (StatusCodes.Status503ServiceUnavailable, "Database unavailable", "The database is unavailable. Try again later."),
            NpgsqlException => (StatusCodes.Status503ServiceUnavailable, "Database unavailable", "The database is unavailable. Try again later."),
            _ => (StatusCodes.Status500InternalServerError, "Request failed", (string?)null)
        };

        if (status >= 500)
            logger.LogError(exception, "Request failed with status {Status}; trace {TraceId}", status, context.TraceIdentifier);
        else
            logger.LogWarning("Request rejected with status {Status}; trace {TraceId}; reason {Reason}", status, context.TraceIdentifier, exception.GetType().Name);

        if (context.Response.HasStarted) return true;

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Extensions = { ["traceId"] = context.TraceIdentifier }
        }, cancellationToken);
        return true;
    }
}
