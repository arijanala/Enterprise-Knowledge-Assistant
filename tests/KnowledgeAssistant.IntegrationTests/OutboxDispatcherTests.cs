using System.Text.Json;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace KnowledgeAssistant.IntegrationTests;

public sealed class OutboxDispatcherTests
{
    private static OutboxMessage Message(OutboxMessageType type, object payload) =>
        new(Guid.NewGuid(), type, JsonSerializer.Serialize(payload, OutboxJson.Options), 0, DateTimeOffset.UtcNow);

    [Fact]
    public async Task AclMessageUpdatesVectorStore()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, NullLogger<OutboxDispatcher>.Instance);
        var documentId = Guid.NewGuid();
        var grants = new[] { new DocumentGrant(documentId, PrincipalType.Group, "engineering", PermissionLevel.Read) };

        await dispatcher.DispatchAsync(
            Message(OutboxMessageType.DocumentAclUpdated, new DocumentAclPayload("tenant-a", documentId, grants)), default);

        var update = Assert.Single(vector.AclUpdates);
        Assert.Equal("tenant-a", update.TenantId);
        Assert.Equal(documentId, update.DocumentId);
        Assert.Contains(update.Grants, g => g.PrincipalId == "engineering");
        Assert.Empty(vector.Deletes);
    }

    [Fact]
    public async Task DeleteMessageRemovesVectorPoints()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, NullLogger<OutboxDispatcher>.Instance);
        var documentId = Guid.NewGuid();

        await dispatcher.DispatchAsync(
            Message(OutboxMessageType.DocumentDeleted, new DocumentDeletedPayload("tenant-a", documentId)), default);

        var deleted = Assert.Single(vector.Deletes);
        Assert.Equal(("tenant-a", documentId), deleted);
        Assert.Empty(vector.AclUpdates);
    }

    [Fact]
    public async Task MalformedPayloadFailsWithoutCallingTheVectorStore()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, NullLogger<OutboxDispatcher>.Instance);
        var malformed = new OutboxMessage(Guid.NewGuid(), OutboxMessageType.DocumentAclUpdated, "not-json", 0, DateTimeOffset.UtcNow);

        await Assert.ThrowsAnyAsync<JsonException>(() => dispatcher.DispatchAsync(malformed, default));
        Assert.Empty(vector.AclUpdates);
    }

    [Fact]
    public async Task UnknownMessageTypeFailsClosed()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, NullLogger<OutboxDispatcher>.Instance);
        var unknown = new OutboxMessage(Guid.NewGuid(), (OutboxMessageType)999, "{}", 0, DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync(unknown, default));
        Assert.Empty(vector.AclUpdates);
        Assert.Empty(vector.Deletes);
    }
}
