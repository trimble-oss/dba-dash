using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The indexes of one table with their sizes, from the IndexDefinitions collection, and their usage where the
    /// IndexUsage collection is enabled - see dbo.TableIndexes_Get - with the table's script beside them
    /// (<see cref="TableIndexesView"/>).  Opened from a table in the Table Size report and the index reports
    /// (<see cref="TableIndexesLinkColumnInfo"/>), and the second result of the Table Size History report.  Not listed
    /// with the system reports: it needs a table.
    /// </summary>
    internal class TableIndexesReport
    {
        private const string ProcedureName = "TableIndexes_Get";

        public static SystemReport Instance => Configure(new SystemReport());

        /// <summary>Opened from a missing index suggestion: the script beside the grid has the table's suggestions after it.</summary>
        public static SystemReport For(MissingIndexTable missingIndexes) =>
            Configure(new TableIndexesSystemReport { MissingIndexes = missingIndexes });

        private static SystemReport Configure(SystemReport report)
        {
            report.SchemaName = "dbo";
            report.ProcedureName = ProcedureName;
            report.QualifiedProcedureName = "dbo." + ProcedureName;
            report.ReportName = "Table Indexes";
            report.Description = "The indexes of a table with their sizes, from the IndexDefinitions collection, and how each has been used where the IndexUsage collection is enabled - with the table's script beside them.";
            report.CanEditReport = false;
            report.ViewType = typeof(TableIndexesView);
            report.TriggerCollectionTypes = new List<string> { DBADash.CollectionType.IndexDefinitions.ToString(), DBADash.CollectionType.IndexUsage.ToString() };
            report.CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = Result()
            };
            report.Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                    new() { ParamName = "@object_id", ParamType = "INT" }
                }
            };
            return report;
        }

        /// <summary>The result's columns - shared with the Table Size History report, which returns the same result second</summary>
        public static CustomReportResult Result() => new()
        {
            ResultName = "Indexes",
            Columns = new Dictionary<string, ColumnMetadata>
            {
                ["InstanceID"] = new ColumnMetadata { Visible = false },
                ["DatabaseID"] = new ColumnMetadata { Visible = false },
                ["Instance"] = new ColumnMetadata { DisplayIndex = 1, Visible = false },
                ["Database"] = new ColumnMetadata { DisplayIndex = 2, Visible = false },
                ["TableName"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Table", Visible = false },
                ["IndexName"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Index" },
                ["IndexType"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Type" },
                ["IndexConstraint"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Constraint", Description = "Primary key, unique constraint, or a unique index" },
                ["IndexKeys"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Keys" },
                ["IndexIncludes"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Includes" },
                ["IndexFilter"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Filter" },
                ["Rows"] = new ColumnMetadata { DisplayIndex = 10, FormatString = "N0" },
                ["Reserved_KB"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Reserved KB", FormatString = "N0" },
                ["Used_KB"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Used KB", FormatString = "N0" },
                ["PctOfTable"] = new ColumnMetadata { DisplayIndex = 13, Alias = "% of Table", FormatString = "P1", Description = "Share of the table's used space" },
                ["Compression"] = new ColumnMetadata { DisplayIndex = 14 },
                ["Partitions"] = new ColumnMetadata { DisplayIndex = 15, FormatString = "N0" },
                ["FillFactor"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Fill Factor" },
                ["IsDisabled"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Disabled" },
                ["Reads"] = new ColumnMetadata { DisplayIndex = 18, FormatString = "N0", Description = "Seeks, scans and lookups since usage tracked - on every availability group replica collected.  Blank where the IndexUsage collection isn't enabled." },
                ["Writes"] = new ColumnMetadata { DisplayIndex = 19, FormatString = "N0", Description = "Inserts, updates and deletes that maintained it since usage tracked.  Blank where the IndexUsage collection isn't enabled." },
                ["Seeks"] = new ColumnMetadata { DisplayIndex = 20, FormatString = "N0" },
                ["Scans"] = new ColumnMetadata { DisplayIndex = 21, FormatString = "N0" },
                ["Lookups"] = new ColumnMetadata { DisplayIndex = 22, FormatString = "N0" },
                ["LastRead"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Last Read", Description = "UTC" },
                ["LastWrite"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Last Write", Description = "UTC" },
                ["PlanQueries"] = new ColumnMetadata
                {
                    DisplayIndex = 25,
                    Alias = "Plan Queries",
                    FormatString = "N0",
                    Description = "Statements on this instance whose plans, captured by the Query Stats collection, read the index.  Click to list them with their CPU.  Blank where none did - Query Stats only captures the plans of the heaviest queries, and may not be enabled.",
                    Link = new DrillDownLinkColumnInfo
                    {
                        DrillDownMode = DrillDownMode.NewWindow,
                        ReportProcedureName = "QueryStats_Get",
                        ColumnToParameterMap = new Dictionary<string, string>
                        {
                            { "@InstanceID", "InstanceID" },
                            { "@PlanIndexID", "PlanIndexID" }
                        }
                    }
                },
                ["PlanIndexID"] = new ColumnMetadata { Visible = false },
                ["HintedQueries"] = new ColumnMetadata
                {
                    DisplayIndex = 26,
                    Alias = "Hinted Queries",
                    FormatString = "N0",
                    Description = "Captured statements, on any availability group replica, that name the index in a hint: an INDEX hint, which fails once the index is gone, or FORCESEEK, which fails where no other index can be sought.  Change them before dropping it."
                },
                ["LastHintedRun"] = new ColumnMetadata { DisplayIndex = 27, Alias = "Last Hinted Run", Description = "When the last of the queries hinting it was last seen to run.  UTC." },
                ["UsageTrackedSince"] = new ColumnMetadata { DisplayIndex = 28, Alias = "Usage Tracked Since", Description = "Usage is known from here without a break - for the database, so from First Seen for an index created since.  UTC." },
                ["Replicas"] = new ColumnMetadata { DisplayIndex = 29, Visible = false, Description = "Availability group replicas of the database - 1 if it isn't in one." },
                ["ReplicasCollected"] = new ColumnMetadata { DisplayIndex = 30, Alias = "Replicas Collected", Visible = false, Description = "Replicas whose usage is collected.  Reads on the others aren't known." },
                ["FirstSeen"] = new ColumnMetadata { DisplayIndex = 31, Alias = "First Seen", Description = "When the IndexDefinitions collection first saw the index.  UTC." },
                ["DefinitionsCollected"] = new ColumnMetadata { DisplayIndex = 32, Alias = "Definitions Collected", Description = "When the sizes and definitions were last known to be current.  UTC." },
                // The table's names apart, for the script beside the grid: a name can hold a dot
                ["SchemaName"] = new ColumnMetadata { Visible = false },
                ["ObjectName"] = new ColumnMetadata { Visible = false }
            }
        };
    }
}
