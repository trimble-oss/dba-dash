using Microsoft.Data.SqlClient;

namespace DBADashWeb.Data;

/// <summary>
/// Opens connections to the repository as a database user.  The app's own login needs no access to any data: only to connect, and
/// the WebApp role, which has IMPERSONATE on the users that people's queries run as.  SQL Server then applies the roles of the person's database user to everything they do.
/// </summary>
public sealed class RepositoryConnections
{
    private readonly string connectionString;

    public RepositoryConnections(IConfiguration configuration, ILogger<RepositoryConnections> logger)
    {
        var configured = configuration.GetConnectionString("Repository");
        if (string.IsNullOrWhiteSpace(configured)) throw new InvalidOperationException("ConnectionStrings:Repository is needed.  Run DBADashWeb.exe --setup to set up the web app.");
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(configured);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            // The exception isn't kept, as its message can have part of the connection string in it
            throw new InvalidOperationException("ConnectionStrings:Repository isn't a valid connection string.  If it is encrypted, it has to be encrypted on this computer.");
        }
        if (string.IsNullOrWhiteSpace(builder.InitialCatalog)) throw new InvalidOperationException("ConnectionStrings:Repository needs the name of the repository database.");
        builder.ApplicationName = "DBA Dash Web";
        builder.PersistSecurityInfo = false;
        // One command at a time, so nothing can be running when the connection stops being the user's
        builder.MultipleActiveResultSets = false;
        connectionString = builder.ConnectionString;
        DatabaseName = builder.InitialCatalog;
        if (builder.TrustServerCertificate) logger.LogWarning("The repository connection trusts any server certificate, so it can't tell whether it is connected to the right server");
    }

    public string DatabaseName { get; }

    /// <summary>A connection as the app's own login, which can only use the Web schema.  Nothing about an instance comes from it.</summary>
    public async Task<SqlConnection> OpenAsAppAsync(CancellationToken token)
    {
        var connection = new SqlConnection(connectionString);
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

    public async Task<RepositoryConnection> OpenAsync(string databaseUser, CancellationToken token)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(token);
            // In the batch itself, as EXECUTE AS ends with the batch when it is run with parameters.  The name is from the app's settings.
            // The cookie stops anything run on the connection from going back to the app's own login.
            await using var command = connection.CreateCommand();
            command.CommandText = $"DECLARE @Cookie VARBINARY(8000); EXECUTE AS USER = N'{databaseUser.Replace("'", "''")}' WITH COOKIE INTO @Cookie; SELECT @Cookie, USER_NAME();";
            byte[] cookie;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) throw new InvalidOperationException("The database user wasn't set.");
                cookie = (byte[])reader[0];
                if (!string.Equals(reader.GetString(1), databaseUser, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The database user wasn't set.");
            }
            return new RepositoryConnection(connection, cookie);
        }
        catch
        {
            Discard(connection);
            throw;
        }
    }

    /// <summary>Closes a connection for good, rather than returning it to the pool with a user it might still have.</summary>
    internal static void Discard(SqlConnection connection)
    {
        SqlConnection.ClearPool(connection);
        connection.Dispose();
    }
}

/// <summary>A connection that is a database user until it is disposed.</summary>
public sealed class RepositoryConnection(SqlConnection connection, byte[] cookie) : IAsyncDisposable
{
    public SqlConnection Connection => connection;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"REVERT WITH COOKIE = 0x{Convert.ToHexString(cookie)};";
            await command.ExecuteNonQueryAsync();
            await connection.DisposeAsync();
        }
        catch
        {
            // The connection can be closed by a failed query.  Otherwise it could still be the user's, so either way it isn't used again.
            RepositoryConnections.Discard(connection);
        }
    }
}
