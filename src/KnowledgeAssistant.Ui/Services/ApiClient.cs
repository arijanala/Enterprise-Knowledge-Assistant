using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAssistant.Ui.Models;

namespace KnowledgeAssistant.Ui.Services;

public sealed class ApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Small typed client for the Knowledge Assistant API, called server-side with the user token.</summary>
public sealed class ApiClient(HttpClient http, TokenService tokens)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<DocumentDto>> GetDocumentsAsync(CancellationToken cancellationToken = default) =>
        GetListAsync<DocumentDto>("api/documents", cancellationToken);

    public Task<IReadOnlyList<AdminDocumentDto>> GetAdminDocumentsAsync(CancellationToken cancellationToken = default) =>
        GetListAsync<AdminDocumentDto>("api/admin/documents", cancellationToken);

    public Task<IReadOnlyList<PrincipalDto>> GetPrincipalsAsync(CancellationToken cancellationToken = default) =>
        GetListAsync<PrincipalDto>("api/admin/users", cancellationToken);

    public async Task<AskResponse> AskAsync(string question, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/chat/ask",
            JsonContent.Create(new { question }, options: JsonOptions), cancellationToken);
        return await response.Content.ReadFromJsonAsync<AskResponse>(JsonOptions, cancellationToken)
            ?? throw new ApiException(502, "The API returned an empty answer.");
    }

    public async Task<UploadEnvelope> UploadAsync(
        Stream content,
        string fileName,
        string contentType,
        string? department,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        if (!string.IsNullOrWhiteSpace(contentType))
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", fileName);
        if (!string.IsNullOrWhiteSpace(department))
            form.Add(new StringContent(department), "department");

        using var response = await SendAsync(HttpMethod.Post, "api/documents", form, cancellationToken);
        return await response.Content.ReadFromJsonAsync<UploadEnvelope>(JsonOptions, cancellationToken)
            ?? throw new ApiException(502, "The API returned an empty upload response.");
    }

    public async Task<DownloadDto?> DownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"api/documents/{id}/download", null, cancellationToken,
            allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? $"document-{id}";
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        return new DownloadDto(bytes, fileName, contentType);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"api/documents/{id}", null, cancellationToken,
            allowNotFound: true);
        return response.StatusCode != HttpStatusCode.NotFound;
    }

    public async Task ReindexAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, $"api/admin/documents/{id}/reindex", null, cancellationToken);
    }

    public async Task SetPermissionsAsync(
        Guid id,
        IReadOnlyList<PermissionInputDto> grants,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Put, $"api/admin/documents/{id}/permissions",
            JsonContent.Create(new { grants }, options: JsonOptions), cancellationToken);
    }

    private async Task<IReadOnlyList<T>> GetListAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return await response.Content.ReadFromJsonAsync<List<T>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAccessTokenAsync(cancellationToken));

        var response = await http.SendAsync(request, cancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            return response;

        await EnsureSuccessAsync(response, cancellationToken);
        return response;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        var statusCode = (int)response.StatusCode;
        var message = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? "The Knowledge Assistant API rejected the request."
            : response.ReasonPhrase!;

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
            {
                message = detail.GetString()!;
            }
            else if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var first = errors.EnumerateObject().FirstOrDefault();
                if (first.Value.ValueKind == JsonValueKind.Array && first.Value.GetArrayLength() > 0)
                    message = first.Value[0].GetString() ?? message;
            }
            else if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            {
                message = title.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Keep the HTTP reason phrase when the body is not JSON.
        }

        response.Dispose();
        throw new ApiException(statusCode, message);
    }
}
