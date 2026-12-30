using DBADashGUI.SchemaCompare;
using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Indexes that duplicate others on the same table - exact duplicates, indexes covered by a wider one, nonclustered
    /// indexes keyed as the clustered index and, optionally, indexes sharing a leading key column - from the IndexDefinitions
    /// collection.  See dbo.DuplicateIndexes_Get for the rules.
    ///
    /// <para>Each row is the index that could go and the index that makes it redundant, with a drop script where it isn't a
    /// constraint.  The second result is how the collection went for each database, as one skipped or failing shows no
    /// duplicates.</para>
    /// </summary>
    public class DuplicateIndexesReport
    {
        private const string ProcedureName = "DuplicateIndexes_Get";

        public static SystemReport Instance => new()
        {
            SchemaName = "dbo",
            ProcedureName = ProcedureName,
            QualifiedProcedureName = "dbo." + ProcedureName,
            ReportVisibilityRole = "public",
            ReportName = "Duplicate Indexes",
            DefaultFolder = SystemReports.IndexesFolder,
            Description =
                "Indexes that duplicate others on the same table: exact duplicates, indexes covered by a wider one, and nonclustered indexes keyed as the clustered index.  Collected by the IndexDefinitions collection, which visits every database and is disabled by default - daily is the suggested schedule.",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { DBADash.CollectionType.IndexDefinitions.ToString() },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Duplicate Indexes",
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
                            Description = "Exact duplicate: the same keys and filter, and the same columns held - an included clustered key column, which every nonclustered index holds anyway, makes no difference.  Covered by a wider index: the other's key starts with this one's and it holds every column this one does.  Covered, but unique: as covered, but this one enforces uniqueness the other doesn't.  Same keys as clustered: keyed as the clustered index.  Same leading key column: shown with Include overlapping - often one index could serve both.  Every kind needs the same filter: a filtered index beside an unfiltered one, or two filtered differently, are a deliberate choice and not shown."
                        },
                        ["IndexName"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Index", Description = "The index that could go." },
                        ["IndexKeys"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Keys", Description = "Its key columns, in order." },
                        ["IndexIncludes"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Includes", Description = "Its included columns, by name." },
                        ["IndexFilter"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Filter" },
                        ["IndexSizeMB"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Size (MB)", FormatString = "N1", Description = "Space it uses - what dropping it saves, along with the work of maintaining it on every write." },
                        ["IndexUnique"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Unique" },
                        ["IndexConstraint"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Constraint", Description = "The constraint it is the index of - dropped with ALTER TABLE ... DROP CONSTRAINT rather than DROP INDEX." },
                        ["OtherIndexName"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Other Index", Description = "The index that makes it redundant." },
                        ["OtherIndexType"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Other Type" },
                        ["OtherIndexKeys"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Other Keys" },
                        ["OtherIndexIncludes"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Other Includes" },
                        ["OtherIndexFilter"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Other Filter" },
                        ["OtherIndexSizeMB"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Other Size (MB)", FormatString = "N1" },
                        ["Rows"] = new ColumnMetadata { DisplayIndex = 18, FormatString = "N0" },
                        ["PlanQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 19,
                            Alias = "Plan Queries",
                            FormatString = "N0",
                            Description = "Statements, on any availability group replica, whose plans captured by the Query Stats collection read this index.  Blank where none did: Query Stats only captures the plans of the heaviest queries."
                        },
                        ["HintedQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 20,
                            Alias = "Hinted Queries",
                            FormatString = "N0",
                            Description = "Captured statements that name this index in a hint: an INDEX hint, which fails once the index is gone, or FORCESEEK, which fails where no other index can be sought.  No drop script where there are any."
                        },
                        ["LastHintedRun"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Last Hinted Run", Description = "When the last of the queries hinting it was last seen to run.  UTC." },
                        ["Advice"] = new ColumnMetadata
                        {
                            DisplayIndex = 22,
                            Description = "Why it is redundant, and what to weigh.  Click to view.",
                            Link = new TextLinkColumnInfo { TargetColumn = "Advice" }
                        },
                        ["DropScript"] = new ColumnMetadata
                        {
                            DisplayIndex = 23,
                            Alias = "Drop Script",
                            Description = "A script to drop the index, to review and run - not for constraints, an index that enforces uniqueness the other doesn't, or one a captured query names in a hint.  A query the Query Stats collection hasn't captured can name it too: one that does fails once it is gone.  Click to view.",
                            Link = new TextLinkColumnInfo { TargetColumn = "DropScript", TextHandling = CodeEditorModes.SQL }
                        },
                        ["IndexFirstSeen"] = new ColumnMetadata { DisplayIndex = 24, Alias = "First Seen", Description = "When the collection first saw the index.  UTC." },
                        ["Collected"] = new ColumnMetadata { DisplayIndex = 25, Description = "When the database's index definitions were last known to be current.  UTC." }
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
                            Description = "How the latest visit went.  Collected: definitions read and stored.  Unchanged: read, and the same as stored.  Skipped - too many indexes: more than the collection reads from one database (IndexDefinitionsMaxIndexesPerDatabase in the service config).  Error: see the message - a lock waited on too long, a timeout, no access."
                        },
                        ["StatusMessage"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Message", Link = new TextLinkColumnInfo { TargetColumn = "StatusMessage" } },
                        ["Indexes"] = new ColumnMetadata { DisplayIndex = 5, FormatString = "N0" },
                        ["LastVisited"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Last Visited", Description = "UTC" },
                        ["Collected"] = new ColumnMetadata { DisplayIndex = 7, Description = "When the definitions stored were last known to be current.  UTC." },
                        ["LastChanged"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Last Changed", Description = "When the database's indexes last changed - created, dropped or altered.  UTC." },
                        ["DurationMs"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Duration (ms)", FormatString = "N0", Description = "How long reading the database took." }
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
                    new() { ParamName = "@IncludeOverlapping", ParamType = "BIT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@IncludeOverlapping",
                    Name = "Show",
                    PickerItems = new Dictionary<object, string>
                    {
                        [false] = "Duplicates",
                        [true] = "Include overlapping"
                    },
                    DefaultValue = false,
                    MenuBar = true,
                    DataType = typeof(bool)
                }
            }
        };
    }
}
