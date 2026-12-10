using System.Globalization;
using System.Security.Claims;
using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Api;

public sealed record PermissionInput(PrincipalType PrincipalType, string PrincipalId);
public sealed record SetPermissionsRequest(IReadOnlyList<PermissionInput> Grants);
public sealed record FeedbackInput(string Question, string Answer, string Rating, string? Comment);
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

        api.MapGet("/documents", async (string? q, int? skip, int? take, ClaimsPrincipal user,
            IDocumentRepository documents, HttpResponse response, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var (safeSkip, safeTake) = DocumentPaging.Normalize(skip, take);
            // Employees see only retrievable documents. Administrators see lifecycle state too.
            var page = await documents.ListReadablePageAsync(
                scope, q, onlyReady: !scope.IsAdministrator, safeSkip, safeTake, ct);
            return PageResult(page, response, safeSkip, safeTake,
                d => ToResponse(d, includeFailure: scope.IsAdministrator));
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

        api.MapGet("/documents/{id:guid}/preview", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var result = await management.OpenAuthorizedAsync(id, scope, ct);
            if (result is null) return Results.NotFound();
            var (document, stream) = result.Value;
            // No file name means an inline disposition: browsers render PDFs and text in a tab.
            return Results.File(stream, document.ContentType ?? "application/octet-stream", enableRangeProcessing: true);
        });

        api.MapPost("/documents", async (HttpRequest request, ClaimsPrincipal user, DocumentUploadService uploader,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "A multipart/form-data upload is required." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null) return Results.BadRequest(new { error = "A file field is required." });
            var department = form["department"].FirstOrDefault();
            var tenant = RequestScope.Tenant(user);
            await using var stream = file.OpenReadStream();
            var uploaded = await uploader.UploadAsync(tenant, file.FileName, department, file.ContentType, stream, file.Length, ct);
            await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.upload", "document",
                uploaded.Document.Id.ToString(), $"bytes={uploaded.Document.SizeBytes};duplicate={!uploaded.Created}",
                http.TraceIdentifier, ct);
            var response = ToResponse(uploaded.Document, includeFailure: true);
            return uploaded.Created
                ? Results.Accepted($"/api/documents/{uploaded.Document.Id}", new { document = response, duplicate = false })
                : Results.Ok(new { document = response, duplicate = true });
        }).RequireAuthorization("Administrator").RequireRateLimiting("upload").DisableAntiforgery();

        api.MapDelete("/documents/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentManagementService management,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var deleted = await management.DeleteAsync(id, tenant, ct);
            if (!deleted) return Results.NotFound();
            await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.delete", "document", id.ToString(),
                null, http.TraceIdentifier, ct);
            return Results.NoContent();
        }).RequireAuthorization("Administrator");

        api.MapPost("/chat/ask", async (AskRequest body, ClaimsPrincipal user, AskQuestionHandler handler,
            IChatHistoryStore history, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Question))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["question"] = ["Question is required."] });
            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var response = await handler.HandleAsync(body, scope, ct);
            // Persist the turn even when the outcome is no_evidence: the conversation stays
            // continuous across reloads, and feedback/quality review can see what was asked.
            await history.AppendAsync(scope.TenantId, subject, body.Question.Trim(), response.Answer, response.Outcome, ct);
            await audit.RecordAsync(scope.TenantId, subject, "chat.ask", "chat", null,
                $"outcome={response.Outcome};sources={response.Sources.Count}", http.TraceIdentifier, ct);
            return Results.Ok(response);
        }).RequireRateLimiting("chat");

        api.MapPost("/chat/feedback", async (FeedbackInput body, ClaimsPrincipal user, IFeedbackStore feedback,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var rating = (body.Rating ?? string.Empty).Trim().ToLowerInvariant();
            if (rating is not ("up" or "down"))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["rating"] = ["Rating must be 'up' or 'down'."] });

            var question = (body.Question ?? string.Empty).Trim();
            if (question.Length is < 3 or > 2000)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["question"] = ["Question must be between 3 and 2000 characters."] });

            var answer = (body.Answer ?? string.Empty).Trim();
            if (answer.Length == 0)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = ["An answer is required."] });
            if (answer.Length > 16000) answer = answer[..16000];

            var comment = string.IsNullOrWhiteSpace(body.Comment) ? null : body.Comment.Trim();
            if (comment is { Length: > 1000 }) comment = comment[..1000];

            var scope = RequestScope.From(user);
            await feedback.SaveAsync(scope.TenantId, RequestScope.Subject(user),
                new AnswerFeedback(question, answer, rating, comment), ct);
            await audit.RecordAsync(scope.TenantId, RequestScope.Subject(user), "chat.feedback", "feedback", null,
                $"rating={rating}", http.TraceIdentifier, ct);
            return Results.NoContent();
        }).RequireRateLimiting("chat");

        api.MapGet("/chat/history", async (int? take, ClaimsPrincipal user, IChatHistoryStore history, CancellationToken ct) =>
            Results.Ok(await history.ListAsync(RequestScope.Tenant(user), RequestScope.Subject(user),
                Math.Clamp(take ?? 20, 1, 100), ct)));

        api.MapDelete("/chat/history", async (ClaimsPrincipal user, IChatHistoryStore history, IAuditLog audit,
            HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var subject = RequestScope.Subject(user);
            await history.ClearAsync(tenant, subject, ct);
            await audit.RecordAsync(tenant, subject, "chat.history_clear", "chat", null, null, http.TraceIdentifier, ct);
            return Results.NoContent();
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization("Administrator");

        admin.MapGet("/documents", async (string? q, int? skip, int? take, ClaimsPrincipal user,
            IDocumentRepository documents, HttpResponse response, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var (safeSkip, safeTake) = DocumentPaging.Normalize(skip, take);
            var page = await documents.ListAllPageAsync(tenant, q, safeSkip, safeTake, ct);
            var grants = await documents.GetGrantsAsync(page.Items.Select(d => d.Id), ct);
            var byDocument = grants.GroupBy(g => g.DocumentId).ToDictionary(g => g.Key, g => g.ToArray());
            return PageResult(page, response, safeSkip, safeTake,
                d => ToAdminResponse(d, byDocument.GetValueOrDefault(d.Id, [])));
        });

        admin.MapGet("/documents/{id:guid}/permissions", async (Guid id, ClaimsPrincipal user, DocumentManagementService management, CancellationToken ct) =>
        {
            var grants = await management.GetGrantsAsync(id, RequestScope.Tenant(user), ct);
            return Results.Ok(grants.Select(g => new GrantResponse(g.PrincipalType, g.PrincipalId, g.Permission)));
        });

        admin.MapPut("/documents/{id:guid}/permissions", async (Guid id, SetPermissionsRequest body, ClaimsPrincipal user,
            DocumentManagementService management, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var grants = body.Grants
                .Select(g => new DocumentGrant(id, g.PrincipalType, g.PrincipalId, PermissionLevel.Read))
                .DistinctBy(g => (g.PrincipalType, g.PrincipalId))
                .ToArray();
            var tenant = RequestScope.Tenant(user);
            await management.SetPermissionsAsync(id, tenant, grants, ct);
            await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.permissions", "document", id.ToString(),
                $"grants={grants.Length}", http.TraceIdentifier, ct);
            return Results.NoContent();
        });

        admin.MapPost("/documents/{id:guid}/reindex", async (Guid id, ClaimsPrincipal user, DocumentManagementService management,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            await management.ReindexAsync(id, tenant, ct);
            await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.reindex", "document", id.ToString(),
                null, http.TraceIdentifier, ct);
            return Results.Accepted($"/api/documents/{id}");
        });

        admin.MapGet("/users", async (ClaimsPrincipal user, IDocumentRepository documents, CancellationToken ct) =>
        {
            // Keycloak remains the identity source of truth. This endpoint lists principals
            // referenced by ACLs so an administrator can manage grants without a separate user store.
            var principals = await documents.ListPrincipalsAsync(RequestScope.Tenant(user), ct);
            return Results.Ok(principals.Select(p => new { principalType = p.PrincipalType.ToString(), p.PrincipalId, p.GrantCount }));
        });

        admin.MapGet("/audit", async (int? take, ClaimsPrincipal user, IAuditLog audit, CancellationToken ct) =>
            Results.Ok(await audit.ListAsync(RequestScope.Tenant(user), Math.Clamp(take ?? 100, 1, 200), ct)));

        admin.MapGet("/feedback", async (int? take, ClaimsPrincipal user, IFeedbackStore feedback, CancellationToken ct) =>
            Results.Ok(await feedback.ListAsync(RequestScope.Tenant(user), Math.Clamp(take ?? 50, 1, 200), ct)));

        return app;
    }

    private static IResult PageResult<T>(
        DocumentPage page, HttpResponse response, int skip, int take, Func<DocumentRecord, T> map)
    {
        response.Headers["X-Total-Count"] = page.TotalCount.ToString(CultureInfo.InvariantCulture);
        response.Headers["X-Page-Skip"] = skip.ToString(CultureInfo.InvariantCulture);
        response.Headers["X-Page-Size"] = take.ToString(CultureInfo.InvariantCulture);
        return Results.Ok(page.Items.Select(map).ToArray());
    }

    private static DocumentResponse ToResponse(DocumentRecord d, bool includeFailure) => new(
        d.Id, d.Name, d.Department, d.State, d.ContentType, d.SizeBytes, d.CreatedAt, d.UpdatedAt,
        d.Attempts, includeFailure ? d.FailureReason : null);

    private static AdminDocumentResponse ToAdminResponse(DocumentRecord d, IReadOnlyList<DocumentGrant> grants) => new(
        d.Id, d.Name, d.Department, d.State, d.ContentType, d.SizeBytes, d.ContentHash, d.CreatedAt, d.UpdatedAt,
        d.Attempts, d.FailureReason, grants.Select(g => new GrantResponse(g.PrincipalType, g.PrincipalId, g.Permission)).ToArray());
}
