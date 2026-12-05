using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.UnitTests;

public sealed class AccessScopeTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static DocumentRecord Document(string tenant = "tenant-a") =>
        new(DocumentId, tenant, "policy.pdf", "HR", "key", DocumentState.Ready, Now);

    private static AccessScope Scope(string tenant = "tenant-a", bool admin = false, params string[] groups) =>
        new(tenant, new HashSet<string> { "user-alice" }, groups.ToHashSet(), new HashSet<string> { "employee" }, admin);

    [Fact]
    public void UserGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.True(Scope().CanRead(Document(), grants));
    }

    [Fact]
    public void GroupGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Group, "hr", PermissionLevel.Read) };
        Assert.True(Scope(groups: "hr").CanRead(Document(), grants));
    }

    [Fact]
    public void RoleGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Role, "employee", PermissionLevel.Read) };
        Assert.True(Scope().CanRead(Document(), grants));
    }

    [Fact]
    public void NoMatchingGrantDeniesRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Group, "finance", PermissionLevel.Read) };
        Assert.False(Scope(groups: "hr").CanRead(Document(), grants));
    }

    [Fact]
    public void CrossTenantGrantDoesNotAllowRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.False(Scope("tenant-b").CanRead(Document("tenant-a"), grants));
    }

    [Fact]
    public void AdministratorReadsWithinTenant()
    {
        Assert.True(Scope(admin: true).CanRead(Document(), []));
    }

    [Fact]
    public void AdministratorCannotCrossTenant()
    {
        Assert.False(Scope("tenant-b", admin: true).CanRead(Document("tenant-a"), []));
    }

    [Fact]
    public void GrantForAnotherDocumentDoesNotMatch()
    {
        var grants = new[] { new DocumentGrant(Guid.NewGuid(), PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.False(Scope().CanRead(Document(), grants));
    }
}
