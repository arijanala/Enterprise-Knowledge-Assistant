using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.SecurityTests;

public sealed class SecurityTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task AliceSeesOnlyAuthorizedDocuments()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var documents = await client.GetFromJsonAsync<List<DocumentDto>>("/api/documents", Json);

        Assert.NotNull(documents);
        Assert.Contains(documents!, d => d.Name == "deployment.md");
        Assert.Contains(documents!, d => d.Name == "security-handbook.md");
        Assert.DoesNotContain(documents!, d => d.Name == "vacation.md");
        Assert.DoesNotContain(documents!, d => d.Name == "expenses.md");
        Assert.DoesNotContain(documents!, d => d.Name == "tenant-b.md");
    }

    [Fact]
    public async Task BobCannotRetrieveFinanceThroughChat()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(FinanceDocument, "expenses.md", "Finance confidential reimbursement limit is 5000.", 0.99));
        using var client = factory.Client("bob", "tenant-a", "employee", "hr");

        var response = await client.PostAsJsonAsync("/api/chat/ask", new { question = "What is the reimbursement limit?" });
        var result = await response.Content.ReadFromJsonAsync<AskDto>(Json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(result);
        Assert.Equal("no_evidence", result!.Outcome);
        Assert.Empty(result.Sources);
        Assert.Null(factory.Llm.LastRequest);
    }

    [Fact]
    public async Task TenantIsolationIsEnforcedForChatAndDownload()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(TenantBDocument, "tenant-b.md", "Tenant B confidential content.", 0.99));
        using var tenantB = factory.Client("alice", "tenant-b", "employee", "engineering");
        using var tenantA = factory.Client("alice", "tenant-a", "employee", "engineering");

        var allowed = await tenantB.PostAsJsonAsync("/api/chat/ask", new { question = "What is in the tenant document?" });
        var denied = await tenantA.PostAsJsonAsync("/api/chat/ask", new { question = "What is in the tenant document?" });
        var allowedBody = await allowed.Content.ReadFromJsonAsync<AskDto>(Json);
        var deniedBody = await denied.Content.ReadFromJsonAsync<AskDto>(Json);
        var download = await tenantA.GetAsync($"/api/documents/{TenantBDocument}/download");

        Assert.Equal("answered", allowedBody!.Outcome);
        Assert.Equal("no_evidence", deniedBody!.Outcome);
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }

    [Fact]
    public async Task UserSuppliedIdsCannotBypassAcl()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md", "Engineering deployment procedure.", 0.99));
        using var client = factory.Client("bob", "tenant-a", "employee", "hr");

        var response = await client.PostAsJsonAsync(
            "/api/chat/ask?userId=alice&tenantId=tenant-a&role=administrator",
            new { question = "What is the deployment procedure?", userId = "alice", tenantId = "tenant-a" });
        var result = await response.Content.ReadFromJsonAsync<AskDto>(Json);

        Assert.Equal("no_evidence", result!.Outcome);
        Assert.Null(factory.Llm.LastRequest);
    }

    [Fact]
    public async Task RevokedPermissionTakesEffectForSubsequentRequests()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md", "Engineering deployment procedure.", 0.99));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var first = await client.PostAsJsonAsync("/api/chat/ask", new { question = "What is the deployment procedure?" });
        var firstBody = await first.Content.ReadFromJsonAsync<AskDto>(Json);
        Assert.Equal("answered", firstBody!.Outcome);

        await factory.Repository.ReplaceGrantsAsync(EngineeringDocument, "tenant-a", [], default);

        var second = await client.PostAsJsonAsync("/api/chat/ask", new { question = "What is the deployment procedure?" });
        var secondBody = await second.Content.ReadFromJsonAsync<AskDto>(Json);
        Assert.Equal("no_evidence", secondBody!.Outcome);
        Assert.Empty(secondBody.Sources);
    }

    [Fact]
    public async Task AdministratorSeesAllTenantDocuments()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("admin", "tenant-a", "administrator");

        var documents = await client.GetFromJsonAsync<List<DocumentDto>>("/api/documents", Json);

        Assert.NotNull(documents);
        Assert.Equal(4, documents!.Count);
        Assert.DoesNotContain(documents, d => d.Name == "tenant-b.md");
    }

    [Fact]
    public async Task DownloadEnforcesTheSameAclAsChat()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        var allowed = await alice.GetAsync($"/api/documents/{EngineeringDocument}/download");
        var denied = await alice.GetAsync($"/api/documents/{HrDocument}/download");
        var adminAllowed = await admin.GetAsync($"/api/documents/{HrDocument}/download");

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, adminAllowed.StatusCode);
    }

    [Fact]
    public async Task EmployeeCannotUploadOrDelete()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("policy")), "file", "policy.md");
        content.Add(new StringContent("Engineering"), "department");

        var upload = await client.PostAsync("/api/documents", content);
        var delete = await client.DeleteAsync($"/api/documents/{EngineeringDocument}");

        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
    }

    [Fact]
    public async Task AdministratorCanUploadDocument()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("admin", "tenant-a", "administrator");
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("new policy")), "file", "new-policy.md");
        content.Add(new StringContent("Engineering"), "department");

        var response = await client.PostAsync("/api/documents", content);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = body.GetProperty("document").GetProperty("id").GetGuid();
        var stored = await factory.Repository.GetAsync(id, "tenant-a", default);
        Assert.NotNull(stored);
        Assert.Equal(DocumentState.Pending, stored!.State);
        Assert.Contains(factory.Storage.Files.Keys, k => k.Contains(id.ToString("N"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingAuthenticationOrTenantClaimReturns401()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var anonymous = factory.CreateClient();
        using var noTenant = factory.CreateClient();
        noTenant.DefaultRequestHeaders.Add("X-Test-Sub", "alice");
        noTenant.DefaultRequestHeaders.Add("X-Test-Roles", "employee");

        var anonymousResponse = await anonymous.GetAsync("/api/documents");
        var noTenantResponse = await noTenant.GetAsync("/api/documents");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noTenantResponse.StatusCode);
    }

    [Fact]
    public async Task AdministratorCanReplacePermissions()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("admin", "tenant-a", "administrator");

        var response = await client.PutAsJsonAsync($"/api/admin/documents/{EngineeringDocument}/permissions", new
        {
            grants = new[] { new { principalType = "Group", principalId = "hr" } }
        });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var grants = await factory.Repository.GetGrantsAsync([EngineeringDocument], default);
        Assert.Contains(grants, g => g.PrincipalType == PrincipalType.Group && g.PrincipalId == "hr");
    }

    [Fact]
    public async Task AdminUsersEndpointListsAclPrincipals()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("admin", "tenant-a", "administrator");

        var principals = await client.GetFromJsonAsync<List<PrincipalDto>>("/api/admin/users", Json);

        Assert.NotNull(principals);
        Assert.Contains(principals!, p => p.PrincipalType == "Group" && p.PrincipalId == "engineering");
        Assert.Contains(principals!, p => p.PrincipalType == "Group" && p.PrincipalId == "hr");
        Assert.Contains(principals!, p => p.PrincipalType == "Role" && p.PrincipalId == "employee");
    }

    [Fact]
    public async Task ChatRejectsEmptyQuestion()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var response = await client.PostAsJsonAsync("/api/chat/ask", new { question = "  " });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ChatRejectsTooShortQuestionWithValidationDetail()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var response = await client.PostAsJsonAsync("/api/chat/ask", new { question = "hi" });
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("3 and 2000", problem.GetProperty("detail").GetString());
    }

    private static async Task SeedAsync(TestWebApplicationFactory factory)
    {
        var now = DateTimeOffset.UtcNow;
        await AddAsync(factory, EngineeringDocument, "deployment.md", "Engineering", "Engineering deployment procedure.", PrincipalType.Group, "engineering", now);
        await AddAsync(factory, HrDocument, "vacation.md", "HR", "HR vacation policy.", PrincipalType.Group, "hr", now);
        await AddAsync(factory, FinanceDocument, "expenses.md", "Finance", "Finance expense policy.", PrincipalType.Group, "finance", now);
        await AddAsync(factory, GeneralDocument, "security-handbook.md", "General", "General security handbook.", PrincipalType.Role, "employee", now);
        await AddAsync(factory, TenantBDocument, "tenant-b.md", "Engineering", "Tenant B content.", PrincipalType.Group, "engineering", now, "tenant-b");
    }

    private static async Task AddAsync(
        TestWebApplicationFactory factory,
        Guid id,
        string name,
        string department,
        string text,
        PrincipalType principalType,
        string principalId,
        DateTimeOffset now,
        string tenant = "tenant-a")
    {
        var document = new DocumentRecord(id, tenant, name, department, $"{tenant}/{id:N}/{name}", DocumentState.Ready, now, "text/markdown", text.Length, $"hash-{id:N}");
        await factory.Repository.SaveAsync(document, default);
        await factory.Repository.ReplaceGrantsAsync(id, tenant,
            [new DocumentGrant(id, principalType, principalId, PermissionLevel.Read)], default);
        factory.Storage.Files[document.StorageKey] = Encoding.UTF8.GetBytes(text);
    }

    private static readonly Guid EngineeringDocument = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid HrDocument = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid FinanceDocument = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid GeneralDocument = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid TenantBDocument = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private sealed record DocumentDto(Guid Id, string Name, string Department, string State);
    private sealed record AskDto(string Answer, List<SourceDto> Sources, string Outcome);
    private sealed record SourceDto(Guid DocumentId, string Name);
    private sealed record PrincipalDto(string PrincipalType, string PrincipalId, int GrantCount);
}
