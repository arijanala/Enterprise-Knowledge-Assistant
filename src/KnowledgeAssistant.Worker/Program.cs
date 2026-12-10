using KnowledgeAssistant.Infrastructure;
using KnowledgeAssistant.Worker;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "KnowledgeAssistant.Worker")
    .WriteTo.Console(new CompactJsonFormatter()));

// The worker exposes only operational endpoints (health and Prometheus metrics), never documents.
builder.WebHost.UseUrls(builder.Configuration["Worker:MetricsUrl"] ?? "http://localhost:5225");

builder.Services.AddKnowledgeInfrastructure(builder.Configuration);
builder.Services.AddKnowledgeObservability(builder.Configuration, "KnowledgeAssistant.Worker");
// The worker never calls the LLM; only the API reports OpenCode in readiness.
builder.Services.AddKnowledgeHealthChecks(includeLlm: false);
builder.Services.AddHostedService<IngestionWorker>();
builder.Services.AddHostedService<OutboxWorker>();
builder.Services.AddHostedService<RetentionWorker>();

var app = builder.Build();

app.Logger.LogInformation("Aegis Knowledge Worker starting; content root {ContentRoot}", app.Environment.ContentRootPath);

if (app.Configuration.GetValue("Database:AutoMigrate", false))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<KnowledgeDbContext>();
    await database.Database.MigrateAsync();
    app.Logger.LogInformation("Database migrations applied");
}

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteHealthResponse
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponse
}).AllowAnonymous();
app.MapPrometheusScrapingEndpoint("/metrics").AllowAnonymous();

await app.RunAsync();

static Task WriteHealthResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    return context.Response.WriteAsJsonAsync(new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new { name = entry.Key, status = entry.Value.Status.ToString() })
    });
}
