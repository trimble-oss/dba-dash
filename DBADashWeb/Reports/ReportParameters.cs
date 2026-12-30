using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Reports;

/// <summary>Works out the parameters to run a report with, by the same rules as the Windows app.</summary>
public static class ReportParameters
{
    public const string Critical = "@IncludeCritical";
    public static readonly IReadOnlyList<(string Parameter, string Text)> Statuses =
        [(Critical, "Critical"), ("@IncludeWarning", "Warning"), ("@IncludeNA", "N/A"), ("@IncludeOK", "OK"), ("@IncludeACK", "Acknowledged")];

    /// <summary>The instances to run the report for: those of the node that the report is for</summary>
    public static List<int> InstanceIDs(ReportRequest request, ReportScope scope) =>
        scope.Instances.Where(i => !request.Report.HasVisibilityRules || scope.AppliesTo(request.Report, i)).Select(i => i.InstanceID).ToList();

    public static List<SqlParameter> Get(ReportRequest request, ReportScope scope)
    {
        var parameters = new List<SqlParameter>();
        var options = (request.Report as WebReport)?.Behaviour?.Options;
        foreach (var param in (request.Report.Params?.ParamList ?? []).Where(p => options?.Contains(p.ParamName) != true))
        {
            if (Value(request, param, scope) is { IsSet: true } value) parameters.Add(Create(param, value.Value));
        }
        if (request.Report is WebReport web)
        {
            parameters.AddRange(web.Extra.Where(e => request.Parameter(e.Key) == null && !request.Values.ContainsKey(e.Key))
                .Select(e => (e.Key, Value: e.Value(scope))).Where(e => e.Value != null).Select(e => new SqlParameter(e.Key, e.Value)));
        }
        return parameters;
    }

    /// <summary>The parameters that were chosen, for a chart that is left out when one is</summary>
    public static ScheduledReportOptions Options(ReportRequest request, ReportScope scope) => new()
    {
        InstanceID = scope.InstanceID,
        DatabaseID = scope.DatabaseID,
        Parameters = request.Values.Where(v => v.Value is not (null or DBNull)).Select(v => new ReportParameterValue { Name = v.Key, Value = string.Empty }).ToList()
    };

    /// <summary>The value a parameter runs with.  Not set if it is left to the procedure.</summary>
    public static (bool IsSet, object? Value) Value(ReportRequest request, Param param, ReportScope scope)
    {
        var name = param.ParamName;
        // A row for all of a server's databases has no instance: that is all of the node's rather than every one
        if (request.Values.TryGetValue(name, out var chosen) && !(chosen is null or DBNull && name.Equals("@InstanceIDs", StringComparison.OrdinalIgnoreCase))) return (true, chosen);
        switch (name.ToUpperInvariant())
        {
            case "@INSTANCEIDS": return (true, InstanceIDs(request, scope)); // Always given: left out, it is every instance
            case "@INSTANCEID": return (true, scope.InstanceID);
            case "@DATABASEID": return (true, scope.DatabaseID);
            case "@OBJECTID": return (true, null);
            case "@SHOWHIDDEN": return (true, scope.Instances.Count == 1);
            case "@FROMDATE": return (true, scope.FromUtc);
            case "@TODATE": return (true, scope.ToUtc);
        }
        if (request.Report.ShowStatusFilter && Statuses.Any(s => s.Parameter.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            // Everything for one instance, and what needs attention for several
            return (true, scope.Instances.Count == 1 || name.Equals(Critical, StringComparison.OrdinalIgnoreCase) || name.Equals("@IncludeWarning", StringComparison.OrdinalIgnoreCase));
        }
        return Pickers(request.Report, scope).FirstOrDefault(p => p.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase)) is { DefaultValue: { } value } && value as string != string.Empty
            ? (true, value)
            : (false, null);
    }

    private static readonly Picker TopPicker = Picker.CreateTopPicker();

    /// <summary>The report's pickers, and one for the number of rows if it takes it</summary>
    public static IEnumerable<Picker> Pickers(CustomReport report, ReportScope scope)
    {
        var pickers = ((report as WebReport)?.Behaviour?.Pickers(report, scope) ?? report.Pickers ?? []).Where(p => report.Params?.ParamList?.Any(x => x.ParamName.Equals(p.ParameterName, StringComparison.OrdinalIgnoreCase)) == true).ToList();
        if (report.Params?.ParamList?.Any(p => p.ParamName.Equals("@Top", StringComparison.OrdinalIgnoreCase) && p.ParamType == "INT") == true
            && !pickers.Any(p => p.ParameterName.Equals("@Top", StringComparison.OrdinalIgnoreCase)))
        {
            pickers.Add(TopPicker);
        }
        return pickers;
    }

    /// <summary>Changes what someone typed to the parameter's type.  Fails with a message to show them.</summary>
    public static object Parse(Param param, string text)
    {
        try
        {
            return Convert(param, text.Trim());
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            throw new ReportException($"\"{text}\" isn't a valid {WebReport.Words(param.ParamName.TrimStart('@'))} (type: {param.ParamType.ToLowerInvariant()}).");
        }
    }

    private static SqlParameter Create(Param param, object? value)
    {
        if (param.ParamDbType == SqlDbType.Structured) return Repository.IDs(param.ParamName, Integers(value));
        return new SqlParameter(param.ParamName, IsBinary(param) ? SqlDbType.VarBinary : param.ParamDbType) { Value = value is null or DBNull ? DBNull.Value : Convert(param, value) };
    }

    private static IEnumerable<int> Integers(object? value) => value switch
    {
        null or DBNull => [],
        IEnumerable<int> ids => ids,
        DataTable table => table.Rows.Cast<DataRow>().Select(r => (int)r[0]),
        string text => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(id => int.Parse(id, CultureInfo.InvariantCulture)),
        _ => [System.Convert.ToInt32(value, CultureInfo.InvariantCulture)]
    };

    /// <summary>The shared report model has binary as text, which SQL Server won't convert</summary>
    private static bool IsBinary(Param param) => param.ParamType is "VARBINARY" or "BINARY";

    /// <summary>Binary as text, for someone to change</summary>
    public static string? Text(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => "0x" + System.Convert.ToHexString(bytes),
        _ => System.Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    /// <summary>Binary, which procedures return as it is or as text: 0x...  Null if it is neither</summary>
    public static byte[]? Bytes(object? value)
    {
        if (value is byte[] bytes) return bytes;
        if (value is not string text || !text.TrimEnd().StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            return System.Convert.FromHexString(text.AsSpan().TrimEnd()[2..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static object Convert(Param param, object value)
    {
        var type = IsBinary(param) ? typeof(byte[]) : param.ParamClrType;
        if (value is IEnumerable<int> or DataTable) return string.Join(",", Integers(value));
        if (type.IsInstanceOfType(value)) return value;
        if (type == typeof(byte[])) return Bytes(value) ?? throw new FormatException();
        if (type == typeof(Guid)) return Guid.Parse(value.ToString()!);
        if (type == typeof(DateTimeOffset)) return DateTimeOffset.Parse(value.ToString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        if (type == typeof(bool) && value is string text) return text is "1" || (text != "0" && bool.Parse(text));
        return System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }
}

/// <summary>A problem with a report that the person can do something about</summary>
public sealed class ReportException(string message) : Exception(message);
