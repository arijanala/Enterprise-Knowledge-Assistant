using Serilog.Context;

namespace KnowledgeAssistant.Api;

/// <summary>
/// Accepts a caller-supplied correlation id or falls back to the ASP.NET trace identifier.
/// The id is echoed in the response and added to structured log scope. Request bodies are
/// never logged.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-ID";

    public async Task InvokeAsync(HttpContext context)
    {
        var id = context.Request.Headers[HeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            id = context.TraceIdentifier;

        context.TraceIdentifier = id;
        context.Response.Headers[HeaderName] = id;
        using (LogContext.PushProperty("CorrelationId", id))
        {
            await next(context);
        }
    }
}
