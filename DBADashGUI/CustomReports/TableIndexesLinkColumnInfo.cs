using System.Collections.Generic;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A table name that opens the table's indexes in a panel below - their sizes and usage, with the table's script beside
    /// them (<see cref="TableIndexesView"/>) - so every index report opens a table the same way.  Ctrl+click opens it in a
    /// window instead.
    ///
    /// <para>With <see cref="WithMissingIndexes"/>, the table's suggestions in the grid follow its script, checked against
    /// its indexes, as Missing Indexes' Create Index link checks them.  Where the IndexDefinitions collection doesn't have
    /// the table there is no grid to show: the script opens alone, in a window.</para>
    /// </summary>
    public class TableIndexesLinkColumnInfo : BaseDrillDownLinkColumnInfo
    {
        public TableIndexesLinkColumnInfo()
        {
            DrillDownMode = DrillDownMode.ChildPanel;
            ColumnToParameterMap = new Dictionary<string, string>
            {
                { "@InstanceID", "InstanceID" },
                { "@DatabaseID", "DatabaseID" },
                { "@object_id", "object_id" }
            };
            ChildPanelTitle = "{Instance} | {Database} | {TableName}";
        }

        /// <summary>True for a grid of missing index suggestions: the table's follow its script.</summary>
        public bool WithMissingIndexes { get; set; }

        /// <summary>The column with a suggestion's average impact, with <see cref="WithMissingIndexes"/>.</summary>
        public string ImpactColumn { get; set; } = "AvgImpact";

        /// <summary>The suggestions of the table being opened, for <see cref="GetReport"/> - set only while it opens.</summary>
        private MissingIndexTable opening;

        public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
        {
            var suggestions = WithMissingIndexes ? new MissingIndexScriptLinkColumnInfo { IncludeDefinition = true, ImpactColumn = ImpactColumn } : null;
            var missingIndexes = suggestions?.TableOf(row);

            // The indexes aren't collected for the table: its script alone, as the reports opened it before
            if (row.DataGridView?.Columns.Contains("object_id") != true || row.Cells["object_id"].Value.DBNullToNull() == null)
            {
                if (missingIndexes != null) suggestions.Navigate(context, row, selectedTableIndex, sender);
                else new TableDefinitionLinkColumnInfo().Navigate(context, row, selectedTableIndex, sender);
                return;
            }

            opening = missingIndexes;
            try
            {
                base.Navigate(context, row, selectedTableIndex, sender);
            }
            finally
            {
                opening = null;
            }
        }

        protected override CustomReport GetReport(DBADashContext context) =>
            opening != null ? TableIndexesReport.For(opening) : TableIndexesReport.Instance;
    }
}
