using DBADash;
using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace DBADashWeb.Setup;

/// <summary>What a connection to the repository found</summary>
/// <param name="MachineName">The computer SQL Server is on, or null if it doesn't say</param>
/// <param name="IsReady">Whether the repository has what the web app needs</param>
/// <param name="UserName">Who the connection is in the repository</param>
/// <param name="IsOwner">Whether that is an owner of the database, or an administrator of the server</param>
/// <param name="CanUseWeb">Whether that is in the WebApp role</param>
/// <param name="Version">Null if the connection can't read it</param>
public sealed record RepositoryInfo(string? MachineName, bool IsReady, string UserName, bool IsOwner, bool CanUseWeb, RepositoryVersion? Version = null)
{
    /// <summary>What to say if the web app is a different version, or null</summary>
    public VersionNotice? VersionProblem => VersionNotice.For(Version, VersionNotice.App, true);

    public const string NotReady = "The repository is from a version of DBA Dash without the web app.  Update it first with the service configuration tool, then try again.";
}

/// <summary>Connects to the repository as whoever runs setup, or with the SQL login they give the web app</summary>
public static class SetupRepository
{
    public static async Task<RepositoryInfo> TestAsync(string connectionString, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(connectionString, token);
        await using var command = new SqlCommand("""
            SELECT CAST(SERVERPROPERTY('MachineName') AS NVARCHAR(128)),
                CAST(CASE WHEN DATABASE_PRINCIPAL_ID('WebApp') IS NULL THEN 0 ELSE 1 END AS BIT),
                USER_NAME(),
                CAST(CASE WHEN IS_ROLEMEMBER('db_owner') = 1 OR IS_SRVROLEMEMBER('sysadmin') = 1 THEN 1 ELSE 0 END AS BIT),
                CAST(ISNULL(IS_ROLEMEMBER('WebApp'),0) AS BIT)
            """, connection);
        RepositoryInfo info;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token);
            info = new RepositoryInfo(await reader.IsDBNullAsync(0, token) ? null : reader.GetString(0), reader.GetBoolean(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4));
        }
        return info.IsReady ? info with { Version = await VersionAsync(connection, token) } : info;
    }

    /// <summary>The last thing done on a connection, as it can stop being the login's own</summary>
    private static async Task<RepositoryVersion?> VersionAsync(SqlConnection connection, CancellationToken token)
    {
        try
        {
            // The web app's login can't read it, but the users it runs queries as can
            await using var command = new SqlCommand($"IF HAS_PERMS_BY_NAME('{PermissionLevel.Lowest}','USER','IMPERSONATE') = 1 EXECUTE AS USER = '{PermissionLevel.Lowest}'", connection);
            await command.ExecuteNonQueryAsync(token);
            var (version, isUpgrading) = await Task.Run(() => DBValidations.GetDBVersion(connection), token);
            return new RepositoryVersion(version, isUpgrading);
        }
        catch (SqlException)
        {
            return null; // Whoever runs setup might only be able to connect.  The web app checks for itself as well.
        }
    }

    /// <summary>
    /// The Windows login the web app's service has on SQL Server.  An account that is only on this computer is the computer's own account to another one.
    /// </summary>
    /// <param name="computerAccount">DOMAIN\COMPUTER$, or null when this computer isn't in a domain</param>
    /// <returns>Null if the service can't sign in there with Windows</returns>
    public static string? LoginFor(string serviceAccount, bool isThisComputer, string? computerAccount) =>
        !serviceAccount.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase) || isThisComputer ? serviceAccount : computerAccount;

    /// <param name="machineName">What SQL Server said, if it could be asked</param>
    public static bool IsThisComputer(string dataSource, string? machineName)
    {
        if (machineName != null) return string.Equals(machineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        var host = dataSource.Trim();
        if (host.IndexOf(':') is var protocol and > 0) host = host[(protocol + 1)..];
        host = host.Split('\\', ',')[0].Trim();
        return host is "." or "(local)" || host.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || string.Equals(host.Split('.')[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What gives the web app's login its access.  Shown to people as well as run, so it can be given to whoever looks after the server.</summary>
    public static string GrantToWindowsLogin(string database, string login) => $"""
        USE [master];
        IF SUSER_ID(N'{Text(login)}') IS NULL CREATE LOGIN {Name(login)} FROM WINDOWS;
        USE {Name(database)};
        DECLARE @User SYSNAME = (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(N'{Text(login)}'));
        IF @User IS NULL
        BEGIN
            CREATE USER {Name(login)} FOR LOGIN {Name(login)};
            SET @User = N'{Text(login)}';
        END
        IF @User <> N'dbo'
        BEGIN
            DECLARE @SQL NVARCHAR(400) = N'ALTER ROLE WebApp ADD MEMBER ' + QUOTENAME(@User);
            EXEC (@SQL);
        END
        """;

    /// <summary>For a login that is a user in the repository already.  Without USE, which Azure SQL Database doesn't have.</summary>
    public static string GrantToUser(string userName) => $"ALTER ROLE WebApp ADD MEMBER {Name(userName)};";

    public static async Task RunAsync(string connectionString, string sql, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(connectionString, token);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Whether a login has the WebApp role</summary>
    public static async Task<bool> HasRoleAsync(string connectionString, string login, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(connectionString, token);
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM sys.database_role_members RM
            JOIN sys.database_principals U ON U.principal_id = RM.member_principal_id
            WHERE U.sid = SUSER_SID(@Login)
            AND RM.role_principal_id = DATABASE_PRINCIPAL_ID('WebApp')
            """, connection);
        command.Parameters.AddWithValue("@Login", login);
        return (int)(await command.ExecuteScalarAsync(token))! > 0;
    }

    /// <summary>Gives some people read access to every instance, unless access has been set up already</summary>
    /// <returns>False if it was</returns>
    public static async Task<bool> AddFirstAccessAsync(string connectionString, IReadOnlyList<AccessMember> members, string changedBy, CancellationToken token = default)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:Repository", connectionString)]).Build();
        var store = new AccessStore(new RepositoryConnections(settings, NullLogger<RepositoryConnections>.Instance));
        var current = await store.GetAsync(token);
        if (current.VersionID > 0) return false;
        var profile = new AccessProfile { Name = "Everyone", Members = [.. members], DatabaseUser = PermissionLevel.Lowest, AllInstances = true };
        await store.SaveAsync([profile], $"Added {profile.Name} in setup: {string.Join(", ", members.Select(m => m.Name))}; {PermissionLevel.For(profile.DatabaseUser).Name}; all instances", changedBy, 0, token);
        return true;
    }

    /// <summary>What to do about a connection that failed</summary>
    public static string Explain(SqlException exception) => Explain(exception.Number, exception.Errors.Count > 0 ? exception.Errors[0].Message : exception.Message); // Others say the same again

    private static string Explain(int number, string message) => number switch
    {
        18456 or 18452 => "SQL Server refused the sign-in.  " + message,
        4060 => "SQL Server doesn't have this database, or you can't open it.  " + message,
        -2146893019 => "SQL Server's certificate isn't from an authority that this computer trusts.  The safest is to give it one that is.  Otherwise choose to trust it below.",
        229 or 230 or 15247 or 15151 => "You don't have permission to do this in SQL Server.  " + message,
        _ => message
    };

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken token)
    {
        // Not kept open, as what the login can do might be about to change.  Not tried again by itself either: someone is waiting to be told what is wrong.
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { ApplicationName = "DBA Dash Web Setup", Pooling = false, ConnectRetryCount = 0 }.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static string Name(string name) => $"[{name.Replace("]", "]]")}]";

    private static string Text(string text) => text.Replace("'", "''");
}
