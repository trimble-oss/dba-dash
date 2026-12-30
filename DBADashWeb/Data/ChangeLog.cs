using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace DBADashWeb.Data;

/// <summary>What is logged in the repository about a change to an instance, in the same tables as the Windows app's</summary>
/// <param name="Table">dbo.{Table}_Add logs it before it is asked for, and dbo.{Table}_Upd logs how it went</param>
/// <param name="Parameters">What the first one needs, for the name of the person who asked</param>
/// <param name="Done">What to log if it was done</param>
/// <param name="Failed">What to log before the reason if it wasn't</param>
public sealed record ChangeLogEntry(string Table, Func<string, IEnumerable<SqlParameter>> Parameters, string Done, string Failed)
{
    /// <summary>These are shown by the Killed Sessions report</summary>
    public static ChangeLogEntry KillSession(SnapshotSession session) => new("KillSessionLog", user =>
        [new("@InstanceID", session.InstanceID), new("@session_id", session.SessionID), new("@SnapshotDate", SqlDbType.DateTime2) { Value = session.SnapshotDateUtc }, new("@killed_by", user)], "KILLED", string.Empty);

    public static ChangeLogEntry ForcePlan(StoredPlan plan, bool force, string? notes) => new("PlanForcingLog", user =>
        [
            new("@InstanceID", plan.InstanceID), new("@database_name", plan.Database), new("@log_type", force ? "Force" : "Unforce"), new("@user_name", user), new("@query_id", plan.QueryID), new("@plan_id", plan.PlanID),
            new("@object_name", plan.ObjectName ?? string.Empty), new("@query_sql_text", plan.QueryText ?? string.Empty), Hash("@query_hash", plan.QueryHash), Hash("@query_plan_hash", plan.PlanHash), new("@notes", notes ?? string.Empty)
        ], "SUCCEEDED", "FAIL:");

    /// <summary>These are shown by the User Actions report</summary>
    public static ChangeLogEntry RunJob(AgentJob job, bool start, string? step) => new("UserActionLog", user =>
        [
            new("@user_name", user), new("@action_type", start ? "Start Job" : "Stop Job"), Repository.IDs("@InstanceIDs", [job.InstanceID]),
            new("@details", JsonSerializer.Serialize(step == null ? new { job.JobID, JobName = job.Name } : (object)new { job.JobID, JobName = job.Name, Step = step }))
        ], "Succeeded", "Failed: ");

    private static SqlParameter Hash(string name, byte[]? hash) => new(name, SqlDbType.Binary, 8) { Value = hash ?? new byte[8] };
}

/// <summary>
/// Logs changes to the instances, as the database user that the message for the change is sent as.  The procedures' names aren't from anyone's input.
/// </summary>
public sealed class ChangeLog(RepositoryConnections connections, ILogger<ChangeLog> logger)
{
    private const int MaxStatusLength = 200;

    /// <summary>Before the message is sent, so that nothing is done that isn't logged</summary>
    public async Task AddAsync(InstanceAction action, ChangeLogEntry entry, Guid messageID, string userName, CancellationToken token)
    {
        try
        {
            await RunAsync(action, $"dbo.{entry.Table}_Add", messageID, entry.Parameters(userName), token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't log {Action} for {UserName}, so it wasn't done", action.Id, userName);
            throw new MessageException("This couldn't be written to the log in the repository, so it wasn't done.  The details are in the web app's log.");
        }
    }

    /// <summary>It has been done, or not, by now: a problem with this isn't one for the person</summary>
    public async Task UpdateAsync(InstanceAction action, ChangeLogEntry entry, Guid messageID, string? error)
    {
        try
        {
            var status = error == null ? entry.Done : entry.Failed + error;
            await RunAsync(action, $"dbo.{entry.Table}_Upd", messageID, [new("@Status", status.Length > MaxStatusLength ? status[..MaxStatusLength] : status)], CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't log how message {MessageId} went", messageID);
        }
    }

    private async Task RunAsync(InstanceAction action, string procedure, Guid messageID, IEnumerable<SqlParameter> parameters, CancellationToken token)
    {
        await using var open = await connections.OpenAsync(action.DatabaseUser, token);
        await using var command = new SqlCommand(procedure, open.Connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("@MessageGroupID", messageID);
        command.Parameters.AddRange(parameters.ToArray());
        await command.ExecuteNonQueryAsync(token);
    }
}
