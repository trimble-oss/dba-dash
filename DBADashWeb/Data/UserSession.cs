using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Authorization;

namespace DBADashWeb.Data;

/// <summary>The person using this page.  Taken from their sign-in, so nothing on the page can say it is someone else.</summary>
public sealed class UserSession(AuthenticationStateProvider authentication, AccessResolver resolver, TimeProvider time)
{
    /// <summary>What they have access to now, which can be less than when they opened the page</summary>
    public async Task<UserAccess> GetAccessAsync()
    {
        if ((await authentication.GetAuthenticationStateAsync()).User.Identity is not AccessIdentity { Person: { } person }) throw new SessionEndedException();
        var access = await resolver.ResolveAsync(person) ?? throw new SessionEndedException();
        // A page can stay open for days, and is only connected to a sign-in when it opens
        return access.ExpiresUtc > time.GetUtcNow() ? access : throw new SessionEndedException();
    }
}

public sealed class SessionEndedException() : Exception("Your session has ended.");
