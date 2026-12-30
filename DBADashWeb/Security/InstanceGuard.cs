using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Security;

/// <summary>
/// Checks a stored procedure call by someone who can only see some instances.  Procedures don't know who can see what, and most return every
/// instance when they aren't given one, so a call is refused unless it names instances and all of them can be seen.  Anything that can't be
/// checked is refused too: a new report is unavailable to these people until it takes an instance, rather than open to them.
/// </summary>
public static class InstanceGuard
{
    /// <summary>Procedures with nothing about an instance in what they return.</summary>
    private static readonly HashSet<string> NoInstanceData = new(StringComparer.OrdinalIgnoreCase) { "DBADash.User_Get", "DBADash.User_Upd" };

    private static readonly HashSet<string> NameParameters = new(StringComparer.OrdinalIgnoreCase)
        { "Instance", "InstanceName", "InstanceDisplayName", "InstanceGroupName", "ConnectionID", "InstanceNames", "Instances" };

    /// <summary>
    /// IDs (and a name that databases of a server share) that only narrow what a procedure returns for an instance, as it needs the instance (or database) too.  Each has been checked in the
    /// procedure.  TableIndexes_Get adds up the use of an index on all of an availability group's replicas, so its totals can include a replica
    /// that can't be seen, but it doesn't say so or name it.
    /// </summary>
    private static readonly HashSet<string> NarrowedByInstance = new(StringComparer.OrdinalIgnoreCase)
    {
        "dbo.JobHistory_Get@JobID", "dbo.JobHistory_Get@StepID", "dbo.JobHistory_Get@instance_id",
        "dbo.JobSteps_Get@JobID", "dbo.JobExecution_Get@job_id", "dbo.JobExecution_Get@instance_id",
        "dbo.ElasticJobHistory_Get@JobID", "dbo.ElasticJobHistory_Get@StepID", "dbo.ElasticJobHistory_Get@job_execution_id",
        "dbo.ElasticJobSteps_Get@JobID",
        "dbo.DBOptionsDetail_Get@InstanceGroupName", "dbo.TableIndexes_Get@object_id", "dbo.PerformanceCounter_Get@CounterID", "dbo.RunningQueries_Get@SessionID", "dbo.RunningQueriesSessionLatestSnapshot_Get@session_id", "dbo.SessionWaits_Get@SessionID", "dbo.DBFileSnapshot_Get@DataSpaceID",
        "dbo.SlowQueriesSummary_Get@SessionID", "dbo.SlowQueriesSummary_Get@ExcludeSessionID", "dbo.SlowQueriesDetail_Get@SessionID", "dbo.SlowQueriesDetail_Get@ExcludeSessionID",
        "dbo.QueryStats_Get@StatementID", "dbo.QueryStats_Get@MissingIndexID", "dbo.QueryStats_Get@PlanIndexID"
    };

    /// <summary>IDs in the repository that belong to one instance, which can be looked up</summary>
    public static readonly IReadOnlySet<string> OwnedIDs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DatabaseID", "DriveID", "FileID", "ObjectID" };

    /// <param name="owner">The instance that something in <see cref="OwnedIDs"/> belongs to, or null if there is no such thing</param>
    /// <param name="otherNames">Names used by instances outside the scope</param>
    public static async Task CheckAsync(InstanceScope scope, string procedure, IEnumerable<SqlParameter> parameters, Func<string, long, Task<int?>> owner, Func<Task<ISet<string>>> otherNames)
    {
        if (!scope.IsRestricted || NoInstanceData.Contains(procedure)) return;

        procedure = procedure.Replace("[", string.Empty).Replace("]", string.Empty);
        var named = false;
        foreach (var parameter in parameters)
        {
            var name = parameter.ParameterName.TrimStart('@');
            var plain = name.Replace("_", string.Empty);
            if (NameParameters.Contains(plain))
            {
                if (parameter.Value is not string text || string.IsNullOrWhiteSpace(text) || NarrowedByInstance.Contains($"{procedure}@{name}")) continue; // Not what the call is limited by
                if (!scope.IncludesName(text, await otherNames())) throw Refused();
                named = true;
            }
            else if (name.Equals("instance_id", StringComparison.OrdinalIgnoreCase))
            {
                // SQL Server Agent's ID for a run of a job, which isn't an instance
                if (!IsNull(parameter.Value) && !NarrowedByInstance.Contains($"{procedure}@{name}")) throw NotChecked(procedure, name);
            }
            else if (plain.EndsWith("InstanceID", StringComparison.OrdinalIgnoreCase) || plain.EndsWith("InstanceIDs", StringComparison.OrdinalIgnoreCase))
            {
                // Reports have this as well as a list, to open one of them.  It doesn't count as saying which instances the call is for.
                if (name.Equals("InstanceID", StringComparison.OrdinalIgnoreCase) && IsNull(parameter.Value)) continue;
                var ids = IDs(parameter.Value) ?? throw NotChecked(procedure, name);
                if (ids.Count == 0 || !ids.All(scope.Includes)) throw Refused();
                named = true;
            }
            else if (OwnedIDs.Contains(name))
            {
                if (IsNull(parameter.Value)) continue;
                if (parameter.Value is not (int or long or short)) throw NotChecked(procedure, name);
                var id = Convert.ToInt64(parameter.Value, CultureInfo.InvariantCulture);
                if (id <= 0) continue; // All of the instance's databases
                if (await owner(name, id) is not { } instanceID || !scope.Includes(instanceID)) throw Refused();
                named = true;
            }
            else if ((plain.EndsWith("ID", StringComparison.OrdinalIgnoreCase) || plain.EndsWith("IDs", StringComparison.OrdinalIgnoreCase)) && !IsNull(parameter.Value)
                && !NarrowedByInstance.Contains($"{procedure}@{name}"))
            {
                // A job, an object, a tag...: it could belong to any instance
                throw NotChecked(procedure, name);
            }
        }
        if (!named) throw new InstanceAccessException($"{procedure} isn't available with your access, because it doesn't say which instances it is for.");
    }

    private static InstanceAccessException Refused() => new("You don't have access to this instance.");

    private static InstanceAccessException NotChecked(string procedure, string parameter) =>
        new($"{procedure} isn't available with your access, because {parameter} can't be checked against the instances you can see.");

    private static bool IsNull(object? value) => value is null or DBNull;

    /// <summary>The IDs in a parameter's value, or null if they can't be read</summary>
    private static List<int>? IDs(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case int or short or long or byte:
                return Convert.ToInt64(value, CultureInfo.InvariantCulture) is >= int.MinValue and <= int.MaxValue and var id ? [(int)id] : null;
            case DataTable { Columns.Count: 1 } table:
                return table.Rows.Cast<DataRow>().Select(r => r[0]).All(v => v is int) ? table.Rows.Cast<DataRow>().Select(r => (int)r[0]).ToList() : null;
            case string text:
                var ids = new List<int>();
                foreach (var part in text.Split(','))
                {
                    if (!int.TryParse(part, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var parsed)) return null;
                    ids.Add(parsed);
                }
                return ids;
            default:
                return null;
        }
    }
}
