using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;

namespace DBADashWeb.Security;

/// <summary>
/// The people who have signed in with OpenID Connect, with their groups.  Browsers only have a random key to theirs, as someone can be in more
/// groups than fit in a cookie, and any of them could be given access later.  They are gone when the app restarts, and people sign in again.
/// </summary>
public sealed class SignInSessions(TimeProvider time) : ITicketStore, IDisposable
{
    private readonly MemoryCache sessions = new(new MemoryCacheOptions());

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Keep(key, ticket);
        return Task.FromResult(key);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        Keep(key, ticket);
        return Task.CompletedTask;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(sessions.Get<AuthenticationTicket>(key));

    public Task RemoveAsync(string key)
    {
        sessions.Remove(key);
        return Task.CompletedTask;
    }

    /// <summary>No longer than the sign-in is good for</summary>
    private void Keep(string key, AuthenticationTicket ticket)
    {
        var left = (ticket.Properties.ExpiresUtc ?? time.GetUtcNow().AddHours(24)) - time.GetUtcNow();
        if (left > TimeSpan.Zero) sessions.Set(key, ticket, left);
    }

    public void Dispose() => sessions.Dispose();
}
