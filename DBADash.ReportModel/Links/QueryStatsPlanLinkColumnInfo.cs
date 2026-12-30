namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Opens the plan of a query stats row's plan shape: the one the collection captured with the statistics, or,
    /// where it captured none - past its cap, or with plan capture switched off - one fetched from the plan cache on
    /// the monitored instance, through messaging, and kept so it is there the next time.  Without messaging, a script
    /// that fetches it.
    ///
    /// For an ad hoc shape the plan is an example: every variant under the plan shape runs its operators, but its
    /// statement text and literal values are one variant's, so it opens titled as one.
    ///
    /// Used as a synthetic column (no matching column in the result), so the link shows its own header text on every
    /// row.  A row that ran under several plan shapes, or a rollup, has none to open.
    /// </summary>
    public class QueryStatsPlanLinkColumnInfo : LinkColumnInfo
    {
        public string StatementIDColumn { get; set; } = "PlanStatementID";

        public string PlanHashColumn { get; set; } = "PlanHash";

        /// <summary>
        /// Shown when the row has no one plan in <see cref="StatementIDColumn"/> and <see cref="PlanHashColumn"/>.  Null
        /// to do nothing, for columns whose own plan is only blank where the cell is.
        /// </summary>
        public string NoPlanMessage { get; set; } =
            "This row ran under more than one plan shape, so there is no one plan to open.  Click the Plans count to list them, and open each from there.";

        /// <summary>True to open the plan on its Missing Indexes tab, for a column that is about the suggestion.</summary>
        public bool OpenMissingIndexes { get; set; }
    }
}
