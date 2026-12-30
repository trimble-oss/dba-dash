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

    public OidcOptions OpenIdConnect { get; set; } = new();

    public bool IsWindows => string.Equals(Mode, Windows, StringComparison.OrdinalIgnoreCase);
    public bool IsOidc => string.Equals(Mode, Oidc, StringComparison.OrdinalIgnoreCase);
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string UserNameClaim { get; set; } = string.Empty;

    /// <summary>The claims with the groups someone is in.  groups and roles if none are set.</summary>
    public List<string> GroupClaims { get; set; } = [];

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
            else if (authority.Segments.Any(s => AnyTenant.Contains(s.Trim('/'), StringComparer.OrdinalIgnoreCase)))
            {
                errors.Add("Authentication:OpenIdConnect:Authority must be for your own tenant, not one that accepts sign-ins from any tenant.");
            }
            if (string.IsNullOrWhiteSpace(oidc.ClientId)) errors.Add("Authentication:OpenIdConnect:ClientId is needed.");
            if (string.IsNullOrWhiteSpace(oidc.UserNameClaim)) errors.Add("Authentication:OpenIdConnect:UserNameClaim is needed.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
