using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Distributed;

namespace KnowledgeAssistant.Ui.Services;

/// <summary>
/// Stores authentication tickets (including Keycloak tokens) in the server-side cache so the
/// browser only holds an opaque session key. This keeps access and refresh tokens out of the
/// cookie and avoids the 4 KB cookie limit.
/// </summary>
public sealed class DistributedCacheTicketStore(IDistributedCache cache) : ITicketStore
{
    private const string Prefix = "aegis-ui-ticket:";
    private static readonly DistributedCacheEntryOptions EntryOptions = new()
    {
        SlidingExpiration = TimeSpan.FromHours(8)
    };

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = Guid.NewGuid().ToString("N");
        await RenewAsync(key, ticket);
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        var bytes = TicketSerializer.Default.Serialize(ticket);
        return cache.SetAsync(Prefix + key, bytes, EntryOptions);
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var cacheKey = Prefix + key;
        var bytes = await cache.GetAsync(cacheKey);
        if (bytes is null) return null;
        try
        {
            return TicketSerializer.Default.Deserialize(bytes);
        }
        catch (Exception)
        {
            // A stale or incompatible payload must not fail every request. Drop it so the
            // caller treats the session as gone and challenges the user again.
            await cache.RemoveAsync(cacheKey);
            return null;
        }
    }

    public Task RemoveAsync(string key) => cache.RemoveAsync(Prefix + key);
}
