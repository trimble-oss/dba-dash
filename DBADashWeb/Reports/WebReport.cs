using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DBADashWeb.Reports;

/// <summary>What is added to a report that is already shown</summary>
/// <param name="AddBaseline">Adds the baseline lines to the report's charts.  Null if there is no baseline</param>
public sealed record ReportExtras(IReadOnlyList<PerformanceInsightItem> Insights, Func<IReadOnlyList<ReportChart>, IReadOnlyList<ReportChart>>? AddBaseline = null)
{
    public static readonly ReportExtras None = new([]);
}

/// <summary>
/// A tab that isn't a report in the Windows app: a stored procedure and what to say about its columns.  The rest of its columns are given names
/// and formats from what they are called and hold - see <see cref="Describe"/>.
/// </summary>
public sealed partial class WebReport : SystemReport
{
    /// <summary>Parameters worked out from the scope, that nobody chooses</summary>
    public IReadOnlyDictionary<string, Func<ReportScope, object?>> Extra { get; set; } = new Dictionary<string, Func<ReportScope, object?>>();

    /// <summary>Loads charts that take more than one procedure, instead of running this report's own</summary>
    public Func<PerformanceReportCharts.RunProcedure, ReportScope, Task<List<ReportChart>>>? LoadCharts { get; init; }

    /// <summary>Loads what else there is to say about what the report shows.  It is shown without waiting for it</summary>
    public Func<Repository, ReportScope, ILogger, CancellationToken, Task<ReportExtras>>? LoadExtras { get; init; }

    /// <summary>Reads its only result from the instance, instead of running a procedure in the repository</summary>
    public Func<InstanceMessenger, ReportRequest, ReportScope, CancellationToken, Task<DataTable>>? Read { get; init; }

    /// <summary>Whether to wait for the person to say that they want it, as it is work for the instance</summary>
    public bool RunsWhenAsked { get; init; }

    /// <summary>What clicking a point of the charts opens.  A chart has the first that its data is right for</summary>
    public IReadOnlyList<LinkColumnInfo> PointLinks { get; set; } = [];

    /// <summary>What it does besides running its procedure</summary>
    public ReportBehaviour? Behaviour { get; set; }

    /// <summary>Columns to leave out, by the start of their name</summary>
    public IReadOnlyList<string> HideStartingWith { get; set; } = [];

    /// <summary>Columns in the definition to leave out when there is nothing in them</summary>
    public IReadOnlySet<string> HideIfEmpty { get; init; } = new HashSet<string>();

    /// <summary>Leave out the columns that aren't in the definition</summary>
    public bool OnlyDescribed { get; init; }

    /// <summary>The rows to show, where the procedure returns more than the node covers</summary>
    public Func<ReportScope, DataRow, bool>? Where { get; init; }

    private static readonly HashSet<string> InstanceColumns = new(StringComparer.OrdinalIgnoreCase) { "InstanceDisplayName", "Instance", "InstanceGroupName", "ConnectionID" };

    /// <summary>
    /// Fills in the layout for a result.  A status is shown in words, or as the colour of the column it is the status of, and left out if it
    /// doesn't apply to anything.
    /// </summary>
    internal void Describe(DataTable table, ReportResultLayout layout, Dictionary<string, LinkColumnInfo> links, ReportScope scope)
    {
        if (Where != null)
        {
            foreach (var row in table.Rows.Cast<DataRow>().Where(r => !Where(scope, r)).ToList()) table.Rows.Remove(row);
        }
        var instanceColumn = InstanceColumns.FirstOrDefault(table.Columns.Contains);
        foreach (var column in table.Columns.Cast<DataColumn>().ToList())
        {
            var name = column.ColumnName;
            if (layout.Columns.TryGetValue(name, out var known) && known.Highlighting != null) continue;
            var described = known ?? (layout.Columns[name] = new ReportColumnLayout());
            if (known == null)
            {
                described.Visible = !OnlyDescribed && !IsIdentifier(column) && (!InstanceColumns.Contains(name) || name == instanceColumn) && !HideStartingWith.Any(h => name.StartsWith(h, StringComparison.OrdinalIgnoreCase));
            }
            described.Alias ??= name == instanceColumn ? "Instance" : Words(name);
            described.FormatString ??= Type.GetTypeCode(column.DataType) switch
            {
                TypeCode.Decimal or TypeCode.Double or TypeCode.Single => "#,##0.##",
                TypeCode.Int32 or TypeCode.Int64 => "N0",
                _ => null
            };
            if (described.Visible && HideIfEmpty.Contains(name) && table.Rows.Cast<DataRow>().All(r => r[column] is DBNull)) described.Visible = false;
            if (!described.Visible) continue;
            if (column.DataType == typeof(byte[]))
            {
                BinaryAsText(table, column);
                continue;
            }

            if (name == instanceColumn && scope.InstanceID == null && !links.ContainsKey(name))
            {
                links[name] = new InstanceLink { InstanceColumn = table.Columns.Contains("InstanceID") ? "InstanceID" : name };
            }
            if (name.EndsWith("Status", StringComparison.Ordinal) && Type.GetTypeCode(column.DataType) is TypeCode.Int32 or TypeCode.Byte or TypeCode.Int16 or TypeCode.Int64)
            {
                DescribeStatus(table, layout, links, column, described);
            }
        }
    }

