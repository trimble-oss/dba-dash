using Microsoft.Extensions.Options;

namespace DBADashWeb.Security;

/// <summary>How people sign in.</summary>
public sealed class SignInOptions
{
    public const string Section = "Authentication";
    public const string Windows = "Windows";
    public const string Oidc = "OpenIdConnect";

    public string Mode { get; set; } = string.Empty;

    /// <summary>How long before access is checked again, however long a page has been open</summary>
    public double SessionHours { get; set; } = 8;

    /// <summary>
    /// With Windows, refuses NTLM.  Someone on the network can pass on an NTLM sign-in to another server as theirs, and nothing ties one to
    /// the HTTPS connection it is sent over here.
    /// </summary>
    public bool KerberosOnly { get; set; }

    public OidcOptions OpenIdConnect { get; set; } = new();

    public bool IsWindows => string.Equals(Mode, Windows, StringComparison.OrdinalIgnoreCase);
    public bool IsOidc => string.Equals(Mode, Oidc, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether access is only for the exact names of groups and users.  Never with Windows, which can't have two that only differ by case</summary>
    public bool IsCaseSensitive => IsOidc && OpenIdConnect.CaseSensitive;
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string UserNameClaim { get; set; } = string.Empty;

    /// <summary>The claims with the groups someone is in.  groups and roles if none are set.</summary>
    public List<string> GroupClaims { get; set; } = [];

    /// <summary>Scopes to ask for as well as openid and profile, separated by spaces.  Okta needs groups to send the groups someone is in.  Others can refuse a scope they don't know.</summary>
    public string ExtraScopes { get; set; } = string.Empty;

    /// <summary>Whether upper and lower case matter in the names of groups and users.  For a provider that can have two that only differ by case</summary>
    public bool CaseSensitive { get; set; }

    public IReadOnlyList<string> ExtraScopeList => ExtraScopes.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IReadOnlyList<string> GroupClaimsOrDefault => GroupClaims.Count > 0 ? GroupClaims : ["groups", "roles"];
}

public sealed class SignInOptionsValidator : IValidateOptions<SignInOptions>
{
    /// <summary>Microsoft Entra authorities that let anyone's tenant sign in, where user names and group names could be anything</summary>
    private static readonly string[] AnyTenant = ["common", "organizations", "consumers"];

    public ValidateOptionsResult Validate(string? name, SignInOptions options)
    {
        var errors = new List<string>();
        if (!options.IsWindows && !options.IsOidc) errors.Add($"Authentication:Mode must be {SignInOptions.Windows} or {SignInOptions.Oidc}.");
        if (options.SessionHours is not (> 0 and <= 24)) errors.Add("Authentication:SessionHours must be more than 0 and no more than 24.");
        if (options.IsOidc)
        {
            var oidc = options.OpenIdConnect;
            if (!Uri.TryCreate(oidc.Authority, UriKind.Absolute, out var authority) || authority.Scheme != Uri.UriSchemeHttps)
            {
                errors.Add("Authentication:OpenIdConnect:Authority must be an https address.");
            }
            // Entra has the tenant first.  Further on it can be the name of something else, such as a realm in Keycloak
            else if (authority.Segments.ElementAtOrDefault(1) is { } tenant && AnyTenant.Contains(tenant.Trim('/'), StringComparer.OrdinalIgnoreCase))
            {
                errors.Add("Authentication:OpenIdConnect:Authority must be for your own tenant, not one that accepts sign-ins from any tenant.");
            }
            if (string.IsNullOrWhiteSpace(oidc.ClientId)) errors.Add("Authentication:OpenIdConnect:ClientId is needed.");
            if (string.IsNullOrWhiteSpace(oidc.UserNameClaim)) errors.Add("Authentication:OpenIdConnect:UserNameClaim is needed.");
            // What the OAuth standard allows in a scope
            if (oidc.ExtraScopeList.Any(s => s.Any(c => c is <= ' ' or > '~' or '"' or '\\'))) errors.Add("Authentication:OpenIdConnect:ExtraScopes must be scope names, separated by spaces.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
