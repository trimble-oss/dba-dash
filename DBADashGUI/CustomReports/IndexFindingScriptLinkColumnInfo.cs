using DBADashGUI.SchemaCompare;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The Index Findings report's Script link.  A missing index's opens as the Missing Indexes report's Create Index link
    /// does (<see cref="MissingIndexScriptLinkColumnInfo"/>): checked against the table's definition and its other
    /// suggestions in the list, with the scripts to change an existing index instead - so the advice is worked out in one
    /// place, the plan viewer's.  Any other finding's script opens as it is.
    /// </summary>
    public class IndexFindingScriptLinkColumnInfo : LinkColumnInfo
    {
        public string ScriptColumn { get; set; } = "Script";

        public string EqualityColumn { get; set; } = "EqualityColumns";

        public string InequalityColumn { get; set; } = "InequalityColumns";

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            // A suggestion always has equality or inequality columns; no other finding has either
            if (HasValue(row, EqualityColumn) || HasValue(row, InequalityColumn))
            {
                new MissingIndexScriptLinkColumnInfo { ImpactColumn = "AvgImpact", EqualityColumn = EqualityColumn, InequalityColumn = InequalityColumn }
                    .Navigate(context, row, selectedTableIndex, sender);
            }
            else
            {
                new TextLinkColumnInfo { TargetColumn = ScriptColumn, TextHandling = CodeEditor.CodeEditorModes.SQL }
                    .Navigate(context, row, selectedTableIndex, sender);
            }
        }

        private static bool HasValue(DataGridViewRow row, string column) =>
            row.DataGridView?.Columns.Contains(column) == true && row.Cells[column].Value.DBNullToNull() is string { Length: > 0 };
    }
}
