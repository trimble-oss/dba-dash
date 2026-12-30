using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Authorization;

namespace DBADashWeb.Data;

/// <summary>The person using this page.  Taken from their sign-in, so nothing on the page can say it is someone else.</summary>
public sealed class UserSession(AuthenticationStateProvider authentication, TimeProvider time)
{
    public async Task<UserAccess> GetAccessAsync()
    {
        var access = AccessResolver.AccessOf((await authentication.GetAuthenticationStateAsync()).User) ?? throw new SessionEndedException();
        // A page can stay open for days, and is only connected to a sign-in when it opens
        return access.ExpiresUtc > time.GetUtcNow() ? access : throw new SessionEndedException();
    }
}

public sealed class SessionEndedException() : Exception("Your session has ended.");
