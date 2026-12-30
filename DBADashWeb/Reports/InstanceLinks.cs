using DBADash;
using DBADash.Messaging;
using DBADash.QueryPlan.Live;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using System.Data;

namespace DBADashWeb.Reports;

/// <summary>A link that does something on the row's instance, so it is only there for rows it can be done for</summary>
public abstract class InstanceActionLink : LinkColumnInfo
{
    /// <summary>The columns it needs</summary>
    public abstract IReadOnlyList<string> Columns { get; }

    /// <param name="row">With its dates still in UTC</param>
    /// <param name="instance">The row's</param>
    public abstract bool IsFor(DataRow row, InstanceRow instance);

    /// <summary>What it says for a row, or null for the name of the column</summary>
    public virtual string? LinkText(DataRow row) => null;
}

/// <summary>Opens the plan of a query while it runs, with what it has done so far</summary>
public sealed class LivePlanLink : InstanceActionLink
{
    public override IReadOnlyList<string> Columns { get; } = ["InstanceID", "session_id", "start_time_utc"];

    /// <summary>A sleeping session has no query</summary>
    public override bool IsFor(DataRow row, InstanceRow instance) => instance.CanRead && row["start_time_utc"] is DateTime;
}

/// <summary>Runs the collection that the row is about</summary>
public sealed class CollectLink : InstanceActionLink
{
    public override IReadOnlyList<string> Columns { get; } = ["InstanceID", "Reference"];

    public override bool IsFor(DataRow row, InstanceRow instance) => instance.CanCollect && row["Reference"] is string collection && InstanceMessenger.CanCollect(collection);
}

/// <summary>What the instances are asked for besides reports</summary>
public static class InstanceReads
{
    private const int TimeoutSeconds = 60;

    public static async Task<DataTable> ReadTableAsync(this InstanceMessenger messenger, int instanceID, string? database, Func<MessageTarget, MessageBase> create, CancellationToken token)
    {
        var data = await messenger.ReadAsync(instanceID, database, create, token);
        return data.Tables.Count > 0 ? data.Tables[0] : throw new MessageException("The DBA Dash service returned nothing.");
    }

    /// <summary>The plan of a query that is running, with its counters so far</summary>
    /// <param name="startTimeUtc">When the query started, so that it isn't the plan of another one that the session has run since</param>
    public static async Task<string?> GetLivePlanAsync(this InstanceMessenger messenger, int instanceID, int sessionID, DateTime startTimeUtc, CancellationToken token)
    {
        var plan = await messenger.ReadTableAsync(instanceID, null, target => new LivePlanMessage { ConnectionID = target.ConnectionID, SessionID = sessionID, StartTimeUtc = startTimeUtc, SnapshotUtcOffset = target.UtcOffsetMinutes, Lifetime = TimeoutSeconds }, token);
        if (plan.Rows.Count == 0) return null;
        var row = plan.Rows[0];
        if (row["query_plan"] is not string { Length: > 0 } xml) return Text(row, "unavailable_reason") is { } reason ? throw new MessageException(reason) : null;
        return PlanLiveStatementText.Apply(PlanLiveMark.Apply(xml), Text(row, "statement_text")!);
    }

    public static async Task<string?> GetQueryStorePlanAsync(this InstanceMessenger messenger, int instanceID, string database, long planID, CancellationToken token)
    {
        var plan = await messenger.ReadTableAsync(instanceID, database, target => new PlanCollectionMessage { ConnectionID = target.ConnectionID, DatabaseName = target.DatabaseName, PlanID = planID, Lifetime = TimeoutSeconds }, token);
        return plan.Rows.Count == 0 ? null : plan.Rows[0]["query_plan"] as string;
    }

    /// <summary>The definition of an object as it is now, or null if there is no such object</summary>
    public static async Task<string?> GetDefinitionAsync(this InstanceMessenger messenger, int instanceID, string database, string schema, string name, CancellationToken token)
    {
        var script = await messenger.ReadTableAsync(instanceID, database, target => new ObjectScriptMessage { ConnectionID = target.ConnectionID, DatabaseName = target.DatabaseName, SchemaName = schema, ObjectName = name, Lifetime = TimeoutSeconds }, token);
        return script.Rows.Count == 0 ? null : script.Rows[0]["DDL"] as string;
    }

    /// <summary>What a wait resource is, such as the index that a key is in.  Null if the instance's version needs a script to be run to find that</summary>
    public static async Task<DataTable?> DecipherWaitResourceAsync(this InstanceMessenger messenger, int instanceID, string waitResource, CancellationToken token)
    {
        var found = await messenger.ReadTableAsync(instanceID, null, target => new DecipherWaitResourceMessage { ConnectionID = target.ConnectionID, WaitResource = waitResource, Lifetime = TimeoutSeconds }, token);
        return found.Columns.Contains("RequiresScript") && found.Rows.Count > 0 && Convert.ToBoolean(found.Rows[0]["RequiresScript"]) ? null : found;
    }

    private static string? Text(DataRow row, string column) => row.Table.Columns.Contains(column) && row[column] is string { Length: > 0 } text ? text : null;
}
