using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Logging;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Shared document authorization and lifecycle operations used by metadata, download,
/// delete, reindex and permission endpoints. Every path uses the same ACL evaluation.
/// </summary>
public sealed class DocumentManagementService(
    IDocumentRepository documents,
    IDocumentStorage storage,
    TimeProvider clock,
    ILogger<DocumentManagementService> logger)
{
    public async Task<DocumentRecord?> GetAuthorizedAsync(Guid id, AccessScope scope, CancellationToken ct)
    {
        var document = await documents.GetAsync(id, scope.TenantId, ct);
        if (document is null) return null;
        var grants = await documents.GetGrantsAsync([id], ct);
        return scope.CanRead(document, grants) ? document : null;
    }

    public async Task<(DocumentRecord Document, Stream Content)?> OpenAuthorizedAsync(Guid id, AccessScope scope, CancellationToken ct)
    {
        var document = await GetAuthorizedAsync(id, scope, ct);
        if (document is null) return null;
        if (!document.IsRetrievable && !scope.IsAdministrator) return null;
        var stream = await storage.OpenReadAsync(document.StorageKey, ct);
        return (document, stream);
    }

    public async Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(Guid id, string tenantId, CancellationToken ct)
    {
        if (await documents.GetAsync(id, tenantId, ct) is null) throw new ResourceNotFoundException("Document not found.");
        return await documents.GetGrantsAsync([id], ct);
    }

    public async Task SetPermissionsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        ValidateGrants(id, grants);
        await documents.ReplaceGrantsAsync(id, tenantId, grants, ct);
        logger.LogInformation("Document {DocumentId} ACL updated with {GrantCount} grants", id, grants.Count);
    }

    public async Task<bool> DeleteAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var document = await documents.GetAsync(id, tenantId, ct);
        if (document is null) return false;
        if (document.State is DocumentState.Processing or DocumentState.Deleting)
            throw new ConflictException("The document is already being processed or deleted. Retry when that operation completes.");

        // Mark the row first so the worker cannot claim it again, then remove the original file
        // and the authoritative row. The outbox message deletes vector points durably.
        if (!await documents.TryTransitionStateAsync(id, tenantId, document.State, document.Attempts, DocumentState.Deleting, null, ct))
            throw new ConflictException("The document changed while deletion was starting. Retry the operation.");
        try
        {
            await storage.DeleteAsync(document.StorageKey, ct);
        }
        catch (Exception ex)
        {
            // The row and outbox deletion still proceed; orphaned files are reported for cleanup.
            logger.LogWarning(ex, "Could not delete stored file for document {DocumentId}", id);
        }

        await documents.DeleteAsync(id, tenantId, ct);
        logger.LogInformation("Document {DocumentId} deleted", id);
        return true;
    }

    public async Task ReindexAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var document = await documents.GetAsync(id, tenantId, ct) ?? throw new ResourceNotFoundException("Document not found.");
        if (document.State is DocumentState.Processing or DocumentState.Deleting)
            throw new ConflictException("The document cannot be reindexed in its current state.");
        if (!await documents.TryTransitionStateAsync(id, tenantId, document.State, document.Attempts, DocumentState.Pending, null, ct))
            throw new ConflictException("The document changed while reindexing was starting. Retry the operation.");
        logger.LogInformation("Document {DocumentId} queued for reindex at {QueuedAt}", id, clock.GetUtcNow());
    }

    private static void ValidateGrants(Guid documentId, IReadOnlyList<DocumentGrant> grants)
    {
        if (grants.Count > 500) throw new DocumentValidationException("At most 500 grants are allowed per document.");
        var seen = new HashSet<(PrincipalType, string)>();
        foreach (var grant in grants)
        {
            if (grant.DocumentId != documentId) throw new DocumentValidationException("Grant document id does not match the route.");
            if (!Enum.IsDefined(grant.PrincipalType)) throw new DocumentValidationException("Unknown principal type.");
            if (grant.Permission != PermissionLevel.Read) throw new DocumentValidationException("Only read permission is supported.");
            if (string.IsNullOrWhiteSpace(grant.PrincipalId) || grant.PrincipalId.Length > 256)
                throw new DocumentValidationException("Principal id must be between 1 and 256 characters.");
            if (!seen.Add((grant.PrincipalType, grant.PrincipalId)))
                throw new DocumentValidationException("Duplicate grant principal.");
        }
    }
}
