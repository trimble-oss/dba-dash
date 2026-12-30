using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A table name that opens the table's indexes in a panel below - their sizes and usage, with the table's script beside
    /// them (the <see cref="TableIndexesReport"/> report) - so every index report opens a table the same way.  Ctrl+click opens it in a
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
    }
}
