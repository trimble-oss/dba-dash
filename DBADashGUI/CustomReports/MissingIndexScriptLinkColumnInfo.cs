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
    /// instance through the DBA Dash service where there is none - and its rows from the table size collection.  Both
    /// can take a moment, so the script opens at once as the suggestions alone have it, under a note that the
    /// definition is being read, and is swapped for the checked script when they're in.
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
            if (row.DataGridView == null || Read(row) is not { } chosen) return;

            // The table's suggestions in the grid's order - by estimated benefit, as it is sorted.  For a suggestion's own
            // script, the one clicked goes first.
            var indexes = row.DataGridView.Rows.Cast<DataGridViewRow>()
                .OrderByDescending(r => !IncludeDefinition && r == row)
                .Select(r => r == row ? chosen : Read(r))
                .Where(s => s != null && s.SameTable(chosen))
                .Select(s => s.Index)
                .ToList();

            CodeViewer viewer;
            try
            {
                var name = (chosen.Schema + "." + chosen.Table).Replace("*/", "* /").Replace("/*", "/ *"); // In a comment, which the name can't end or nest
                var pending = IncludeDefinition
                    ? $"/* Reading the definition of {name} - it appears here when it's in.\n*/\n\n"
                    : $"/* Reading the definition of {name} to check these suggestions against its indexes - the\n" +
                      "   advice appears here when it's in.\n*/\n";
                viewer = CommonShared.ShowCodeViewer(
                    pending + PlanScripts.WorkloadMissingIndexes(TableIndexAdvisor.Advise(indexes, null), null, definition: IncludeDefinition ? string.Empty : null),
                    (IncludeDefinition ? "Table - " : "Create Index - ") + chosen.Schema + "." + chosen.Table);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
                return;
            }

            _ = AdviseAsync(viewer, chosen, indexes);
        }

        /// <summary>
        /// Reads the table's definition and rows, and swaps the viewer's script for the one checked against them - unless
        /// the reader has closed it, or opened another, which closes this one.
        /// </summary>
        private async Task AdviseAsync(CodeViewer viewer, Suggestion chosen, IReadOnlyList<PlanMissingIndex> indexes)
        {
            TableDefinitionModel definition = null;
            string ddl = null;
            string source;
            try
            {
                var context = CommonData.Instances?.Rows.Cast<DataRow>().Any(r => r.Field<int>("InstanceID") == chosen.InstanceID) == true
                    ? CommonData.GetDBADashContext(chosen.InstanceID)
                    : null;
                if (RepositoryObjectScriptSource.Create(context) is not { } definitions || string.IsNullOrEmpty(chosen.Database))
                {
                    source = "its instance or database is no longer listed, so its definition can't be read";
                }
                else
                {
                    var result = await definitions.GetAsync(new ObjectScriptRequest(chosen.Database, chosen.Schema, chosen.Table), false, CancellationToken.None);
                    ddl = result.Ddl;
                    definition = TableDefinitionParser.TryParse(ddl, chosen.Schema + "." + chosen.Table);
                    source = definition != null ? Describe(result) : result.Message ?? "its definition couldn't be read";
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Missing index script for {Table} goes without the table's definition", chosen.Table);
                source = "its definition couldn't be read: " + ex.Message;
            }

            (long Rows, DateTime AsOf)? size = null;
            try
            {
                size = await Task.Run(() => FetchRowCount(chosen));
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Missing index script for {Table} goes without the table's row count", chosen.Table);
            }

            if (viewer.IsDisposed) return;
            try
            {
                var advice = TableIndexAdvisor.Advise(indexes, definition, size?.Rows);
                viewer.Code = PlanScripts.WorkloadMissingIndexes(advice, source,
                    size is { } known ? "at its last table size collection, " + known.AsOf.ToAppTimeZone().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : null,
                    IncludeDefinition ? ddl ?? string.Empty : null);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Missing index advice for {Table} failed", chosen.Table);
            }
        }

        /// <summary>"the schema snapshot taken 2026-12-01 06:00", "SQL01 just now".</summary>
        private static string Describe(ObjectScriptResult result) =>
            result.Origin == ObjectScriptOrigin.Instance
                ? (result.SourceDescription ?? "the instance") + " just now"
                : result.SnapshotValidated is { } taken
                    ? "the schema snapshot taken " + taken.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                    : "the latest schema snapshot";

        private Suggestion Read(DataGridViewRow row)
        {
            if (Value(row, InstanceIDColumn) is not int instanceId || Value(row, DatabaseIDColumn) is not int databaseId) return null;
            if (Value(row, SchemaColumn) is not string schema || Value(row, TableColumn) is not string table) return null;

            var database = Value(row, DatabaseColumn) as string;
            var impact = Value(row, ImpactColumn) is { } value ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0;
            var index = PlanMissingIndex.FromDmv(database, schema, table, Value(row, EqualityColumn) as string, Value(row, InequalityColumn) as string,
                Value(row, IncludedColumn) as string, impact);
            return new Suggestion(instanceId, databaseId, database, schema, table, index);
        }

        private static object Value(DataGridViewRow row, string column) =>
            string.IsNullOrEmpty(column) || row.DataGridView?.Columns.Contains(column) != true ? null : row.Cells[column].Value.DBNullToNull();

        /// <summary>The table's rows at its latest table size collection, or null when it isn't collected - see dbo.TableRowCount_Get.</summary>
        private static (long Rows, DateTime AsOf)? FetchRowCount(Suggestion table)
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
}
