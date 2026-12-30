using DBADash;
using DBADashSharedGUI;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using DBADashGUI.SchemaCompare;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Controls where a drill-down report is displayed.
    /// </summary>
    public enum DrillDownMode
    {
        /// <summary>Open the drill-down report in a new window (default).</summary>
        NewWindow,

        /// <summary>Load the drill-down report in the existing window/control.</summary>
        ExistingWindow,

        /// <summary>Load the drill-down report in a child panel below the parent report.</summary>
        ChildPanel,
    }

    /// <summary>
    /// What a cell's link opens.  Data only: each front end decides how to open it, so a report's links can be saved with it and
    /// shared between front ends.
    /// </summary>
    public abstract class LinkColumnInfo
    {
    }

    public class PlaceholderLinkInfo : LinkColumnInfo
    {
    }

    public class UrlLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }
    }

    public class TextLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }

        [JsonIgnore]
        public CodeEditorModes TextHandling { get; set; } = CodeEditorModes.None;

        [JsonProperty(nameof(TextHandling))]
        public string TextHandlingString
        {
            get => TextHandling.ToString();
            set
            {
                if (Enum.TryParse<CodeEditorModes>(value, out var mode))
                {
                    TextHandling = mode;
                }
            }
        }
    }

    public class QueryPlanLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }
    }

    public class DeadlockGraphLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }
    }

    /// <summary>
    /// Opens the deadlock viewer for a graph that the grid does not carry, fetching it by key when the link
    /// is clicked.
    ///
    /// The alternative, <see cref="DeadlockGraphLinkColumnInfo"/>, needs the graph in a cell.  That is right
    /// where a result returns a handful of rows, and wrong for the deadlocks report: a graph is the largest
    /// thing stored per deadlock, so returning one per row holds every graph in memory - tens of megabytes
    /// over a few thousand deadlocks - to serve the one the reader eventually opens.  This trades that for a
    /// single row seek per click.
    ///
    /// Used as a synthetic column (no matching column in the result), so the link shows its own header text
    /// on every row.
    /// </summary>
    public class DeadlockGraphLookupLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceIDColumn { get; set; } = "InstanceID";

        public string EventTimeColumn { get; set; } = "EventTime";

        public string DeadlockHashColumn { get; set; } = "DeadlockHash";
    }

    /// <summary>
    /// Opens the whole batch or module definition a query stats statement came from, fetching it by the
    /// statement's id when the link is clicked.
    ///
    /// The grid could carry the text in a cell, as <see cref="TextLinkColumnInfo"/> needs, but for a statement
    /// inside a procedure the batch is the procedure's definition, and a grid of up to a thousand rows would
    /// carry one for every row for the sake of the one that gets opened.  This trades that for two seeks per
    /// click - the same trade <see cref="DeadlockGraphLookupLinkColumnInfo"/> makes for deadlock graphs.
    ///
    /// Used as a synthetic column (no matching column in the result), so the link shows its own header text on
    /// every row.  A rollup row has no statement, and nothing to open.
    /// </summary>
    public class QueryStatementBatchTextLinkColumnInfo : LinkColumnInfo
    {
        public string StatementIDColumn { get; set; } = "StatementID";
    }

    /// <summary>
    /// Opens the Running Queries snapshots that caught a query shape running - executions with the row's query hash,
    /// in its database, in the window the row's work was done in - so the actual texts behind a query stats row can
    /// be seen next to their own duration and waits.  Snapshots catch whatever is running at the time, so they lean
    /// towards the long-running executions, which are the ones worth seeing.
    ///
    /// The dates are the row's, displayed in the app timezone and converted back to UTC for the lookup.
    /// </summary>
    public class QueryHashRunningQueriesLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; } = "InstanceID";
        public string QueryHashColumn { get; set; } = "QueryHash";
        public string DatabaseColumn { get; set; } = "Database";
        public string FromColumn { get; set; } = "FirstPeriodStart";
        public string ToColumn { get; set; } = "LastSnapshotDate";

        /// <summary>The rows to show at most, as the Running Queries view's own date range filter does</summary>
        public int Top { get; set; } = 5000;
    }

    /// <summary>
    /// Opens the detail window for the query hash or plan hash a row holds: its Query Stats, Running Queries and Query
    /// Store.  The row's database scopes Query Store; Query Stats and Running Queries are read across the instance.
    /// </summary>
    public class QueryHashDetailLinkColumnInfo : LinkColumnInfo
    {
        /// <summary>The column holding the hash as a 0x hex string.</summary>
        public string TargetColumn { get; set; }

        [JsonConverter(typeof(StringEnumConverter))]
        public Performance.HashKind Kind { get; set; }

        public string InstanceIDColumn { get; set; } = "InstanceID";

        /// <summary>Optional column naming the database to search Query Store in - every database without one.</summary>
        public string DatabaseNameColumn { get; set; }

        /// <summary>The tab to open on - if not set, Query Stats, or Query Store where the instance doesn't collect query stats.</summary>
        public string Tab { get; set; }
    }

    /// <summary>
    /// Opens the object detail window, on its Object Execution tab, for the module a row names - the link the
    /// object name on Slow Queries gives, made available to a report grid.
    ///
    /// The name may be one, two or three part.  Deadlocks record the module the way the execution stack
    /// reports it, "Sales.dbo.usp_UpdateOrder", and the parts are what the lookup needs: the database part
    /// is resolved to the repository's DatabaseID so a procedure that shares its name with one in another
    /// database is not reported as one object.
    ///
    /// The module's own database is used rather than the process's current database, because an EXEC
    /// across databases leaves the process in the caller's database while the object lives in the other.
    /// </summary>
    public class ObjectExecutionLinkColumnInfo : LinkColumnInfo
    {
        /// <summary>The column holding the object name, optionally schema and database qualified.</summary>
        public string TargetColumn { get; set; }

        public string InstanceIDColumn { get; set; } = "InstanceID";

        /// <summary>
        /// Optional column naming the database to use when the name in <see cref="TargetColumn"/> is not
        /// three part.  Without it an unqualified name is looked up across the instance.
        /// </summary>
        public string DatabaseNameColumn { get; set; }
    }

    /// <summary>
    /// Where a drill-down reads the values it fills the target report's parameters from.
    ///
    /// A drill-down from a grid reads the clicked row.  A drill-down from a chart has no grid at all - a
    /// chart can be shown with its results hidden - so it reads the row of the result set the clicked
    /// point was drawn from instead.  Both answer the same question, which is all the drill-down needs.
    /// </summary>
    public interface IDrillDownSource
    {
        /// <summary>
        /// The value of a column, and the type it is held as - which is what decides whether a value needs
        /// converting back out of the app time zone.  False when the column isn't there or has no value.
        /// </summary>
        bool TryGetValue(string columnName, out object value, out Type valueType);
    }

    /// <summary>The result set row behind a clicked chart point.</summary>
    public class DataRowDrillDownSource : IDrillDownSource
    {
        private readonly DataRow row;

        public DataRowDrillDownSource(DataRow row) => this.row = row;

        public bool TryGetValue(string columnName, out object value, out Type valueType)
        {
            value = null;
            valueType = null;
            if (row?.Table?.Columns.Contains(columnName) != true) return false;
            value = row[columnName].DBNullToNull();
            valueType = row.Table.Columns[columnName].DataType;
            return value != null;
        }
    }

    public abstract class BaseDrillDownLinkColumnInfo : LinkColumnInfo
    {
        public Dictionary<string, string> ColumnToParameterMap { get; set; } = new();

        /// <summary>
        /// Controls whether the drill-down opens in a new window or loads in the existing window.
        /// Default is <see cref="DrillDownMode.NewWindow"/>.
        /// </summary>
        [JsonConverter(typeof(StringEnumConverter))]
        public DrillDownMode DrillDownMode { get; set; } = DrillDownMode.NewWindow;

        /// <summary>
        /// Optional fixed grid filters to apply after the drill-down report loads.
        /// Key = result set index, Value = DataView RowFilter expression.
        /// </summary>
        public Dictionary<int, string> GridFilters { get; set; }

        /// <summary>
        /// Optional factory to build grid filters dynamically from the clicked row.
        /// Takes precedence over <see cref="GridFilters"/> when set.
        /// </summary>
        [JsonIgnore]
        public Func<IDrillDownSource, Dictionary<int, string>> GridFilterFactory { get; set; }

        /// <summary>
        /// Title template for the child panel. Column placeholders use {ColumnName} syntax,
        /// e.g. "{InstanceDisplayName} | {name}". Only used with <see cref="DrillDownMode.ChildPanel"/>.
        /// </summary>
        public string ChildPanelTitle { get; set; }

        /// <summary>
        /// Columns the clicked row must have a value in for the drill-down to open - for a target with a required
        /// parameter, which a null value in <see cref="ColumnToParameterMap"/> would leave unset.  Where one is null the
        /// drill-down shows <see cref="RequiredColumnsMessage"/> instead.
        /// </summary>
        public string[] RequiredColumns { get; set; }

        /// <summary>Shown instead of the drill-down when a <see cref="RequiredColumns"/> column has no value.</summary>
        public string RequiredColumnsMessage { get; set; }

        /// <summary>
        /// Carries the filters the source report is showing into the report the drill-down opens - every
        /// parameter the user has set that the target report also declares.
        ///
        /// Without it a drill-down shows more than the row or point that was clicked counted.  A deadlock
        /// chart grouped by application while Processes is set to Victims Only counts deadlocks that
        /// application was rolled back in; a drill-down that passed on the application but not the victims
        /// setting would answer a different question - the deadlocks it merely took part in.
        ///
        /// Only for a target whose parameters of the same name mean the same thing, so it is off unless a
        /// report asks for it.  System parameters (instances, dates) are left alone: those come from the
        /// context and the date range, which the target picks up for itself.  A parameter this drill-down
        /// maps from a column is set afterwards, so the click always wins over the carried filter.
        /// </summary>
        public bool CarryUserParameters { get; set; }

        /// <summary>
        /// With <see cref="CarryUserParameters"/>, also carries a date range the source report was opened on by a drill-down
        /// (@FromDate and @ToDate set rather than taken from the date range picker).  For a report that narrows itself in
        /// place: the errors for a collection's last failure, opened on the dates of that failure, would otherwise go back to
        /// the picker's range on the next click - and a failure at the weekend has nothing in the last hour.  A report still
        /// on the picker has nothing to carry, so it stays on the picker.
        /// </summary>
        public bool CarryDrillDownDates { get; set; }

        /// <summary>
        /// Parameters the drill-down sets to a fixed value rather than from a column - a count of one kind of row
        /// listing that kind, say.  Set after the carried filters and before <see cref="ColumnToParameterMap"/>.
        /// </summary>
        public Dictionary<string, object> ParameterValues { get; set; }

        /// <summary>
        /// Copies the filters the source report is showing onto the parameters of the report being opened.
        ///
        /// A filter is carried when the target declares a parameter of the same name and the source has one
        /// the user actually set - a parameter still on its default says nothing to carry.  System
        /// parameters are skipped: the instances and the date range are set from context by the view that
        /// is about to run the report, and pinning them here would take the date range picker out of use.
        /// <paramref name="includeDates"/> carries the dates where a drill-down set them - see <see cref="CarryDrillDownDates"/>.
        /// </summary>
        public static void CarryFilters(IEnumerable<CustomSqlParameter> sourceParams, List<CustomSqlParameter> targetParams, bool includeDates = false)
        {
            foreach (var source in sourceParams ?? Enumerable.Empty<CustomSqlParameter>())
            {
                if (source.UseDefaultValue) continue;
                var name = source.Param.ParameterName.ToUpper();
                var isDate = name is "@FROMDATE" or "@TODATE";
                if (CustomReport.SystemParamNames.Contains(name) && !(includeDates && isDate)) continue;
                var target = targetParams.FirstOrDefault(p => p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (target == null) continue;
                target.Param.Value = source.Param.Value;
                target.UseDefaultValue = false;
            }
        }
    }

    public class DrillDownLinkColumnInfo : BaseDrillDownLinkColumnInfo
    {
        public string ReportProcedureName { get; set; }
    }

    public class SystemDrillDownLinkColumnInfo : BaseDrillDownLinkColumnInfo
    {
        [JsonIgnore]
        public Func<SystemReport> ReportFactory { get; set; }
    }

    /// <summary>
    /// Opens the Running Queries session detail for the snapshot a row refers to.  Used by the Killed Sessions
    /// report to link back to the exact snapshot (instance + session + snapshot date) the kill was actioned from.
    /// </summary>
    public class RunningQueriesSessionDetailLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; } = "InstanceID";
        public string SessionIdColumn { get; set; } = "session_id";
        public string SnapshotDateColumn { get; set; } = "SnapshotDate";
    }

    /// <summary>
    /// Opens the whole Running Queries snapshot (all sessions) for the instance + snapshot date a row refers to.
    /// Used by the Killed Sessions report to link the snapshot date to the full snapshot.
    /// </summary>
    public class RunningQueriesLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; } = "InstanceID";
        public string SnapshotDateColumn { get; set; } = "SnapshotDate";
    }

    public class NavigateTreeLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; }
        public string DatabaseColumn { get; set; }

        [JsonConverter(typeof(StringEnumConverter))]
        public Tabs Tab { get; set; }
    }
}