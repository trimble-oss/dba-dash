using DBADashGUI.SchemaCompare;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A link that knows how to open itself: one that belongs to a view in this app rather than to the report definitions shared
    /// with other front ends.  The shared links only say what they open - <see cref="LinkNavigator"/> opens them.
    /// </summary>
    public abstract class NavigableLinkColumnInfo : LinkColumnInfo
    {
        public abstract void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender);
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

    /// <summary>Opens a report's links in the Windows app: what happens when a link in a grid, or a point on a chart, is clicked.</summary>
    public static class LinkNavigator
    {
        /// <summary>Opens what a link in a grid's row points to.</summary>
        public static void Navigate(this LinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            switch (link)
            {
                case NavigableLinkColumnInfo navigable:
                    navigable.Navigate(context, row, selectedTableIndex, sender);
                    break;

                case PlaceholderLinkInfo:
                    break; // Do nothing. The link click is handled elsewhere

                case TableIndexesLinkColumnInfo tableIndexes: // Before the drill-downs, which it is one of
                    Open(tableIndexes, context, row, selectedTableIndex, sender);
                    break;

                case BaseDrillDownLinkColumnInfo drillDown:
                    drillDown.Navigate(context, new GridRowDrillDownSource(row), selectedTableIndex, sender, row);
                    break;

                case UrlLinkColumnInfo url:
                    Open(url, context, row, selectedTableIndex, sender);
                    break;

                case TextLinkColumnInfo text:
                    Open(text, context, row, selectedTableIndex, sender);
                    break;

                case QueryPlanLinkColumnInfo queryPlan:
                    Open(queryPlan, context, row, selectedTableIndex, sender);
                    break;

                case DeadlockGraphLinkColumnInfo deadlockGraph:
                    Open(deadlockGraph, context, row, selectedTableIndex, sender);
                    break;

                case DeadlockGraphLookupLinkColumnInfo deadlockGraphLookup:
                    Open(deadlockGraphLookup, context, row, selectedTableIndex, sender);
                    break;

                case QueryStatementBatchTextLinkColumnInfo queryStatementBatchText:
                    Open(queryStatementBatchText, context, row, selectedTableIndex, sender);
                    break;

                case QueryHashRunningQueriesLinkColumnInfo queryHashRunningQueries:
                    Open(queryHashRunningQueries, context, row, selectedTableIndex, sender);
                    break;

                case QueryHashDetailLinkColumnInfo queryHashDetail:
                    Open(queryHashDetail, context, row, selectedTableIndex, sender);
                    break;

                case ObjectExecutionLinkColumnInfo objectExecution:
                    Open(objectExecution, context, row, selectedTableIndex, sender);
                    break;

                case RunningQueriesSessionDetailLinkColumnInfo runningQueriesSessionDetail:
                    Open(runningQueriesSessionDetail, context, row, selectedTableIndex, sender);
                    break;

                case RunningQueriesLinkColumnInfo runningQueries:
                    Open(runningQueries, context, row, selectedTableIndex, sender);
                    break;

                case NavigateTreeLinkColumnInfo navigateTree:
                    Open(navigateTree, context, row, selectedTableIndex, sender);
                    break;

                case QueryStatsPlanLinkColumnInfo queryStatsPlan:
                    QueryStatsPlanNavigator.Open(queryStatsPlan, context, row, sender);
                    break;

                case MissingIndexScriptLinkColumnInfo missingIndexScript:
                    MissingIndexScriptNavigator.Open(missingIndexScript, row);
                    break;

                case IndexFindingScriptLinkColumnInfo indexFindingScript:
                    Open(indexFindingScript, context, row, selectedTableIndex, sender);
                    break;

                case TableDefinitionLinkColumnInfo tableDefinition:
                    TableDefinitionNavigator.Open(tableDefinition, row);
                    break;

                default:
                    throw new NotSupportedException($"No way to open a {link?.GetType().Name ?? "null"} link");
            }
        }

        /// <summary>
        /// Opens the drill-down report for a set of values.  The grid overload above is the usual caller;
        /// a chart drill-down calls this directly with the row behind the clicked point and no grid row,
        /// which only costs it <see cref="BaseDrillDownLinkColumnInfo.GridFilterFactory"/>.
        /// </summary>
        public static void Navigate(this BaseDrillDownLinkColumnInfo link, DBADashContext context, IDrillDownSource values, int selectedTableIndex, ContainerControl sender, DataGridViewRow row = null) =>
            Open(link, () => GetReport(link, context), context, values, selectedTableIndex, sender, row);

        private static void Open(BaseDrillDownLinkColumnInfo link, Func<CustomReport> getReport, DBADashContext context, IDrillDownSource values, int selectedTableIndex, ContainerControl sender, DataGridViewRow row)
        {
            if (link.RequiredColumns?.Any(c => !values.TryGetValue(c, out _, out _)) == true)
            {
                MessageBox.Show(link.RequiredColumnsMessage ?? "This row has nothing to open.", "Drill down", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var report = getReport();
            if (report == null) return;

            var newContext = (DBADashContext)context.Clone();
            newContext.Report = report;
            var customParams = report.GetCustomSqlParameters();
            if (link.CarryUserParameters && sender is CustomReportView sourceView)
            {
                BaseDrillDownLinkColumnInfo.CarryFilters(sourceView.CurrentParameters, customParams, link.CarryDrillDownDates);
            }
            foreach (var (name, value) in link.ParameterValues ?? new Dictionary<string, object>())
            {
                var param = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (param == null) continue;
                param.Param.Value = value;
                param.UseDefaultValue = false;
            }
            foreach (var mapping in link.ColumnToParameterMap)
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
            var filters = (row == null ? null : link.GridFilterFactory?.Invoke(values)) ?? link.GridFilters;

            var targetViewType = report.GetViewType();
            var ctrlClick = Control.ModifierKeys.HasFlag(Keys.Control);
            var useExistingWindow = link.DrillDownMode == DrillDownMode.ExistingWindow
                                    && sender is CustomReportView
                                    && !ctrlClick
                                    && targetViewType.IsAssignableFrom(sender.GetType()); // Fall back to new window if ViewType is incompatible
            var useChildPanel = link.DrillDownMode == DrillDownMode.ChildPanel
                                && sender is CustomReportView
                                && !ctrlClick;

            if (useChildPanel && sender is CustomReportView parentView)
            {
                string title = null;
                if (!string.IsNullOrEmpty(link.ChildPanelTitle))
                {
                    title = System.Text.RegularExpressions.Regex.Replace(link.ChildPanelTitle, @"\{(\w+)\}", m =>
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

        private static CustomReport GetReport(BaseDrillDownLinkColumnInfo link, DBADashContext context) => link switch
        {
            DrillDownLinkColumnInfo drillDown => context.Report is SystemReport
                ? CustomReports.SystemReports.FirstOrDefault(r => r.ProcedureName == drillDown.ReportProcedureName)
                : CustomReports.GetCustomReports().FirstOrDefault(r => r.ProcedureName == drillDown.ReportProcedureName),
            SystemDrillDownLinkColumnInfo system => system.ReportFactory?.Invoke(),
            TableIndexesLinkColumnInfo => TableIndexesReport.Instance,
            _ => throw new NotSupportedException($"No way to open a {link.GetType().Name} drill-down")
        };

        private static void Open(TableIndexesLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var suggestions = link.WithMissingIndexes ? new MissingIndexScriptLinkColumnInfo { IncludeDefinition = true, ImpactColumn = link.ImpactColumn } : null;
            var missingIndexes = suggestions == null ? null : MissingIndexScriptNavigator.TableOf(suggestions, row);

            // The indexes aren't collected for the table: its script alone, as the reports opened it before
            if (row.DataGridView?.Columns.Contains("object_id") != true || row.Cells["object_id"].Value.DBNullToNull() == null)
            {
                if (missingIndexes != null) suggestions.Navigate(context, row, selectedTableIndex, sender);
                else new TableDefinitionLinkColumnInfo().Navigate(context, row, selectedTableIndex, sender);
                return;
            }

            Open(link, () => missingIndexes != null ? TableIndexesSystemReport.For(missingIndexes) : TableIndexesReport.Instance,
                context, new GridRowDrillDownSource(row), selectedTableIndex, sender, row);
        }

        private static void Open(IndexFindingScriptLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            // A suggestion always has equality or inequality columns; no other finding has either
            if (GetValue(row, link.EqualityColumn) is string { Length: > 0 } || GetValue(row, link.InequalityColumn) is string { Length: > 0 })
            {
                new MissingIndexScriptLinkColumnInfo { ImpactColumn = "AvgImpact", EqualityColumn = link.EqualityColumn, InequalityColumn = link.InequalityColumn }
                    .Navigate(context, row, selectedTableIndex, sender);
            }
            else
            {
                new TextLinkColumnInfo { TargetColumn = link.ScriptColumn, TextHandling = CodeEditorModes.SQL }
                    .Navigate(context, row, selectedTableIndex, sender);
            }
        }

        private static void Open(UrlLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var url = row.Cells[link.TargetColumn].Value.DBNullToNull()?.ToString();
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

        private static void Open(TextLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var text = row.Cells[link.TargetColumn].Value.DBNullToNull() as string;
            if (string.IsNullOrEmpty(text)) return;
            Common.ShowCodeViewer(text, row.Cells[link.TargetColumn].OwningColumn.HeaderText, link.TextHandling);
        }

        private static void Open(QueryPlanLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var queryPlan = row.Cells[link.TargetColumn].Value.DBNullToNull() as string;
            if (!Common.IsValidExecutionPlan(queryPlan))
            {
                MessageBox.Show($"Invalid execution plan\n{queryPlan}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Common.ShowQueryPlan(queryPlan, context: context);
        }

        private static void Open(DeadlockGraphLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var dlGraph = row.Cells[link.TargetColumn].Value.DBNullToNull() as string;
            if (!Common.IsValidDeadlockGraph(dlGraph))
            {
                MessageBox.Show($"Invalid deadlock graph\n{dlGraph}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // The report's context identifies the instance the graph came from, which is what lets the viewer
            // offer the plan and Query Store lookups for the statements in the graph.
            Common.ShowDeadlockGraph(dlGraph, context: context);
        }

        private static void Open(DeadlockGraphLookupLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.DataGridView == null) return;
            if (!row.DataGridView.Columns.Contains(link.InstanceIDColumn)
                || !row.DataGridView.Columns.Contains(link.EventTimeColumn)
                || !row.DataGridView.Columns.Contains(link.DeadlockHashColumn)) return;

            if (row.Cells[link.InstanceIDColumn].Value.DBNullToNull() is not int instanceId) return;
            if (row.Cells[link.EventTimeColumn].Value.DBNullToNull() is not DateTime eventTime) return;
            if (row.Cells[link.DeadlockHashColumn].Value.DBNullToNull() is not byte[] deadlockHash) return;

            // Datetime columns are converted to the app time zone when the result is loaded, so the value in
            // the cell is not what the key in the repository is.  Converting back is what the drill-down link
            // does with a mapped date parameter, and for the same reason.
            if (!context.Report.CustomReportResults[selectedTableIndex].DoNotConvertToLocalTimeZone.Contains(link.EventTimeColumn))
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

        private static void Open(QueryStatementBatchTextLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.DataGridView == null || !row.DataGridView.Columns.Contains(link.StatementIDColumn)) return;
            if (row.Cells[link.StatementIDColumn].Value.DBNullToNull() is not long statementId) return;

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

        private static void Open(QueryHashRunningQueriesLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (row.Cells[link.QueryHashColumn].Value.DBNullToNull() is not string queryHash) return;
            if (row.Cells[link.InstanceColumn].Value.DBNullToNull() is not int instanceId) return;
            if (row.Cells[link.FromColumn].Value.DBNullToNull() is not DateTime from) return;
            if (row.Cells[link.ToColumn].Value.DBNullToNull() is not DateTime to) return;

            try
            {
                var filters = new Performance.RunningQueriesFilters
                {
                    InstanceID = instanceId,
                    QueryHashString = queryHash,
                    DatabaseName = row.Cells[link.DatabaseColumn].Value.DBNullToNull() as string,
                    From = from.AppTimeZoneToUtc(),
                    // The end is exclusive, and a snapshot taken at the same moment as the last collection belongs in it
                    To = to.AppTimeZoneToUtc().AddSeconds(1),
                    Top = link.Top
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

        private static void Open(QueryHashDetailLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (GetValue(row, link.TargetColumn) is not string hash || string.IsNullOrWhiteSpace(hash)) return;
            var instanceId = GetValue(row, link.InstanceIDColumn) as int? ?? context.InstanceID;
            Performance.DetailForm.OpenHash(link.Kind, instanceId, hash, GetValue(row, link.DatabaseNameColumn) as string, tab: link.Tab);
        }

        private static object GetValue(DataGridViewRow row, string columnName) =>
            string.IsNullOrEmpty(columnName) || row?.DataGridView?.Columns.Contains(columnName) != true
                ? null
                : row.Cells[columnName].Value.DBNullToNull();

        private static void Open(ObjectExecutionLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (GetValue(row, link.TargetColumn) is not string name || string.IsNullOrWhiteSpace(name)) return;

            var instanceId = GetValue(row, link.InstanceIDColumn) as int? ?? context.InstanceID;
            // Looked up by name, with the database part of a three part name taking precedence over the column.  An
            // ObjectID carried in the context from wherever the report was opened belongs to a different object, so
            // it isn't passed on.
            Performance.DetailForm.OpenObject(instanceId, databaseName: GetValue(row, link.DatabaseNameColumn) as string,
                objectName: name, tab: Performance.ObjectDetailControl.ObjectExecutionTab);
        }

        private static void Open(RunningQueriesSessionDetailLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var instanceId = row.Cells[link.InstanceColumn].Value.DBNullToNull();
            var sessionIdVal = row.Cells[link.SessionIdColumn].Value.DBNullToNull();
            var snapshotVal = row.Cells[link.SnapshotDateColumn].Value.DBNullToNull();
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

        private static void Open(RunningQueriesLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var instanceId = row.Cells[link.InstanceColumn].Value.DBNullToNull();
            var snapshotVal = row.Cells[link.SnapshotDateColumn].Value.DBNullToNull();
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

        private static void Open(NavigateTreeLinkColumnInfo link, DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var main = Main.MainFormInstance;
            if (main == null) return;
            var ownerSet = false;
            if (sender.ParentForm != main && sender.ParentForm is { Owner: null }) // Setting the owner keeps the window on top of the main form
            {
                sender.ParentForm.Owner = main;
                ownerSet = true;
            }

            var instanceId = row.Cells[link.InstanceColumn].Value.DBNullToNull() as int?;
            var instanceName = row.Cells[link.InstanceColumn].Value.DBNullToNull() as string;
            var args = new Main.InstanceSelectedEventArgs()
            {
                InstanceID = instanceId ?? 0,
                Instance = instanceName,
                Database = string.IsNullOrEmpty(link.DatabaseColumn) ? null : row.Cells[link.DatabaseColumn].Value.DBNullToNull() as string,
                Tab = link.Tab,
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
