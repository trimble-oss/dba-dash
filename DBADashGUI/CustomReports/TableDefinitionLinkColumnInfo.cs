using DBADash.QueryPlan.Model;
using DBADashGUI.Viewers;
using System;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A table name that opens the table's script - with its indexes, constraints and triggers - read as the plan viewer's
    /// Tables tab reads it: the latest schema snapshot, or the instance through the DBA Dash service where there is none or it is old.
    /// That can take a moment, so the viewer opens at once under a note that the definition is being read, and the script
    /// replaces it when it's in.  Its toolbar says how current the script is and can get it from the instance (<see cref="TableScriptLoader"/>).
    /// </summary>
    public class TableDefinitionLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceIDColumn { get; set; } = "InstanceID";
        public string DatabaseColumn { get; set; } = "Database";
        public string SchemaColumn { get; set; } = "SchemaName";
        public string TableColumn { get; set; } = "ObjectName";

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            if (Value(row, InstanceIDColumn) is not int instanceId || Value(row, DatabaseColumn) is not string database ||
                Value(row, SchemaColumn) is not string schema || Value(row, TableColumn) is not string table)
            {
                return;
            }

            var name = schema + "." + table;
            CodeViewer viewer;
            try
            {
                viewer = CommonShared.ShowCodeViewer(PendingScript(name), "Table - " + name);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
                return;
            }

            var request = new ObjectScriptRequest(database, schema, table);
            _ = new TableScriptLoader(viewer.ToolBar, script => viewer.Code = script)
                .LoadAsync(fromInstance => ScriptAsync(instanceId, request, fromInstance), PendingScript(name));
        }

        /// <summary>What to show while the definition of <paramref name="name"/> (schema.table) is read.</summary>
        internal static string PendingScript(string name) => $"/* Reading the definition of {Commented(name)} - it appears here when it's in. */\n";

        /// <summary>The table's script, or a comment saying why there is none.</summary>
        /// <param name="fromInstance">True to script it from the instance, however new the schema snapshot is.</param>
        internal static async Task<TableScript> ScriptAsync(int instanceId, ObjectScriptRequest request, bool fromInstance)
        {
            var definition = await TableDefinitionRead.GetAsync(instanceId, request, fromInstance);
            return new TableScript(definition.HasDefinition
                ? $"/* From {Commented(definition.Source)}. */\n" + PlanScripts.TableDefinition(definition.Result.Ddl, request.Database)
                : $"/* {Commented(request.ToString())} can't be scripted.  {Commented(definition.Missing)} */\n", definition);
        }

        /// <summary>Text for a block comment, which it can't end or nest.</summary>
        private static string Commented(string text) => text.Replace("*/", "* /").Replace("/*", "/ *");

        private static object Value(DataGridViewRow row, string column) =>
            string.IsNullOrEmpty(column) || row.DataGridView?.Columns.Contains(column) != true ? null : row.Cells[column].Value.DBNullToNull();
    }
}
