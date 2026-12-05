using System.Text.Json;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;

namespace KnowledgeAssistant.Infrastructure;

/// <summary>
/// Applies transactional outbox messages to the vector store. Messages are retried with
/// exponential backoff; PostgreSQL remains authoritative while the update converges.
/// </summary>
public sealed class OutboxDispatcher(
    IVectorAclWriter aclWriter,
    IVectorIndexWriter indexWriter,
    ILogger<OutboxDispatcher> logger)
{
    public async Task DispatchAsync(OutboxMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case OutboxMessageType.DocumentAclUpdated:
            {
                var payload = JsonSerializer.Deserialize<DocumentAclPayload>(message.Payload, OutboxJson.Options)
                              ?? throw new InvalidOperationException("Outbox ACL payload is invalid.");
                await aclWriter.ReplaceDocumentAclAsync(payload.TenantId, payload.DocumentId, payload.Grants, ct);
                logger.LogInformation("Applied ACL outbox message for document {DocumentId}", payload.DocumentId);
                break;
            }
            case OutboxMessageType.DocumentDeleted:
            {
                var payload = JsonSerializer.Deserialize<DocumentDeletedPayload>(message.Payload, OutboxJson.Options)
                              ?? throw new InvalidOperationException("Outbox delete payload is invalid.");
                await indexWriter.DeleteDocumentAsync(payload.TenantId, payload.DocumentId, ct);
                logger.LogInformation("Applied delete outbox message for document {DocumentId}", payload.DocumentId);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown outbox message type '{message.Type}'.");
        }
    }
}
