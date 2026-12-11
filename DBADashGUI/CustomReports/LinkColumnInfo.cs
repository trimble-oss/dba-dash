using DBADash;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.SchemaCompare.CodeEditor;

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

    public abstract class LinkColumnInfo
    {
        public abstract void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender);
    }

    public class PlaceholderLinkInfo : LinkColumnInfo
    {
        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            // Do nothing. The link click is handled elsewhere
        }
    }

    public class UrlLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var url = row.Cells[TargetColumn].Value.DBNullToNull()?.ToString();
            if (string.IsNullOrEmpty(url)) return; // Nothing to open - a row the link doesn't apply to
            try
            {
                if (url.StartsWith("smb:")) // Convert to UNC path
                {
                    url = url.Replace("smb:", "").Replace("/", @"\");
                }
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    var filePath = uri.LocalPath; // Converts file:// paths
                    CommonShared.OpenFolder(filePath);
                }
                else if (CommonShared.IsValidUrl(url))
                {
                    CommonShared.OpenURL(url);
                }
                else
                {
                    MessageBox.Show($"Invalid URL: {url}", "Invalid URL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var text = row.Cells[TargetColumn].Value.DBNullToNull() as string;
            if (string.IsNullOrEmpty(text)) return;
            Common.ShowCodeViewer(text, row.Cells[TargetColumn].OwningColumn.HeaderText, TextHandling);
        }
    }

    public class QueryPlanLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var queryPlan = row.Cells[TargetColumn].Value.DBNullToNull() as string;
            if (!Common.IsValidExecutionPlan(queryPlan))
            {
                MessageBox.Show($"Invalid execution plan\n{queryPlan}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Common.ShowQueryPlan(queryPlan, context: context);
        }
    }

    public class DeadlockGraphLinkColumnInfo : LinkColumnInfo
    {
        public string TargetColumn { get; set; }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var dlGraph = row.Cells[TargetColumn].Value.DBNullToNull() as string;
            if (!Common.IsValidDeadlockGraph(dlGraph))
            {
                MessageBox.Show($"Invalid deadlock graph\n{dlGraph}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // The report's context identifies the instance the graph came from, which is what lets the viewer
            // offer the plan and Query Store lookups for the statements in the graph.
            Common.ShowDeadlockGraph(dlGraph, context: context);
        }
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.DataGridView == null) return;
            if (!row.DataGridView.Columns.Contains(InstanceIDColumn)
                || !row.DataGridView.Columns.Contains(EventTimeColumn)
                || !row.DataGridView.Columns.Contains(DeadlockHashColumn)) return;

            if (row.Cells[InstanceIDColumn].Value.DBNullToNull() is not int instanceId) return;
            if (row.Cells[EventTimeColumn].Value.DBNullToNull() is not DateTime eventTime) return;
            if (row.Cells[DeadlockHashColumn].Value.DBNullToNull() is not byte[] deadlockHash) return;

            // Datetime columns are converted to the app time zone when the result is loaded, so the value in
            // the cell is not what the key in the repository is.  Converting back is what the drill-down link
            // does with a mapped date parameter, and for the same reason.
            if (!context.Report.CustomReportResults[selectedTableIndex].DoNotConvertToLocalTimeZone.Contains(EventTimeColumn))
            {
                eventTime = eventTime.AppTimeZoneToUtc();
            }

            string graph;
            var cursor = sender?.Cursor;
            try
            {
                if (sender != null) sender.Cursor = Cursors.WaitCursor;
                graph = FetchGraph(instanceId, eventTime, deadlockHash);
            }
            finally
            {
                if (sender != null) sender.Cursor = cursor;
            }

            // No graph is an ordinary state, not an error: the deadlock can have been shredded without the XML
            // being kept, and old rows are purged on their own retention.
            if (string.IsNullOrEmpty(graph))
            {
                MessageBox.Show("The deadlock graph is no longer available for this deadlock.", "Deadlock Graph",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!Common.IsValidDeadlockGraph(graph))
            {
                MessageBox.Show($"Invalid deadlock graph\n{graph}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Common.ShowDeadlockGraph(graph, context: context);
        }

        private static string FetchGraph(int instanceId, DateTime eventTime, byte[] deadlockHash)
        {
            using var connection = new SqlConnection(Common.ConnectionString);
            using var command = new SqlCommand("dbo.DeadlockGraph_Get", connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 60
            };
            command.Parameters.AddWithValue("InstanceID", instanceId);
            command.Parameters.Add("EventTime", SqlDbType.DateTime2, 3).Value = eventTime;
            command.Parameters.Add("DeadlockHash", SqlDbType.Binary, 16).Value = deadlockHash;
            connection.Open();
            return command.ExecuteScalar() as string;
        }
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.DataGridView == null || !row.DataGridView.Columns.Contains(StatementIDColumn)) return;
            if (row.Cells[StatementIDColumn].Value.DBNullToNull() is not long statementId) return;

            string text;
            bool isExample;
            var cursor = sender?.Cursor;
            try
            {
                if (sender != null) sender.Cursor = Cursors.WaitCursor;
                (text, isExample) = FetchBatchText(statementId);
            }
            finally
            {
                if (sender != null) sender.Cursor = cursor;
            }

            // No text is an ordinary state rather than an error: it is collected separately from the statistics,
            // capped per collection, and purged on its own retention.
            if (string.IsNullOrEmpty(text))
            {
                MessageBox.Show("The batch text for this statement hasn't been collected yet, or is no longer available.",
                    "Batch", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // An ad hoc shape's batch is one of its variants, which the text itself also says at the top
            Common.ShowCodeViewer(text, isExample ? "Example batch" : "Batch", CodeEditorModes.SQL);
        }

        private static (string Text, bool IsExample) FetchBatchText(long statementId)
        {
            using var connection = new SqlConnection(Common.ConnectionString);
            using var command = new SqlCommand("dbo.QueryStatementBatchText_Get", connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 60
            };
            command.Parameters.Add("StatementID", SqlDbType.BigInt).Value = statementId;
            connection.Open();
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return (null, false);
            return (reader["BatchText"] as string, reader["IsExample"] is true);
        }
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.Cells[QueryHashColumn].Value.DBNullToNull() is not string queryHash) return;
            if (row.Cells[InstanceColumn].Value.DBNullToNull() is not int instanceId) return;
            if (row.Cells[FromColumn].Value.DBNullToNull() is not DateTime from) return;
            if (row.Cells[ToColumn].Value.DBNullToNull() is not DateTime to) return;

            try
            {
                var filters = new Performance.RunningQueriesFilters
                {
                    InstanceID = instanceId,
                    QueryHashString = queryHash,
                    DatabaseName = row.Cells[DatabaseColumn].Value.DBNullToNull() as string,
                    From = from.AppTimeZoneToUtc(),
                    // The end is exclusive, and a snapshot taken at the same moment as the last collection belongs in it
                    To = to.AppTimeZoneToUtc().AddSeconds(1),
                    Top = Top
                };
                var viewer = new Performance.RunningQueriesViewer();
                viewer.SetFilters(filters);
                viewer.ShowSingleInstance();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }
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
        public Performance.QueryHashDetailControl.HashKind Kind { get; set; }

        public string InstanceIDColumn { get; set; } = "InstanceID";

        /// <summary>Optional column naming the database to search Query Store in - every database without one.</summary>
        public string DatabaseNameColumn { get; set; }

        /// <summary>The tab to open on - if not set, Query Stats, or Query Store where the instance doesn't collect query stats.</summary>
        public string Tab { get; set; }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (GetValue(row, TargetColumn) is not string hash || string.IsNullOrWhiteSpace(hash)) return;
            var instanceId = GetValue(row, InstanceIDColumn) as int? ?? context.InstanceID;
            Performance.DetailForm.OpenHash(Kind, instanceId, hash, GetValue(row, DatabaseNameColumn) as string, tab: Tab);
        }

        private static object GetValue(DataGridViewRow row, string columnName) =>
            string.IsNullOrEmpty(columnName) || row?.DataGridView?.Columns.Contains(columnName) != true
                ? null
                : row.Cells[columnName].Value.DBNullToNull();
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (GetValue(row, TargetColumn) is not string name || string.IsNullOrWhiteSpace(name)) return;

            var instanceId = GetValue(row, InstanceIDColumn) as int? ?? context.InstanceID;
            // Looked up by name, with the database part of a three part name taking precedence over the column.  An
            // ObjectID carried in the context from wherever the report was opened belongs to a different object, so
            // it isn't passed on.
            Performance.DetailForm.OpenObject(instanceId, databaseName: GetValue(row, DatabaseNameColumn) as string,
                objectName: name, tab: Performance.ObjectDetailControl.ObjectExecutionTab);
        }

        private static object GetValue(DataGridViewRow row, string columnName) =>
            string.IsNullOrEmpty(columnName) || row?.DataGridView?.Columns.Contains(columnName) != true
                ? null
                : row.Cells[columnName].Value.DBNullToNull();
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

    /// <summary>The clicked row of a grid.</summary>
    public class GridRowDrillDownSource : IDrillDownSource
    {
        private readonly DataGridViewRow row;

        public GridRowDrillDownSource(DataGridViewRow row) => this.row = row;

        public bool TryGetValue(string columnName, out object value, out Type valueType)
        {
            value = null;
            valueType = null;
            // A mapped column the grid doesn't have is the same situation as a null value - the parameter
            // stays at its default - and is what a proc that returns a different shape in some cases
            // produces.  Indexing it blind turns that into an exception on click.
            if (row?.DataGridView?.Columns.Contains(columnName) != true) return false;
            var cell = row.Cells[columnName];
            value = cell.Value.DBNullToNull();
            valueType = cell.ValueType;
            return value != null;
        }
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
        public Func<DataGridViewRow, Dictionary<int, string>> GridFilterFactory { get; set; }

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

        protected abstract CustomReport GetReport(DBADashContext context);

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender) =>
            Navigate(context, new GridRowDrillDownSource(row), selectedTableIndex, sender, row);

        /// <summary>
        /// Opens the drill-down report for a set of values.  The grid overload above is the usual caller;
        /// a chart drill-down calls this directly with the row behind the clicked point and no grid row,
        /// which only costs it <see cref="GridFilterFactory"/>.
        /// </summary>
        public void Navigate(DBADashContext context, IDrillDownSource values, int selectedTableIndex, ContainerControl sender, DataGridViewRow row = null)
        {
            if (RequiredColumns?.Any(c => !values.TryGetValue(c, out _, out _)) == true)
            {
                MessageBox.Show(RequiredColumnsMessage ?? "This row has nothing to open.", "Drill down", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var report = GetReport(context);
            if (report == null) return;

            var newContext = (DBADashContext)context.Clone();
            newContext.Report = report;
            var customParams = report.GetCustomSqlParameters();
            if (CarryUserParameters && sender is CustomReportView sourceView)
            {
                CarryFilters(sourceView.CurrentParameters, customParams, CarryDrillDownDates);
            }
            foreach (var (name, value) in ParameterValues ?? new Dictionary<string, object>())
            {
                var param = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (param == null) continue;
                param.Param.Value = value;
                param.UseDefaultValue = false;
            }
            foreach (var mapping in ColumnToParameterMap)
            {
                var param = customParams.FirstOrDefault(p => p.Param.ParameterName == mapping.Key);
                if (param == null) continue;
                // Skip missing columns and null values - the parameter stays at its default.
                if (!values.TryGetValue(mapping.Value, out var value, out var valueType)) continue;
                param.UseDefaultValue = false;
                if (valueType == typeof(DateTime) && !context.Report.CustomReportResults[selectedTableIndex].DoNotConvertToLocalTimeZone.Contains(mapping.Value))
                {
                    value = ((DateTime)value).AppTimeZoneToUtc();
                }
                if (string.Equals(mapping.Key, "@INSTANCEIDS", StringComparison.OrdinalIgnoreCase) && value is int intValue)
                {
                    value = (new HashSet<int>() { intValue }).AsDataTable();
                }
                param.Param.Value = value;
            }
            var filters = (row == null ? null : GridFilterFactory?.Invoke(row)) ?? GridFilters;

            var targetViewType = report.ViewType ?? typeof(CustomReportView);
            var ctrlClick = Control.ModifierKeys.HasFlag(Keys.Control);
            var useExistingWindow = DrillDownMode == DrillDownMode.ExistingWindow
                                    && sender is CustomReportView
                                    && !ctrlClick
                                    && targetViewType.IsAssignableFrom(sender.GetType()); // Fall back to new window if ViewType is incompatible
            var useChildPanel = DrillDownMode == DrillDownMode.ChildPanel
                                && sender is CustomReportView
                                && !ctrlClick;

            if (useChildPanel && sender is CustomReportView parentView)
            {
                string title = null;
                if (!string.IsNullOrEmpty(ChildPanelTitle))
                {
                    title = System.Text.RegularExpressions.Regex.Replace(ChildPanelTitle, @"\{(\w+)\}", m =>
                        values.TryGetValue(m.Groups[1].Value, out var v, out _) ? Convert.ToString(v) : string.Empty);
                }
                parentView.ShowChildReport(report, newContext, customParams, filters, title);
            }
            else if (useExistingWindow && sender is CustomReportView existingView)
            {
                existingView.PushNavigationState();
                existingView.Report = report;
                existingView.DrillDownGridFilters = filters;
                _ = existingView.SetContext(newContext, customParams);
            }
            else
            {
                CustomReportViewer customReportViewer = new() { Context = newContext, CustomParams = customParams, GridFilters = filters, OpenedFrom = sender as CustomReportView };
                customReportViewer.ShowSingleInstance();
            }
        }

        /// <summary>
        /// Copies the filters the source report is showing onto the parameters of the report being opened.
        ///
        /// A filter is carried when the target declares a parameter of the same name and the source has one
        /// the user actually set - a parameter still on its default says nothing to carry.  System
        /// parameters are skipped: the instances and the date range are set from context by the view that
        /// is about to run the report, and pinning them here would take the date range picker out of use.
        /// <paramref name="includeDates"/> carries the dates where a drill-down set them - see <see cref="CarryDrillDownDates"/>.
        /// </summary>
        internal static void CarryFilters(IEnumerable<CustomSqlParameter> sourceParams, List<CustomSqlParameter> targetParams, bool includeDates = false)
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

        protected override CustomReport GetReport(DBADashContext context)
        {
            return context.Report is SystemReport
                ? CustomReports.SystemReports.FirstOrDefault(r => r.ProcedureName == ReportProcedureName)
                : CustomReports.GetCustomReports().FirstOrDefault(r => r.ProcedureName == ReportProcedureName);
        }
    }

    public class SystemDrillDownLinkColumnInfo : BaseDrillDownLinkColumnInfo
    {
        [JsonIgnore]
        public Func<SystemReport> ReportFactory { get; set; }

        protected override CustomReport GetReport(DBADashContext context)
        {
            return ReportFactory?.Invoke();
        }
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

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var instanceId = row.Cells[InstanceColumn].Value.DBNullToNull();
            var sessionIdVal = row.Cells[SessionIdColumn].Value.DBNullToNull();
            var snapshotVal = row.Cells[SnapshotDateColumn].Value.DBNullToNull();
            if (instanceId == null || snapshotVal == null) return;

            var id = Convert.ToInt32(instanceId);
            var sessionId = sessionIdVal == null ? 0 : Convert.ToInt32(sessionIdVal);
            // SnapshotDate is displayed in the app timezone (auto-converted); convert back to UTC for the lookup.
            var snapshotUtc = ((DateTime)snapshotVal).AppTimeZoneToUtc();

            try
            {
                var ctx = CommonData.GetDBADashContext(id);
                if (!Performance.RunningQueries.ShowSessionDetail(id, sessionId, snapshotUtc, ctx))
                {
                    MessageBox.Show(
                        $"Session {sessionId} was not found in the snapshot at {snapshotVal}. The Running Queries snapshot may have been purged by retention.",
                        "Snapshot not found", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }
    }

    /// <summary>
    /// Opens the whole Running Queries snapshot (all sessions) for the instance + snapshot date a row refers to.
    /// Used by the Killed Sessions report to link the snapshot date to the full snapshot.
    /// </summary>
    public class RunningQueriesLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; } = "InstanceID";
        public string SnapshotDateColumn { get; set; } = "SnapshotDate";

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var instanceId = row.Cells[InstanceColumn].Value.DBNullToNull();
            var snapshotVal = row.Cells[SnapshotDateColumn].Value.DBNullToNull();
            if (instanceId == null || snapshotVal == null) return;

            var id = Convert.ToInt32(instanceId);
            // SnapshotDate is displayed in the app timezone (auto-converted); convert back to UTC for the lookup.
            var snapshotUtc = ((DateTime)snapshotVal).AppTimeZoneToUtc();

            try
            {
                var viewer = new Performance.RunningQueriesViewer
                {
                    InstanceID = id,
                    SnapshotDateFrom = snapshotUtc,
                    SnapshotDateTo = snapshotUtc
                };
                viewer.ShowSingleInstance();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }
    }

    public class NavigateTreeLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceColumn { get; set; }
        public string DatabaseColumn { get; set; }

        [JsonConverter(typeof(StringEnumConverter))]
        public Main.Tabs Tab { get; set; }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var main = Main.MainFormInstance;
            if (main == null) return;
            var ownerSet = false;
            if (sender.ParentForm != main && sender.ParentForm is { Owner: null }) // Setting the owner keeps the window on top of the main form
            {
                sender.ParentForm.Owner = main;
                ownerSet = true;
            }

            var instanceId = row.Cells[InstanceColumn].Value.DBNullToNull() as int?;
            var instanceName = row.Cells[InstanceColumn].Value.DBNullToNull() as string;
            var args = new Main.InstanceSelectedEventArgs()
            {
                InstanceID = instanceId ?? 0,
                Instance = instanceName,
                Database = string.IsNullOrEmpty(DatabaseColumn) ? null : row.Cells[DatabaseColumn].Value.DBNullToNull() as string,
                Tab = Tab,
                SearchFromRoot = true
            };
            main.Instance_Selected(sender, args);
            Application.DoEvents(); // Complete actions that might be triggered by Instance_Selected before we unset the owner
            if (ownerSet) // Undo setting the owner
            {
                sender.ParentForm.Owner = null;
            }
        }
    }
}