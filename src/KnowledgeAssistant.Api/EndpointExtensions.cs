using System.Security.Claims;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Api;

public sealed record PermissionInput(PrincipalType PrincipalType, string PrincipalId);
public sealed record SetPermissionsRequest(IReadOnlyList<PermissionInput> Grants);
public sealed record DocumentResponse(
    Guid Id,
    string Name,
    string Department,
    DocumentState State,
    string? ContentType,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    int Attempts,
    string? FailureReason);
public sealed record AdminDocumentResponse(
    Guid Id,
    string Name,
    string Department,
    DocumentState State,
    string? ContentType,
    long SizeBytes,
    string? ContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    int Attempts,
    string? FailureReason,
    IReadOnlyList<GrantResponse> Grants);
public sealed record GrantResponse(PrincipalType PrincipalType, string PrincipalId, PermissionLevel Permission);

public static class EndpointExtensions
{
    public static IEndpointRouteBuilder MapKnowledgeApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization("Employee");

        api.MapGet("/documents", async (ClaimsPrincipal user, IDocumentRepository documents, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var docs = await documents.ListReadableAsync(scope, ct);
            // Employees see only retrievable documents. Administrators see lifecycle state too.
            var visible = docs.Where(d => scope.IsAdministrator || d.IsRetrievable);
            return Results.Ok(visible.Select(d => ToResponse(d, includeFailure: scope.IsAdministrator)));
        });

        api.MapGet("/documents/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var document = await management.GetAuthorizedAsync(id, scope, ct);
            if (document is null || (!document.IsRetrievable && !scope.IsAdministrator)) return Results.NotFound();
            return Results.Ok(ToResponse(document, includeFailure: scope.IsAdministrator));
        });

        api.MapGet("/documents/{id:guid}/download", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var result = await management.OpenAuthorizedAsync(id, scope, ct);
            if (result is null) return Results.NotFound();
            var (document, stream) = result.Value;
            return Results.File(stream, document.ContentType ?? "application/octet-stream", document.Name, enableRangeProcessing: true);
        });

        api.MapPost("/documents", async (HttpRequest request, ClaimsPrincipal user, DocumentUploadService uploader, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "A multipart/form-data upload is required." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null) return Results.BadRequest(new { error = "A file field is required." });
            var department = form["department"].FirstOrDefault();
            var tenant = RequestScope.Tenant(user);
            await using var stream = file.OpenReadStream();
            var uploaded = await uploader.UploadAsync(tenant, file.FileName, department, file.ContentType, stream, file.Length, ct);
            var response = ToResponse(uploaded.Document, includeFailure: true);
            return uploaded.Created
                ? Results.Accepted($"/api/documents/{uploaded.Document.Id}", new { document = response, duplicate = false })
                : Results.Ok(new { document = response, duplicate = true });
        }).RequireAuthorization("Administrator").RequireRateLimiting("upload").DisableAntiforgery();

        api.MapDelete("/documents/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var deleted = await management.DeleteAsync(id, RequestScope.Tenant(user), ct);
            return deleted ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization("Administrator");

        api.MapPost("/chat/ask", async (AskRequest body, ClaimsPrincipal user, AskQuestionHandler handler, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Question))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["question"] = ["Question is required."] });
            var response = await handler.HandleAsync(body, RequestScope.From(user), ct);
            return Results.Ok(response);
        }).RequireRateLimiting("chat");

        var admin = app.MapGroup("/api/admin").RequireAuthorization("Administrator");

        admin.MapGet("/documents", async (ClaimsPrincipal user, IDocumentRepository documents, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var docs = await documents.ListAllAsync(tenant, ct);
            var grants = await documents.GetGrantsAsync(docs.Select(d => d.Id), ct);
            var byDocument = grants.GroupBy(g => g.DocumentId).ToDictionary(g => g.Key, g => g.ToArray());
            return Results.Ok(docs.Select(d => ToAdminResponse(d, byDocument.GetValueOrDefault(d.Id, []))));
        });

        admin.MapGet("/documents/{id:guid}/permissions", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var grants = await management.GetGrantsAsync(id, RequestScope.Tenant(user), ct);
            return Results.Ok(grants.Select(g => new GrantResponse(g.PrincipalType, g.PrincipalId, g.Permission)));
        });

        admin.MapPut("/documents/{id:guid}/permissions", async (Guid id, SetPermissionsRequest body, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var grants = body.Grants
                .Select(g => new DocumentGrant(id, g.PrincipalType, g.PrincipalId, PermissionLevel.Read))
                .DistinctBy(g => (g.PrincipalType, g.PrincipalId))
                .ToArray();
            await management.SetPermissionsAsync(id, RequestScope.Tenant(user), grants, ct);
            return Results.NoContent();
        });

        admin.MapPost("/documents/{id:guid}/reindex", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            await management.ReindexAsync(id, RequestScope.Tenant(user), ct);
            return Results.Accepted($"/api/documents/{id}");
        });

        admin.MapGet("/users", async (ClaimsPrincipal user, IDocumentRepository documents, CancellationToken ct) =>
        {
            // Keycloak remains the identity source of truth. This endpoint lists principals
            // referenced by ACLs so an administrator can manage grants without a separate user store.
            var principals = await documents.ListPrincipalsAsync(RequestScope.Tenant(user), ct);
            return Results.Ok(principals.Select(p => new { principalType = p.PrincipalType.ToString(), p.PrincipalId, p.GrantCount }));
        });

        return app;
    }

    private static DocumentResponse ToResponse(DocumentRecord d, bool includeFailure) => new(
        d.Id, d.Name, d.Department, d.State, d.ContentType, d.SizeBytes, d.CreatedAt, d.UpdatedAt,
        d.Attempts, includeFailure ? d.FailureReason : null);

    private static AdminDocumentResponse ToAdminResponse(DocumentRecord d, IReadOnlyList<DocumentGrant> grants) => new(
        d.Id, d.Name, d.Department, d.State, d.ContentType, d.SizeBytes, d.ContentHash, d.CreatedAt, d.UpdatedAt,
        d.Attempts, d.FailureReason, grants.Select(g => new GrantResponse(g.PrincipalType, g.PrincipalId, g.Permission)).ToArray());
}
