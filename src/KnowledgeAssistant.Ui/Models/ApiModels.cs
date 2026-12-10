namespace KnowledgeAssistant.Ui.Models;

public sealed record DocumentDto(
    Guid Id,
    string Name,
    string Department,
    string State,
    string? ContentType,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    int Attempts,
    string? FailureReason);

public sealed record GrantDto(string PrincipalType, string PrincipalId, string Permission);

public sealed record AdminDocumentDto(
    Guid Id,
    string Name,
    string Department,
    string State,
    string? ContentType,
    long SizeBytes,
    string? ContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    int Attempts,
    string? FailureReason,
    IReadOnlyList<GrantDto> Grants);

public sealed record PrincipalDto(string PrincipalType, string PrincipalId, int GrantCount);

public sealed record SourceDto(Guid DocumentId, string Name, string? Snippet, int? ChunkIndex);

public sealed record AskResponse(string Answer, IReadOnlyList<SourceDto> Sources, string Outcome);

public sealed record ConversationTurnDto(string Question, string Answer);

public sealed record ChatTurnDto(Guid Id, string Question, string Answer, string Outcome, DateTimeOffset CreatedAt);

public sealed record FeedbackRequestDto(string Question, string Answer, string Rating, string? Comment);

public sealed record FeedbackEntryDto(
    Guid Id,
    string UserId,
    string Question,
    string Answer,
    string Rating,
    string? Comment,
    DateTimeOffset CreatedAt);

public sealed record AuditEntryDto(
    Guid Id,
    string ActorId,
    string Action,
    string ResourceType,
    string? ResourceId,
    string? Detail,
    string? CorrelationId,
    DateTimeOffset CreatedAt);

public sealed record PermissionInputDto(string PrincipalType, string PrincipalId);

public sealed record PageDto<T>(IReadOnlyList<T> Items, int TotalCount);

public sealed record UploadEnvelope(DocumentDto Document, bool Duplicate);

public sealed record DownloadDto(Stream Content, string FileName, string ContentType);
