using DBADash.Reports;
using DBADash.QueryPlan.Model;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using DBADashWeb.Reports;
using System.Data;

namespace DBADashWeb.Viewers;

/// <summary>A cell that does something in the viewer the grid is in</summary>
public sealed class ViewerLink : LinkColumnInfo
{
    public static readonly ViewerLink Instance = new();
}

/// <summary>Shows a viewer's list in the grid that reports use.</summary>
public static class ViewerGrid
{
    /// <summary>The statuses of <see cref="ReportStatusColors"/></summary>
    public const int Critical = 1, Warning = 2, OK = 4, Information = 7;

    /// <param name="columns">The columns to show.  Any others in the table are for the viewer</param>
    /// <param name="links">The columns that can be clicked</param>
    /// <param name="bars">The columns with a bar, where more is worse</param>
    /// <param name="cells">The colours and formats that depend on the row</param>
    public static RunResult Create(DataTable table, IEnumerable<PlanGridColumn> columns, IEnumerable<string>? links = null, IEnumerable<string>? bars = null, Func<DataRow, Dictionary<string, SystemReportCell>>? cells = null)
    {
        var shown = columns.ToList();
        var withBar = bars?.ToHashSet() ?? [];
        var layout = new ReportResultLayout();
        foreach (DataColumn column in table.Columns)
        {
            var definition = shown.Find(c => c.Name == column.ColumnName);
            layout.Columns[column.ColumnName] = new ReportColumnLayout
            {
                Visible = definition != null,
                Alias = definition?.Header,
                FormatString = definition?.Format,
                DataBar = withBar.Contains(column.ColumnName) ? DataBarSettings.MoreIsWorse() : null,
                BooleanFalseValue = string.Empty
            };
        }
        var result = new ReportResult(table, layout, string.Empty, cells, keepButtons: true);
        result.HiddenColumns.Clear(); // They are for the viewer
        return new RunResult(0, result, [.. table.Rows.Cast<DataRow>()], (links ?? []).Where(l => shown.Any(c => c.Name == l)).ToDictionary(l => l, _ => (LinkColumnInfo)ViewerLink.Instance),
            shown.Where(c => c.ToolTip != null).ToDictionary(c => c.Name, c => c.ToolTip!), new HashSet<string>());
    }

    /// <summary>For a table whose columns are named as they should be headed</summary>
    public static IEnumerable<PlanGridColumn> Columns(DataTable table, params string[] hidden) =>
        table.Columns.Cast<DataColumn>().Where(c => !hidden.Contains(c.ColumnName)).Select(c => new PlanGridColumn(c.ColumnName, c.ColumnName, c.DataType));

    public static DataTable Table(IEnumerable<PlanGridColumn> columns)
    {
        var table = new DataTable();
        foreach (var column in columns) table.Columns.Add(column.Name, column.Type);
        return table;
    }

    public static int StatusOf(PlanWarningSeverity severity) => severity switch
    {
        PlanWarningSeverity.Critical => Critical,
        PlanWarningSeverity.Warning => Warning,
        _ => Information
    };
}
