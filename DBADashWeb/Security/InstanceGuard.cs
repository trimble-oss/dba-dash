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

    /// <param name="databaseInstance">The instance a database is on, or null if there is no such database</param>
    /// <param name="otherNames">Names used by instances outside the scope</param>
    public static async Task CheckAsync(InstanceScope scope, string procedure, IEnumerable<SqlParameter> parameters, Func<int, Task<int?>> databaseInstance, Func<Task<ISet<string>>> otherNames)
    {
        if (!scope.IsRestricted || NoInstanceData.Contains(procedure)) return;

        var named = false;
        foreach (var parameter in parameters)
        {
            var name = parameter.ParameterName.TrimStart('@');
            var plain = name.Replace("_", string.Empty);
            if (NameParameters.Contains(plain))
            {
                if (parameter.Value is not string text || string.IsNullOrWhiteSpace(text)) continue; // Not what the call is limited by
                if (!scope.IncludesName(text, await otherNames())) throw Refused();
                named = true;
            }
            else if (plain.EndsWith("InstanceID", StringComparison.OrdinalIgnoreCase) || plain.EndsWith("InstanceIDs", StringComparison.OrdinalIgnoreCase))
            {
                var ids = IDs(parameter.Value) ?? throw NotChecked(procedure, name);
                if (ids.Count == 0 || !ids.All(scope.Includes)) throw Refused();
                named = true;
            }
            else if (plain.Equals("DatabaseID", StringComparison.OrdinalIgnoreCase))
            {
                if (IsNull(parameter.Value)) continue;
                if (IDs(parameter.Value) is not { Count: 1 } ids) throw NotChecked(procedure, name);
                if (ids[0] <= 0) continue; // All of the instance's databases
                if (await databaseInstance(ids[0]) is not { } instanceID || !scope.Includes(instanceID)) throw Refused();
                named = true;
            }
            else if ((plain.EndsWith("ID", StringComparison.OrdinalIgnoreCase) || plain.EndsWith("IDs", StringComparison.OrdinalIgnoreCase)) && !IsNull(parameter.Value))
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
