namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The Query Stats report's Create Index link: a missing index suggestion's script, weighed against the table's
    /// indexes and the table's other suggestions in the grid the way the plan viewer weighs a plan's
    /// (the plan viewer's advice).  The one clicked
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
    /// current the definition is and can get it from the instance.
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
    }
}
