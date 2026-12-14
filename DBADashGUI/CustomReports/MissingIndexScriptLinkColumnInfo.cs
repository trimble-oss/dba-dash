using DBADash;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using DBADashGUI.QueryPlans;
using DBADashGUI.Viewers;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The Query Stats report's Create Index link: a missing index suggestion's script, weighed against the table's
    /// indexes and the table's other suggestions in the grid the way the plan viewer weighs a plan's
    /// (<see cref="TableIndexAdvisor"/>, written by <see cref="PlanScripts.WorkloadMissingIndexes"/>).  The one clicked
    /// comes first, ready to run; the table's others follow in block comments, so a finding can say two of them are one
    /// index.
    ///
    /// With <see cref="IncludeDefinition"/>, its Table link: the table's script with every suggestion after it in block
    /// comments, as the plan viewer's Tables tab shows a table.
    ///
    /// The table's definition is read as the plan viewer's Tables tab reads it - the latest schema snapshot, or the
    /// instance through the DBA Dash service where there is none or it is old - and its rows from the table size
    /// collection.  Both can take a moment, so the script opens at once as the suggestions alone have it, under a note that
    /// the definition is being read, and is swapped for the checked script when they're in.  The viewer's toolbar says how
    /// current the definition is and can get it from the instance (<see cref="TableScriptLoader"/>).
    /// </summary>
    public class MissingIndexScriptLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceIDColumn { get; set; } = "InstanceID";
        public string DatabaseIDColumn { get; set; } = "DatabaseID";
        public string DatabaseColumn { get; set; } = "Database";
        public string SchemaColumn { get; set; } = "SchemaName";
        public string TableColumn { get; set; } = "ObjectName";
        public string EqualityColumn { get; set; } = "EqualityColumns";
        public string InequalityColumn { get; set; } = "InequalityColumns";
        public string IncludedColumn { get; set; } = "IncludedColumns";
        public string ImpactColumn { get; set; } = "MaxImpact";

        /// <summary>True to open the table's definition with its suggestions after it, rather than the script for one.</summary>
        public bool IncludeDefinition { get; set; }

        /// <summary>One row of the grid: a suggestion and the table it is for.</summary>
        private sealed record Suggestion(int InstanceID, int DatabaseID, string Database, string Schema, string Table, PlanMissingIndex Index)
        {
            public bool SameTable(Suggestion other) =>
                other.InstanceID == InstanceID && other.DatabaseID == DatabaseID &&
                string.Equals(other.Schema, Schema, StringComparison.Ordinal) && string.Equals(other.Table, Table, StringComparison.Ordinal);
        }

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (TableOf(row) is not { } table) return;

            CodeViewer viewer;
            try
            {
                viewer = CommonShared.ShowCodeViewer(PendingScript(table, IncludeDefinition),
                    (IncludeDefinition ? "Table - " : "Create Index - ") + table.Schema + "." + table.Table);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
                return;
            }

            _ = new TableScriptLoader(viewer.ToolBar, script => viewer.Code = script)
                .LoadAsync(fromInstance => ScriptAsync(table, IncludeDefinition, fromInstance), PendingScript(table, IncludeDefinition));
        }

        /// <summary>
        /// The clicked row's table and its suggestions in the grid's order - by estimated benefit, as it is sorted.  For a
        /// suggestion's own script, the one clicked goes first.  Null when the row isn't a suggestion.
        /// </summary>
        internal MissingIndexTable TableOf(DataGridViewRow row)
        {
            if (row.DataGridView == null || Read(row) is not { } chosen) return null;
            var indexes = row.DataGridView.Rows.Cast<DataGridViewRow>()
                .OrderByDescending(r => !IncludeDefinition && r == row)
                .Select(r => r == row ? chosen : Read(r))
                .Where(s => s != null && s.SameTable(chosen))
                .Select(s => s.Index)
                .ToList();
            return new MissingIndexTable(chosen.InstanceID, chosen.DatabaseID, chosen.Database, chosen.Schema, chosen.Table, indexes);
        }

        /// <summary>
        /// The script to show while the definition is read: the suggestions as they are, under a note that the advice, or
        /// the definition, is on its way.
        /// </summary>
        internal static string PendingScript(MissingIndexTable table, bool includeDefinition)
        {
            var name = (table.Schema + "." + table.Table).Replace("*/", "* /").Replace("/*", "/ *"); // In a comment, which the name can't end or nest
            var pending = includeDefinition
                ? $"/* Reading the definition of {name} - it appears here when it's in.\n*/\n\n"
                : $"/* Reading the definition of {name} to check these suggestions against its indexes - the\n" +
                  "   advice appears here when it's in.\n*/\n";
            return pending + PlanScripts.WorkloadMissingIndexes(TableIndexAdvisor.Advise(table.Indexes, null), null, definition: includeDefinition ? string.Empty : null);
        }

        /// <summary>
        /// The suggestions checked against the table's definition and rows: the definition read as the plan viewer's Tables
        /// tab reads it, the rows from the table size collection.  With <paramref name="includeDefinition"/>, the table's
        /// script with the suggestions after it.  No script where the advice itself fails - the pending one is all there is.
        /// </summary>
        /// <param name="fromInstance">True to read the definition from the instance, however new the schema snapshot is.</param>
        internal static async Task<TableScript> ScriptAsync(MissingIndexTable table, bool includeDefinition, bool fromInstance)
        {
            var read = await TableDefinitionRead.GetAsync(table.InstanceID, new ObjectScriptRequest(table.Database, table.Schema, table.Table), fromInstance);
            var ddl = read.Result?.Ddl;
            var definition = TableDefinitionParser.TryParse(ddl, table.Schema + "." + table.Table);
            var source = definition != null ? read.Source : read.Missing ?? "Its definition couldn't be read.";

            (long Rows, DateTime AsOf)? size = null;
            try
            {
                size = await Task.Run(() => FetchRowCount(table));
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Missing index script for {Table} goes without the table's row count", table.Table);
            }

            try
            {
                var advice = TableIndexAdvisor.Advise(table.Indexes, definition, size?.Rows);
                return new TableScript(PlanScripts.WorkloadMissingIndexes(advice, source,
                    size is { } known ? "at its last table size collection, " + known.AsOf.ToAppTimeZone().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : null,
                    includeDefinition ? ddl ?? string.Empty : null), read);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Missing index advice for {Table} failed", table.Table);
                return new TableScript(null, read);
            }
        }

        private Suggestion Read(DataGridViewRow row)
        {
            if (Value(row, InstanceIDColumn) is not int instanceId || Value(row, DatabaseIDColumn) is not int databaseId) return null;
            if (Value(row, SchemaColumn) is not string schema || Value(row, TableColumn) is not string table) return null;

            // A suggestion has equality or inequality columns: a row without either - another finding on the same table, in a
            // report listing more than suggestions - isn't one
            var equality = Value(row, EqualityColumn) as string;
            var inequality = Value(row, InequalityColumn) as string;
            if (string.IsNullOrEmpty(equality) && string.IsNullOrEmpty(inequality)) return null;

            var database = Value(row, DatabaseColumn) as string;
            var impact = Value(row, ImpactColumn) is { } value ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0;
            var index = PlanMissingIndex.FromDmv(database, schema, table, equality, inequality, Value(row, IncludedColumn) as string, impact);
            return new Suggestion(instanceId, databaseId, database, schema, table, index);
        }

        private static object Value(DataGridViewRow row, string column) =>
            string.IsNullOrEmpty(column) || row.DataGridView?.Columns.Contains(column) != true ? null : row.Cells[column].Value.DBNullToNull();

        /// <summary>The table's rows at its latest table size collection, or null when it isn't collected - see dbo.TableRowCount_Get.</summary>
        private static (long Rows, DateTime AsOf)? FetchRowCount(MissingIndexTable table)
        {
            using var connection = new SqlConnection(Common.ConnectionString);
            using var command = new SqlCommand("dbo.TableRowCount_Get", connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 60
            };
            command.Parameters.Add("InstanceID", SqlDbType.Int).Value = table.InstanceID;
            command.Parameters.Add("DatabaseID", SqlDbType.Int).Value = table.DatabaseID;
            command.Parameters.Add("SchemaName", SqlDbType.NVarChar, 128).Value = table.Schema;
            command.Parameters.Add("ObjectName", SqlDbType.NVarChar, 128).Value = table.Table;
            connection.Open();
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            return (Convert.ToInt64(reader["row_count"], CultureInfo.InvariantCulture), (DateTime)reader["SnapshotDate"]);
        }
    }

    /// <summary>A table and missing index suggestions for it - what <see cref="MissingIndexScriptLinkColumnInfo"/> scripts.</summary>
    internal sealed record MissingIndexTable(int InstanceID, int DatabaseID, string Database, string Schema, string Table, IReadOnlyList<PlanMissingIndex> Indexes);
}
