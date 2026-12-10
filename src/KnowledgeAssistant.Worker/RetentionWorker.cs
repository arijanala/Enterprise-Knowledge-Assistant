using KnowledgeAssistant.Application;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Worker;

/// <summary>
/// Applies configured retention windows to operational records (audit, chat history, feedback).
/// Document storage is owned by the document lifecycle and is intentionally not touched here.
/// </summary>
public sealed class RetentionWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<RetentionOptions> options,
    TimeProvider clock,
    ILogger<RetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retention = options.Value;
        var interval = TimeSpan.FromMinutes(Math.Max(5, retention.PurgeIntervalMinutes));
        var firstRun = TimeSpan.FromMinutes(1);

        try { await Task.Delay(firstRun, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var now = clock.GetUtcNow();
                var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
                var chat = scope.ServiceProvider.GetRequiredService<IChatHistoryStore>();
                var feedback = scope.ServiceProvider.GetRequiredService<IFeedbackStore>();

                if (retention.AuditDays > 0)
                    await audit.PurgeAsync(now.AddDays(-retention.AuditDays), stoppingToken);
                if (retention.ChatDays > 0)
                    await chat.PurgeAsync(now.AddDays(-retention.ChatDays), stoppingToken);
                if (retention.FeedbackDays > 0)
                    await feedback.PurgeAsync(now.AddDays(-retention.FeedbackDays), stoppingToken);

                logger.LogInformation(
                    "Retention purge completed (audit {AuditDays}d, chat {ChatDays}d, feedback {FeedbackDays}d)",
                    retention.AuditDays, retention.ChatDays, retention.FeedbackDays);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Retention purge failed; retrying after {IntervalMinutes} minutes", interval.TotalMinutes);
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
