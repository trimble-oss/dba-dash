using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Reports;

/// <summary>Something that would be changed on an instance, for the person to confirm</summary>
/// <param name="Subject">What it is done to, so that nothing else is done to it at the same time</param>
/// <param name="Title">The question to ask</param>
/// <param name="Button">What does it</param>
/// <param name="Doing">What to say while it is being done</param>
/// <param name="Done">What to say in place of the link once it has been, until the report is loaded again</param>
/// <param name="Effect">What it means for the instance</param>
/// <param name="Details">What it will be done to</param>
/// <param name="ApplyAsync">Does it, with the step or the notes if it asks for them, and returns what to tell the person</param>
public sealed record InstanceChange(int InstanceID, string Instance, string Subject, string Title, string Button, string Doing, string Done, string Effect, IReadOnlyList<(string Name, string Value)> Details, Func<InstanceMessenger, string?, Task<string>> ApplyAsync)
{
    /// <summary>The steps to choose where to start from, for a job</summary>
    public Func<Repository, CancellationToken, Task<IReadOnlyList<string>>>? LoadSteps { get; init; }

    /// <summary>Whether to ask for notes to go in the log</summary>
    public bool HasNotes { get; init; }
}

/// <summary>A link that changes something on the row's instance, once the person has confirmed it</summary>
public abstract class ChangeLink : InstanceActionLink
{
    /// <param name="toUtc">Gets a date in the row as it was before it was changed to the person's time zone</param>
    public abstract InstanceChange Create(DataRow row, InstanceRow instance, Func<string, DateTime?> toUtc);

    protected static string? Text(DataRow row, string column) => row.Table.Columns.Contains(column) && Convert.ToString(row[column], CultureInfo.InvariantCulture) is { Length: > 0 } text ? text : null;

    protected static IReadOnlyList<(string, string)> Details(params (string Name, string? Value)[] details) => details.Where(d => d.Value != null).Select(d => (d.Name, d.Value!)).ToList();
}

/// <summary>Ends a session that was running in the last few minutes</summary>
public sealed class KillSessionLink : ChangeLink
{
    public override IReadOnlyList<string> Columns { get; } = ["InstanceID", "session_id", "SnapshotDateUTC", "login_name", "start_time_utc", "last_request_start_time_utc"];

    public override bool IsFor(DataRow row, InstanceRow instance) => instance.CanKillSessions && SessionID(row) > InstanceMessenger.LastSystemSession && Text(row, "login_name") != null
        && (row["start_time_utc"] is DateTime || row["last_request_start_time_utc"] is DateTime) && row["SnapshotDateUTC"] is DateTime snapshot && DateTime.UtcNow - snapshot <= InstanceMessenger.KillWithin;

    public override InstanceChange Create(DataRow row, InstanceRow instance, Func<string, DateTime?> toUtc)
    {
        var (session, snapshot) = (SessionID(row), toUtc("SnapshotDateUTC")!.Value);
        return new InstanceChange(instance.InstanceID, instance.DisplayName, $"Session {session}", $"Kill session {session}?", "Kill session", $"Killing session {session}", "Killed",
            "This ends the session and rolls back any open transaction. It can't be undone, and a large transaction can take a long time to roll back.",
            Details(("Login", Text(row, "login_name")), ("Host", Text(row, "host_name")), ("Program", Text(row, "program_name")), ("Database", Text(row, "database_name")), ("Text", Text(row, "text") ?? Text(row, "command"))),
            (messenger, _) => messenger.KillSessionAsync(instance.InstanceID, snapshot, session));
    }

    private static int SessionID(DataRow row) => row["session_id"] is DBNull ? 0 : Convert.ToInt32(row["session_id"], CultureInfo.InvariantCulture);
}

/// <summary>Starts a SQL Server Agent job, or stops it</summary>
public sealed class RunJobLink(string nameColumn, bool start) : ChangeLink
{
    public override IReadOnlyList<string> Columns { get; } = ["InstanceID", "job_id", nameColumn];

    public override bool IsFor(DataRow row, InstanceRow instance) => instance.CanRunJobs && row["job_id"] is Guid;

    public override InstanceChange Create(DataRow row, InstanceRow instance, Func<string, DateTime?> toUtc)
    {
        var (id, name) = ((Guid)row["job_id"], Text(row, nameColumn) ?? string.Empty);
        return new InstanceChange(instance.InstanceID, instance.DisplayName, $"Job {id}", $"{(start ? "Start" : "Stop")} job {name}?", start ? "Start job" : "Stop job", $"{(start ? "Starting" : "Stopping")} job {name}", start ? "Started" : "Stopped",
            start ? "The job runs now, as well as on its schedule." : "The step that is running is cancelled, and the steps after it aren't run.",
            Details(("Category", Text(row, "category")), ("Description", Text(row, "description")), ("Status", Text(row, "current_execution_status_description")), ("Current step", Text(row, "current_execution_step")), ("Running time", Text(row, "RunningTime"))),
            (messenger, step) => messenger.RunJobAsync(instance.InstanceID, id, start, step))
        {
            LoadSteps = start ? async (repository, token) => (await repository.GetJobAsync(instance.InstanceID, id, token))?.Steps.Select(s => s.Name).ToList() ?? [] : null
        };
    }
}

/// <summary>Forces a plan in Query Store, or stops forcing it if it is</summary>
public sealed class ForcePlanLink : ChangeLink
{
    public override IReadOnlyList<string> Columns { get; } = ["DB", "query_id", "plan_id", "plan_forcing_type_desc"];

    public override bool IsFor(DataRow row, InstanceRow instance) => instance.CanForcePlans && row["DB"] is string && row["query_id"] is long && row["plan_id"] is long;

    public override string LinkText(DataRow row) => IsForced(row) ? "Unforce" : "Force";

    public override InstanceChange Create(DataRow row, InstanceRow instance, Func<string, DateTime?> toUtc)
    {
        var force = !IsForced(row);
        var plan = new StoredPlan(instance.InstanceID, (string)row["DB"], (long)row["query_id"], (long)row["plan_id"], Text(row, "object_name"), Text(row, "query_sql_text"), Hash("query_hash"), Hash("query_plan_hash"));
        return new InstanceChange(instance.InstanceID, instance.DisplayName, $"Plan {plan.PlanID} in {plan.Database}", $"{(force ? "Force" : "Unforce")} plan {plan.PlanID} for query {plan.QueryID}?", force ? "Force plan" : "Unforce plan", $"{(force ? "Forcing" : "Unforcing")} plan {plan.PlanID}", force ? "Forced" : "Unforced",
            force ? "SQL Server uses this plan each time it runs the query, until it is unforced, even if another plan would be better." : "SQL Server chooses the plan for the query again, which can be a different one.",
            Details(("Database", plan.Database), ("Object", plan.ObjectName), ("Text", plan.QueryText)),
            (messenger, notes) => messenger.ForcePlanAsync(plan, force, notes)) { HasNotes = true };

        byte[]? Hash(string column) => row.Table.Columns.Contains(column) ? ReportParameters.Bytes(row[column]) : null;
    }

    private static bool IsForced(DataRow row) => row["plan_forcing_type_desc"] is string type && type != "NONE";
}
