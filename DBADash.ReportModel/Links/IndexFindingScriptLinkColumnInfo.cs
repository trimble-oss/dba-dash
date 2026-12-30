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
    }
}
