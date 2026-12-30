using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace DBADashWeb.Data;

/// <summary>
/// Checks the database users in the access profiles when the app starts, so a mistake is in the log before anyone meets it.  The app still
/// starts, as the repository might only be unavailable for now, and a user that can't be used gives no access.
/// </summary>
public sealed class StartupChecks(RepositoryConnections connections, AccessList list, IOptions<AccessOptions> access, VersionCheck version, ILogger<StartupChecks> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await version.GetAsync(); // Logs a difference
        IReadOnlyList<AccessProfile> profiles;
        try
        {
            profiles = (await list.GetAsync()).Profiles;
            if (profiles.Count == 0) logger.LogInformation("There are no access profiles yet, so only administrators have access.  They can give others access in the app");
        }
        catch (AccessUnavailableException)
        {
            profiles = []; // In the log already
        }
        foreach (var user in profiles.Select(p => p.DatabaseUser).Append(access.Value.Administrators.DatabaseUser).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await using var open = await connections.OpenAsync(user, stoppingToken);
                // ORIGINAL_LOGIN() is the app's own login, whoever the connection is now
                await using var command = new SqlCommand("SELECT ISNULL(IS_ROLEMEMBER('db_owner'),0), ISNULL(IS_SRVROLEMEMBER('sysadmin',ORIGINAL_LOGIN()),0)", open.Connection);
                await using var reader = await command.ExecuteReaderAsync(stoppingToken);
                await reader.ReadAsync(stoppingToken);
                if (reader.GetInt32(0) == 1) logger.LogWarning("Database user {DatabaseUser} is in db_owner.  Use the App or AppReadOnly role instead", user);
                if (reader.GetInt32(1) == 1) logger.LogWarning("The web app's own login is in sysadmin.  It only needs to connect, and the WebApp role in the repository");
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
