using DBADash.QueryPlan.Model;
using DBADashGUI.Viewers;
using System;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A table name that opens the table's script - with its indexes, constraints and triggers - read as the plan viewer's
    /// Tables tab reads it: the latest schema snapshot, or the instance through the DBA Dash service where there is none.
    /// That can take a moment, so the viewer opens at once under a note that the definition is being read, and the script
    /// replaces it when it's in.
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
                viewer = CommonShared.ShowCodeViewer($"/* Reading the definition of {Commented(name)} - it appears here when it's in. */\n", "Table - " + name);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
                return;
            }

            _ = ShowAsync(viewer, instanceId, new ObjectScriptRequest(database, schema, table));
        }

        /// <summary>Reads the definition and puts it in the viewer - unless the reader has closed it meanwhile.</summary>
        private static async Task ShowAsync(CodeViewer viewer, int instanceId, ObjectScriptRequest request)
        {
            string script;
            try
            {
                var context = CommonData.Instances?.Rows.Cast<DataRow>().Any(r => r.Field<int>("InstanceID") == instanceId) == true
                    ? CommonData.GetDBADashContext(instanceId)
                    : null;
                if (RepositoryObjectScriptSource.Create(context) is not { } definitions)
                {
                    script = $"/* {Commented(request.ToString())} can't be scripted: its instance is no longer listed. */\n";
                }
                else
                {
                    var result = await definitions.GetAsync(request, false, CancellationToken.None);
                    script = string.IsNullOrWhiteSpace(result.Ddl)
                        ? $"/* {Commented(result.Message ?? $"{request} couldn't be scripted.")} */\n"
                        : $"/* From {Commented(Describe(result))}. */\n" + PlanScripts.TableDefinition(result.Ddl, request.Database);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Definition of {Table} couldn't be read", request.Name);
                script = $"/* {Commented(request.ToString())} couldn't be scripted: {Commented(ex.Message)} */\n";
            }

            if (viewer.IsDisposed) return;
            viewer.Code = script;
        }

        /// <summary>"the schema snapshot taken 2026-12-01 06:00", "SQL01 just now".</summary>
        private static string Describe(ObjectScriptResult result) =>
            result.Origin == ObjectScriptOrigin.Instance
                ? (result.SourceDescription ?? "the instance") + " just now"
                : result.SnapshotValidated is { } taken
                    ? "the schema snapshot taken " + taken.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                    : "the latest schema snapshot";

        /// <summary>Text for a block comment, which it can't end or nest.</summary>
        private static string Commented(string text) => text.Replace("*/", "* /").Replace("/*", "/ *");

        private static object Value(DataGridViewRow row, string column) =>
            string.IsNullOrEmpty(column) || row.DataGridView?.Columns.Contains(column) != true ? null : row.Cells[column].Value.DBNullToNull();
    }
}
