using DBADashWeb.Security;
using Microsoft.Data.SqlClient;

namespace DBADashWeb.Setup;

/// <summary>What setup has been told so far, starting from the settings there are</summary>
public sealed class SetupAnswers
{
    public const string ServiceName = "DBADashWeb";
    /// <summary>An account that Windows makes for the service, without a password.  It is the computer's account on the network.</summary>
    public const string OwnAccount = @"NT SERVICE\" + ServiceName;

    public string Server { get; set; } = string.Empty;
    public string Database { get; set; } = "DBADashDB";
    public bool IsSqlLogin { get; set; }
    public string SqlUser { get; set; } = string.Empty;
    /// <summary>Blank to keep the one there is, as it isn't shown</summary>
    public string SqlPassword { get; set; } = string.Empty;
    public bool TrustServerCertificate { get; set; }

    public string Address { get; set; } = Hosting.DefaultAddress;
    /// <summary>As in the settings: the name a certificate is for, a thumbprint, or blank for a self-signed one</summary>
    public string Certificate { get; set; } = string.Empty;

    /// <summary>Where a self-signed certificate is kept</summary>
    public string CertificateFolder { get; private set; } = Hosting.CertificateFolder(null);
    /// <summary>Whether the settings have endpoints of their own, which are used instead of the port in the address</summary>
    public bool HasEndpoints { get; private set; }

    public bool IsWindows { get; set; } = true;
    public bool KerberosOnly { get; set; }
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    /// <summary>Blank to keep the one there is, as it isn't shown</summary>
    public string ClientSecret { get; set; } = string.Empty;
    public string ExtraScopes { get; set; } = string.Empty;

    public List<AccessMember> Administrators { get; set; } = [];
    /// <summary>People to give read access to every instance straight away</summary>
    public List<AccessMember> FirstAccess { get; set; } = [];

    public string ServiceAccount { get; set; } = OwnAccount;
    public bool OpenFirewall { get; set; } = true;

    /// <summary>What was in the settings, with anything setup doesn't ask about</summary>
    private SqlConnectionStringBuilder existing = new();

    public bool HasPassword => existing.Password.Length > 0;
    public bool HasClientSecret { get; private set; }

    public static SetupAnswers From(IConfiguration settings)
    {
        var answers = new SetupAnswers();
        try
        {
            answers.existing = new SqlConnectionStringBuilder(settings.GetConnectionString("Repository") ?? string.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            // Asked for again, as it can't be read
        }
        var connection = answers.existing;
        answers.Server = connection.DataSource;
        if (connection.InitialCatalog.Length > 0) answers.Database = connection.InitialCatalog;
        answers.IsSqlLogin = connection.UserID.Length > 0;
        answers.SqlUser = connection.UserID;
        answers.TrustServerCertificate = connection.TrustServerCertificate;

        if (settings["Address"] is { Length: > 0 } address) answers.Address = address;
        answers.Certificate = settings["Certificate"] ?? string.Empty;
        answers.CertificateFolder = Hosting.CertificateFolder(settings["CertificateFolder"]);
        answers.HasEndpoints = settings.GetSection("Kestrel:Endpoints").GetChildren().Any();

        var signIn = settings.GetSection(SignInOptions.Section).Get<SignInOptions>() ?? new SignInOptions();
        answers.IsWindows = !signIn.IsOidc;
        answers.KerberosOnly = signIn.KerberosOnly;
        answers.Authority = signIn.OpenIdConnect.Authority;
        answers.ClientId = signIn.OpenIdConnect.ClientId;
        answers.ExtraScopes = signIn.OpenIdConnect.ExtraScopes;
        answers.HasClientSecret = signIn.OpenIdConnect.ClientSecret.Length > 0;

        var administrators = settings.GetSection(AccessOptions.Section).Get<AccessOptions>()?.Administrators ?? new AccessAdministrators();
        answers.Administrators = administrators.Groups.Select(g => new AccessMember(g, g, true)).Concat(administrators.Users.Select(u => new AccessMember(u, u, false))).ToList();
        return answers;
    }

    public string ConnectionString()
    {
        var builder = new SqlConnectionStringBuilder(existing.ConnectionString) { DataSource = Server.Trim(), InitialCatalog = Database.Trim(), TrustServerCertificate = TrustServerCertificate };
        if (IsSqlLogin)
        {
            // A password that was kept is only for the login it was for
            var password = SqlPassword.Length > 0 ? SqlPassword : string.Equals(existing.UserID, SqlUser.Trim(), StringComparison.Ordinal) ? existing.Password : string.Empty;
            builder.IntegratedSecurity = false;
            builder.UserID = SqlUser.Trim();
            builder.Password = password;
        }
        else
        {
            builder.Remove("User ID");
            builder.Remove("Password");
            builder.IntegratedSecurity = true;
        }
        return builder.ConnectionString;
    }

    public string? RepositoryProblem() =>
        string.IsNullOrWhiteSpace(Server) ? "Enter the SQL Server that has the repository."
        : string.IsNullOrWhiteSpace(Database) ? "Enter the name of the repository database."
        : IsSqlLogin && string.IsNullOrWhiteSpace(SqlUser) ? "Enter the SQL login."
        : IsSqlLogin && new SqlConnectionStringBuilder(ConnectionString()).Password.Length == 0 ? "Enter the password."
        : null;

    public string? AddressProblem()
    {
        try
        {
            Hosting.ReadAddress(Address);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public string? SignInProblem() => new SignInOptionsValidator().Validate(null, new SignInOptions
    {
        Mode = IsWindows ? SignInOptions.Windows : SignInOptions.Oidc,
        OpenIdConnect = { Authority = Authority.Trim(), ClientId = ClientId.Trim(), UserNameClaim = "preferred_username", ExtraScopes = ExtraScopes }
    }) is { Failed: true, Failures: var failures } ? string.Join("  ", failures) : null;

    public string? AdministratorsProblem() =>
        Administrators.Count == 0 ? "Add at least one group or user.  They give everyone else access." : null;

    public string? ServiceAccountProblem() => ServiceAccount.Split('\\') is [{ Length: > 0 }, { Length: > 0 }] ? null : "Enter the service account as DOMAIN\\Name$.";
}