    private static void BinaryAsText(DataTable table, DataColumn column)
    {
        var values = table.Rows.Cast<DataRow>().Select(r => ReportParameters.Text(r[column])).ToList();
        var (name, ordinal) = (column.ColumnName, column.Ordinal);
        table.Columns.Remove(column);
        var text = table.Columns.Add(name, typeof(string));
        text.SetOrdinal(ordinal);
        for (var i = 0; i < values.Count; i++) table.Rows[i][text] = (object?)values[i] ?? DBNull.Value;
    }

    private static void DescribeStatus(DataTable table, ReportResultLayout layout, Dictionary<string, LinkColumnInfo> links, DataColumn column, ReportColumnLayout described)
    {
        var name = column.ColumnName;
        var of = name[..^"Status".Length];
        if (of.Length > 0 && table.Columns.Contains(of))
        {
            described.Visible = false;
            var target = layout.Columns.TryGetValue(of, out var existing) ? existing : layout.Columns[of] = new ReportColumnLayout { Alias = Words(of) };
            target.Highlighting ??= new ReportHighlighting { TargetColumn = name, IsStatusColumn = true };
            return;
        }
        // In words, in the column's place.  The number stays for the colour.
        var value = table.Columns.Add(name + " value", typeof(int));
        var ordinal = column.Ordinal;
        foreach (DataRow row in table.Rows) row[value] = row[column] is DBNull ? ReportStatusColors.NotApplicable : Convert.ToInt32(row[column], CultureInfo.InvariantCulture);
        table.Columns.Remove(column);
        var text = table.Columns.Add(name, typeof(string));
        text.SetOrdinal(ordinal);
        foreach (DataRow row in table.Rows) row[text] = StatusText((int)row[value]);
        layout.Columns[value.ColumnName] = new ReportColumnLayout { Visible = false };
        described.FormatString = null;
        described.Highlighting = new ReportHighlighting { TargetColumn = value.ColumnName, IsStatusColumn = true };
        described.Visible = table.Rows.Count == 0 || table.Rows.Cast<DataRow>().Any(r => (int)r[value] != ReportStatusColors.NotApplicable);
        if (!described.Visible) links.Remove(name);
    }

    private static string StatusText(int status) => status switch
    {
        1 => "Critical",
        2 or 6 => "Warning",
        4 => "OK",
        5 => "Acknowledged",
        7 => "Information",
        8 => "Disabled",
        _ => "N/A"
    };

    private static bool IsIdentifier(DataColumn column) =>
        column.DataType == typeof(Guid) || column.DataType == typeof(byte[]) ||
        (column.DataType != typeof(string) && (column.ColumnName.EndsWith("ID", StringComparison.Ordinal) || column.ColumnName.EndsWith("_id", StringComparison.Ordinal)) && column.ColumnName != "session_id");

    /// <summary>"avg_cpu_percent" and "AvgCPUPercent" as "Avg CPU Percent"</summary>
    internal static string Words(string name)
    {
        if (name.Contains(' ')) return name;
        var words = Boundaries().Replace(name.Replace('_', ' '), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", words.Select(w => w.ToUpperInvariant() is "CPU" or "IO" or "DB" or "DTU" or "KB" or "MB" or "GB" or "UTC" or "SQL" or "ID" ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..]));
    }

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex Boundaries();
}

/// <summary>Opens the row's instance, on the same tab or another</summary>
public sealed class InstanceLink : LinkColumnInfo
{
    public string InstanceColumn { get; init; } = "InstanceID";
    public string? Tab { get; init; }
}

/// <summary>Opens what was running when sessions were blocked, or the deadlocks: a point of the Blocking chart on Performance</summary>
public sealed class BlockingLink : LinkColumnInfo
{
    public static readonly string[] Columns = ["Time", "BlockedSessions", "Deadlocks", "FromDate", "ToDate"];
}
