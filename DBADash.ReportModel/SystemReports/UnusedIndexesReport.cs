using DBADashGUI.SchemaCompare;
using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Nonclustered indexes that aren't read - from the IndexDefinitions collection (which indexes there are) and the
    /// IndexUsage collection (how each has been used, added up across restarts and availability group replicas).  See
    /// dbo.UnusedIndexes_Get for the rules.
    ///
    /// <para>The second result is how far each database's usage is tracked, as one not tracked long enough has nothing
    /// listed.</para>
    /// </summary>
    public class UnusedIndexesReport
    {
        private const string ProcedureName = "UnusedIndexes_Get";

        public static SystemReport Instance => new()
        {
            SchemaName = "dbo",
            ProcedureName = ProcedureName,
            QualifiedProcedureName = "dbo." + ProcedureName,
            ReportVisibilityRole = "public",
            ReportName = "Unused Indexes",
            DefaultFolder = SystemReports.IndexesFolder,
            Description =
                "Nonclustered indexes that aren't read, but are maintained by every write to their table.  Needs the IndexDefinitions collection (daily suggested) and the IndexUsage collection (hourly suggested), both disabled by default.  Usage is added up across restarts and availability group replicas.",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { DBADash.CollectionType.IndexUsage.ToString(), DBADash.CollectionType.IndexDefinitions.ToString() },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Unused Indexes",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["object_id"] = new ColumnMetadata { Visible = false },
                        ["SchemaName"] = new ColumnMetadata { Visible = false },
                        ["ObjectName"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["TableName"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Alias = "Table",
                            Description = "Click for the table's indexes in a panel below - their sizes and usage, with the table's script beside them, from its latest schema snapshot or the instance where there is none and messaging is enabled.  Ctrl+click opens them in a window.",
                            Link = new TableIndexesLinkColumnInfo()
                        },
                        ["Kind"] = new ColumnMetadata
                        {
                            DisplayIndex = 4,
                            Description = "Unused: not read since its usage has been tracked.  Rarely used: shown with Include rarely used - read fewer times than the days tracked, and written more often than read."
                        },
                        ["IndexName"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Index" },
                        ["IndexType"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Type" },
                        ["IndexKeys"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Keys" },
                        ["IndexIncludes"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Includes" },
                        ["IndexFilter"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Filter" },
                        ["IndexUnique"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Unique", Description = "Unique indexes are hidden unless included: one enforces uniqueness without being read, so it has no drop script." },
                        ["IndexSizeMB"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Size (MB)", FormatString = "N1" },
                        ["Rows"] = new ColumnMetadata { DisplayIndex = 12, FormatString = "N0" },
                        ["Reads"] = new ColumnMetadata { DisplayIndex = 13, FormatString = "N0", Description = "Seeks, scans and lookups since tracked - on every availability group replica collected." },
                        ["Writes"] = new ColumnMetadata { DisplayIndex = 14, FormatString = "N0", Description = "Inserts, updates and deletes that maintained it since tracked - the cost of keeping it." },
                        ["Seeks"] = new ColumnMetadata { DisplayIndex = 15, FormatString = "N0" },
                        ["Scans"] = new ColumnMetadata { DisplayIndex = 16, FormatString = "N0" },
                        ["Lookups"] = new ColumnMetadata { DisplayIndex = 17, FormatString = "N0" },
                        ["LastRead"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Last Read", Description = "The latest read ever collected, before tracking started included.  UTC." },
                        ["LastWrite"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Last Write", Description = "UTC" },
                        ["TrackedSince"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Tracked Since", Description = "Usage is known from here without a break - from when the database was first collected, or the index was first seen if later.  UTC." },
                        ["DaysTracked"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Days Tracked", FormatString = "N1" },
                        ["Replicas"] = new ColumnMetadata { DisplayIndex = 22, Description = "Availability group replicas of the database - 1 if it isn't in one." },
                        ["ReplicasCollected"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Replicas Collected", Description = "Replicas whose usage is collected.  Reads on the others aren't known." },
                        ["PlanQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 24,
                            Alias = "Plan Queries",
                            FormatString = "N0",
                            Description = "Statements, on any availability group replica, whose plans captured by the Query Stats collection read the index - for an unused index, ones that ran before its usage was tracked, or where reads aren't collected.  Blank where none did: Query Stats only captures the plans of the heaviest queries."
                        },
                        ["HintedQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 25,
                            Alias = "Hinted Queries",
                            FormatString = "N0",
                            Description = "Captured statements that name the index in a hint: an INDEX hint, which fails once the index is gone, or FORCESEEK, which fails where no other index can be sought.  No drop script where there are any."
                        },
                        ["LastHintedRun"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Last Hinted Run", Description = "When the last of the queries hinting it was last seen to run.  UTC." },
                        ["Advice"] = new ColumnMetadata
                        {
                            DisplayIndex = 27,
                            Description = "What to weigh before dropping it.  Click to view.",
                            Link = new TextLinkColumnInfo { TargetColumn = "Advice" }
                        },
                        ["DropScript"] = new ColumnMetadata
                        {
                            DisplayIndex = 28,
                            Alias = "Drop Script",
                            Description = "A script to drop the index, to review and run - not for a unique index, or one a captured query names in a hint.  Script the index first, so it can be created again.  Click to view.",
                            Link = new TextLinkColumnInfo { TargetColumn = "DropScript", TextHandling = CodeEditorModes.SQL }
                        },
                        ["UsageCollected"] = new ColumnMetadata { DisplayIndex = 29, Alias = "Usage Collected", Description = "When the usage was last collected - the earliest of the replicas.  UTC." },
                        ["DefinitionsCollected"] = new ColumnMetadata { DisplayIndex = 30, Alias = "Definitions Collected", Description = "When the database's index definitions were last known to be current.  UTC." }
                    }
                },
                [1] = new CustomReportResult
                {
                    ResultName = "Databases",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["Status"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Description = "Tracked: listed once tracked for the minimum days.  Usage not collected: enable the IndexUsage collection, or include the database in the connection's IndexDatabases.  Index definitions not collected: enable the IndexDefinitions collection - without it there is nothing to say which indexes there are."
                        },
                        ["TrackedSince"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Tracked Since", Description = "UTC" },
                        ["DaysTracked"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Days Tracked", FormatString = "N1" },
                        ["UsageCollected"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Usage Collected", Description = "UTC" },
                        ["DefinitionsCollected"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Definitions Collected", Description = "UTC" },
                        ["Replicas"] = new ColumnMetadata { DisplayIndex = 8 },
                        ["ReplicasCollected"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Replicas Collected" }
                    }
                }
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                    new() { ParamName = "@MinDaysTracked", ParamType = "INT" },
                    new() { ParamName = "@IncludeRarelyUsed", ParamType = "BIT" },
                    new() { ParamName = "@IncludeUnique", ParamType = "BIT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@MinDaysTracked",
                    Name = "Tracked for",
                    PickerItems = new Dictionary<object, string>
                    {
                        [1] = "1 day",
                        [7] = "7 days",
                        [14] = "14 days",
                        [30] = "30 days",
                        [90] = "90 days"
                    },
                    DefaultValue = 7,
                    MenuBar = true,
                    DataType = typeof(int)
                },
                new()
                {
                    ParameterName = "@IncludeRarelyUsed",
                    Name = "Show",
                    PickerItems = new Dictionary<object, string>
                    {
                        [false] = "Unused",
                        [true] = "Include rarely used"
                    },
                    DefaultValue = false,
                    MenuBar = true,
                    DataType = typeof(bool)
                },
                new()
                {
                    // A unique index enforces uniqueness without being read, so it is rarely one to drop - noise by default
                    ParameterName = "@IncludeUnique",
                    Name = "Unique indexes",
                    PickerItems = new Dictionary<object, string>
                    {
                        [false] = "Hide",
                        [true] = "Include"
                    },
                    DefaultValue = false,
                    MenuBar = true,
                    DataType = typeof(bool)
                }
            }
        };
    }
}
