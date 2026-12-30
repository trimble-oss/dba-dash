namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A table name that opens the table's script - with its indexes, constraints and triggers - read as the plan viewer's
    /// Tables tab reads it: the latest schema snapshot, or the instance through the DBA Dash service where there is none or it is old.
    /// That can take a moment, so the viewer opens at once under a note that the definition is being read, and the script
    /// replaces it when it's in.  Its toolbar says how current the script is and can get it from the instance.
    /// </summary>
    public class TableDefinitionLinkColumnInfo : LinkColumnInfo
    {
        public string InstanceIDColumn { get; set; } = "InstanceID";
        public string DatabaseColumn { get; set; } = "Database";
        public string SchemaColumn { get; set; } = "SchemaName";
        public string TableColumn { get; set; } = "ObjectName";
    }
}
