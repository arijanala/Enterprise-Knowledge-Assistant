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

public sealed record SourceDto(Guid DocumentId, string Name);

public sealed record AskResponse(string Answer, IReadOnlyList<SourceDto> Sources, string Outcome);

public sealed record ConversationTurnDto(string Question, string Answer);

public sealed record PermissionInputDto(string PrincipalType, string PrincipalId);

public sealed record UploadEnvelope(DocumentDto Document, bool Duplicate);

public sealed record DownloadDto(Stream Content, string FileName, string ContentType);
