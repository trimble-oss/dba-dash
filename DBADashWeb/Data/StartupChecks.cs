using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace DBADashWeb.Data;

/// <summary>
/// Checks the database users in the access profiles when the app starts, so a mistake is in the log before anyone meets it.  The app still
/// starts, as the repository might only be unavailable for now, and a user that can't be used gives no access.
/// </summary>
public sealed class StartupChecks(RepositoryConnections connections, IOptions<AccessOptions> access, ILogger<StartupChecks> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var user in access.Value.Profiles.Select(p => p.DatabaseUser).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await using var open = await connections.OpenAsync(user, stoppingToken);
                // ORIGINAL_LOGIN() is the app's own login, whoever the connection is now
                await using var command = new SqlCommand("SELECT ISNULL(IS_ROLEMEMBER('db_owner'),0), ISNULL(IS_SRVROLEMEMBER('sysadmin',ORIGINAL_LOGIN()),0)", open.Connection);
                await using var reader = await command.ExecuteReaderAsync(stoppingToken);
                await reader.ReadAsync(stoppingToken);
                if (reader.GetInt32(0) == 1) logger.LogWarning("Database user {DatabaseUser} is in db_owner.  Use the App or AppReadOnly role instead", user);
                if (reader.GetInt32(1) == 1) logger.LogWarning("The web app's own login is in sysadmin.  It only needs to connect, and to impersonate the database users in the access profiles");
                logger.LogInformation("Database user {DatabaseUser} is ready", user);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Database user {DatabaseUser} can't be used.  People whose access profile has it won't see any data", user);
            }
        }
    }
}
