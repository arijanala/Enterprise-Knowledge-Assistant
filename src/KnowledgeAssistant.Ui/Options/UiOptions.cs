namespace KnowledgeAssistant.Ui.Options;

public sealed class UiOptions
{
    public const string SectionName = "Ui";

    /// <summary>Public issuer URL that appears in tokens and in the browser redirect.</summary>
    public string Authority { get; set; } = "http://localhost:8080/realms/aegis";

    /// <summary>Optional internal discovery URL used for server-to-server calls inside Compose.</summary>
    public string? MetadataAddress { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public string ClientId { get; set; } = "knowledge-ui";

    /// <summary>Base URL of the Knowledge Assistant API, called server-side with the user's token.</summary>
    public string ApiBaseUrl { get; set; } = "http://localhost:5224/";
}
