using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KnowledgeAssistant.Ui.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Ui.Services;

/// <summary>The sign-in session is gone or cannot be refreshed; ask the user to authenticate again.</summary>
public sealed class SessionExpiredException() : Exception("The sign-in session expired. Please sign in again.");

/// <summary>
/// Reads the user's Keycloak access token from the server-side ticket and refreshes it with the
/// refresh token when it is close to expiry. Tokens never reach the browser.
/// </summary>
public sealed class TokenService(
    IHttpContextAccessor httpContextAccessor,
    IOptionsMonitor<UiOptions> options,
    IOptionsMonitor<CookieAuthenticationOptions> cookieOptions,
    IHttpClientFactory httpClientFactory,
    IDistributedCache cache,
    ILogger<TokenService> logger)
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim[] RefreshStripes = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var context = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HTTP context is available.");

        var auth = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!auth.Succeeded || auth.Properties is null || auth.Principal is null)
            throw new SessionExpiredException();

        var accessToken = auth.Properties.GetTokenValue("access_token");
        if (!string.IsNullOrWhiteSpace(accessToken) && !IsExpiring(auth.Properties))
            return accessToken;

        return await RefreshAsync(context, auth, cancellationToken);
    }

    private static bool IsExpiring(AuthenticationProperties properties)
    {
        var value = properties.GetTokenValue("expires_at");
        return !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            || expiresAt <= DateTimeOffset.UtcNow.Add(RefreshMargin);
    }

    private async Task<string> RefreshAsync(HttpContext context, AuthenticateResult auth, CancellationToken cancellationToken)
    {
        var initialRefreshToken = auth.Properties!.GetTokenValue("refresh_token");
        if (string.IsNullOrWhiteSpace(initialRefreshToken))
            throw new SessionExpiredException();

        // Single-flight per session, not per refresh token. In-flight requests for one session
        // carry different token state but the same opaque session key in the cookie.
        var authCookie = cookieOptions.Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var cookieName = authCookie.Cookie.Name;
        var sessionKey = string.IsNullOrWhiteSpace(cookieName) ? null : context.Request.Cookies[cookieName];
        var stripe = RefreshStripes[GetStripeIndex(sessionKey ?? initialRefreshToken)];
        await stripe.WaitAsync(cancellationToken);
        try
        {
            // Another concurrent request for this session may have already refreshed the ticket.
            var latestAuth = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (!latestAuth.Succeeded || latestAuth.Properties is null || latestAuth.Principal is null)
                throw new SessionExpiredException();

            var latestAccessToken = latestAuth.Properties.GetTokenValue("access_token");
            if (!string.IsNullOrWhiteSpace(latestAccessToken) && !IsExpiring(latestAuth.Properties))
                return latestAccessToken;

            var properties = latestAuth.Properties;
            var refreshToken = properties.GetTokenValue("refresh_token");
            if (string.IsNullOrWhiteSpace(refreshToken))
                throw new SessionExpiredException();

            var metadataAddress = options.CurrentValue.MetadataAddress;
            if (string.IsNullOrWhiteSpace(metadataAddress))
                metadataAddress = options.CurrentValue.Authority.TrimEnd('/') + "/.well-known/openid-configuration";

            string? tokenEndpoint;
            try
            {
                tokenEndpoint = await GetTokenEndpointAsync(metadataAddress, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                logger.LogWarning("OpenID discovery failed while refreshing the UI session: {FailureType}", ex.GetType().Name);
                throw new SessionExpiredException();
            }

            if (string.IsNullOrWhiteSpace(tokenEndpoint))
                throw new SessionExpiredException();

            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = options.CurrentValue.ClientId,
                    ["refresh_token"] = refreshToken
                })
            };
            using var response = await httpClientFactory.CreateClient("oidc").SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Keycloak token refresh failed with status {StatusCode}.", (int)response.StatusCode);
                throw new SessionExpiredException();
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token") ?? throw new SessionExpiredException();
            var expiresIn = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds)
                ? seconds
                : 300;

            properties.UpdateTokenValue("access_token", accessToken);
            properties.UpdateTokenValue("expires_at",
                DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("o", CultureInfo.InvariantCulture));
            properties.UpdateTokenValue("token_type", GetString(root, "token_type") ?? "Bearer");

            var newRefreshToken = GetString(root, "refresh_token");
            if (!string.IsNullOrWhiteSpace(newRefreshToken))
                properties.UpdateTokenValue("refresh_token", newRefreshToken);

            var idToken = GetString(root, "id_token");
            if (!string.IsNullOrWhiteSpace(idToken))
                properties.UpdateTokenValue("id_token", idToken);

            var scope = GetString(root, "scope");
            if (!string.IsNullOrWhiteSpace(scope))
                properties.UpdateTokenValue("scope", scope);

            // Publish the refreshed tokens under the same session key. A new sign-in creates a
            // new key, so concurrent requests would keep reusing the old refresh token.
            properties.IssuedUtc = DateTimeOffset.UtcNow;
            var ticket = new AuthenticationTicket(
                latestAuth.Principal, properties, CookieAuthenticationDefaults.AuthenticationScheme);
            if (!string.IsNullOrWhiteSpace(sessionKey) && authCookie.SessionStore is { } sessionStore)
            {
                await sessionStore.RenewAsync(sessionKey, ticket);
            }
            else
            {
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, latestAuth.Principal, properties);
            }
            return accessToken;
        }
        finally
        {
            stripe.Release();
        }
    }

    private static int GetStripeIndex(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return (int)(BitConverter.ToUInt32(hash, 0) % (uint)RefreshStripes.Length);
    }

    private async Task<string?> GetTokenEndpointAsync(string metadataAddress, CancellationToken cancellationToken)
    {
        var cacheKey = "aegis-ui-oidc:" + metadataAddress;
        var metadata = await cache.GetStringAsync(cacheKey, cancellationToken);
        if (metadata is null)
        {
            var client = httpClientFactory.CreateClient("oidc");
            metadata = await client.GetStringAsync(metadataAddress, cancellationToken);
            await cache.SetStringAsync(cacheKey, metadata, new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30)
            }, cancellationToken);
        }

        using var document = JsonDocument.Parse(metadata);
        return document.RootElement.TryGetProperty("token_endpoint", out var endpoint)
            ? endpoint.GetString()
            : null;
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
