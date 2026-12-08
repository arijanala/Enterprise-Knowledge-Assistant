namespace KnowledgeAssistant.Domain;

public enum PrincipalType { User, Group, Role }
public enum PermissionLevel { Read }
public enum DocumentState { Pending, Processing, Ready, Failed, Deleting }
public enum OutboxMessageType { DocumentAclUpdated, DocumentDeleted }

/// <summary>
/// A document is owned by exactly one tenant. State controls whether the document can be
/// retrieved and downloaded; ACLs are evaluated separately and never replace state checks.
/// </summary>
public sealed record DocumentRecord(
    Guid Id,
    string TenantId,
    string Name,
    string Department,
    string StorageKey,
    DocumentState State,
    DateTimeOffset CreatedAt,
    string? ContentType = null,
    long SizeBytes = 0,
    string? ContentHash = null,
    string? FailureReason = null,
    int Attempts = 0,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? ProcessingStartedAt = null)
{
    public bool IsRetrievable => State == DocumentState.Ready;
}

public sealed record DocumentGrant(Guid DocumentId, PrincipalType PrincipalType, string PrincipalId, PermissionLevel Permission);

public sealed record AccessScope(string TenantId, IReadOnlySet<string> UserIds, IReadOnlySet<string> Groups, IReadOnlySet<string> Roles, bool IsAdministrator)
{
    /// <summary>
    /// Pure ACL evaluation. Callers must also enforce tenant equality and document state.
    /// Administrator is tenant-wide but never cross-tenant.
    /// </summary>
    public bool CanRead(DocumentRecord doc, IEnumerable<DocumentGrant> grants) =>
        doc.TenantId == TenantId && (IsAdministrator || grants.Any(g => g.DocumentId == doc.Id && g.Permission == PermissionLevel.Read &&
            (g.PrincipalType == PrincipalType.User && UserIds.Contains(g.PrincipalId) ||
             g.PrincipalType == PrincipalType.Group && Groups.Contains(g.PrincipalId) ||
             g.PrincipalType == PrincipalType.Role && Roles.Contains(g.PrincipalId))));
}

public sealed record RetrievedChunk(Guid DocumentId, string DocumentName, string Text, double Score, int ChunkIndex = 0);

public sealed record DocumentChunk(int Index, string Text, float[] Vector);

public sealed record OutboxMessage(Guid Id, OutboxMessageType Type, string Payload, int Attempts, DateTimeOffset CreatedAt);
