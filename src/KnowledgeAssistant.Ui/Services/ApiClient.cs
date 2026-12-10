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

    public Task<PageDto<DocumentDto>> GetDocumentsAsync(
        string? query, int skip, int take, CancellationToken cancellationToken = default) =>
        GetPageAsync<DocumentDto>(ListPath("api/documents", query, skip, take), cancellationToken);

    public Task<PageDto<AdminDocumentDto>> GetAdminDocumentsAsync(
        string? query, int skip, int take, CancellationToken cancellationToken = default) =>
        GetPageAsync<AdminDocumentDto>(ListPath("api/admin/documents", query, skip, take), cancellationToken);

    public Task<IReadOnlyList<PrincipalDto>> GetPrincipalsAsync(CancellationToken cancellationToken = default) =>
        GetListAsync<PrincipalDto>("api/admin/users", cancellationToken);

    public Task<IReadOnlyList<AuditEntryDto>> GetAuditAsync(int take = 100, CancellationToken cancellationToken = default) =>
        GetListAsync<AuditEntryDto>($"api/admin/audit?take={take}", cancellationToken);

    public Task<IReadOnlyList<FeedbackEntryDto>> GetFeedbackAsync(int take = 50, CancellationToken cancellationToken = default) =>
        GetListAsync<FeedbackEntryDto>($"api/admin/feedback?take={take}", cancellationToken);

    public Task<IReadOnlyList<ChatTurnDto>> GetChatHistoryAsync(int take = 20, CancellationToken cancellationToken = default) =>
        GetListAsync<ChatTurnDto>($"api/chat/history?take={take}", cancellationToken);

    public async Task ClearChatHistoryAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, "api/chat/history", null, cancellationToken);
    }

    public async Task SendFeedbackAsync(FeedbackRequestDto feedback, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/chat/feedback",
            JsonContent.Create(feedback, options: JsonOptions), cancellationToken);
    }

    public async Task<AskResponse> AskAsync(
        string question,
        IReadOnlyList<ConversationTurnDto>? history = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/chat/ask",
            JsonContent.Create(new { question, history }, options: JsonOptions), cancellationToken);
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
        var response = await SendAsync(HttpMethod.Get, $"api/documents/{id}/download", null, cancellationToken,
            allowNotFound: true, completionOption: HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            var stream = new ResponseOwnedStream(body, response);
            var disposition = response.Content.Headers.ContentDisposition;
            var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? $"document-{id}";
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            return new DownloadDto(stream, fileName, contentType);
        }
        catch
        {
            response.Dispose();
            throw;
        }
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

    private async Task<PageDto<T>> GetPageAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        var items = await response.Content.ReadFromJsonAsync<List<T>>(JsonOptions, cancellationToken) ?? [];
        var total = response.Headers.TryGetValues("X-Total-Count", out var values) &&
                    int.TryParse(values.FirstOrDefault(), out var parsed)
            ? parsed
            : items.Count;
        return new PageDto<T>(items, total);
    }

    private static string ListPath(string path, string? query, int skip, int take)
    {
        var parameters = new List<string> { $"skip={Math.Max(0, skip)}", $"take={Math.Clamp(take, 1, 100)}" };
        if (!string.IsNullOrWhiteSpace(query))
            parameters.Add("q=" + Uri.EscapeDataString(query.Trim()));
        return path + "?" + string.Join('&', parameters);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken,
        bool allowNotFound = false,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAccessTokenAsync(cancellationToken));

        var response = await http.SendAsync(request, completionOption, cancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            return response;

        await EnsureSuccessAsync(response, cancellationToken);
        return response;
    }

    private sealed class ResponseOwnedStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            await base.DisposeAsync();
        }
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
