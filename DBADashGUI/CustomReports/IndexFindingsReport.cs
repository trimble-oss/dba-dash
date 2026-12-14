using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// What is worth looking at in the indexes, most important first, in one list - what the Missing, Duplicate and Unused
    /// Indexes reports find, with disabled and hypothetical indexes, large heaps, tables with many indexes, wide indexes
    /// and low fill factors from the index definitions.  See dbo.IndexFindings_Get for the rules.
    ///
    /// <para>The summary comes first - how many of each finding there are in all, as the list is limited to the top rows.
    /// Its links open <see cref="ListInstance"/> below it: the same procedure narrowed to one finding or priority, with the
    /// summary hidden.</para>
    /// </summary>
    internal class IndexFindingsReport
    {
        private const string ProcedureName = "IndexFindings_Get";

        private const string Description =
            "What is worth looking at in the indexes, most important first: unused, duplicate and missing indexes, disabled and hypothetical indexes, large heaps, heaps with a nonclustered primary key, tables with many indexes, wide clustered keys, wide indexes, non-unique clustered indexes and low fill factors.  From the IndexDefinitions, IndexUsage and MissingIndexes collections, all disabled by default - what isn't collected isn't found.  Scripts only, to review and run.";

        public static SystemReport Instance => Report(SummaryResult(withLinks: true));

        /// <summary>
        /// The findings of one kind or priority, opened from the summary.  The summary is still returned - the procedure's
        /// results are in a fixed order - but not shown.
        /// </summary>
        public static SystemReport ListInstance => Report(new CustomReportResult
        {
            ResultName = "Summary",
            ShowWithAllResults = false,
            Columns = SummaryResult(withLinks: false).Columns
        });

        private static SystemReport Report(CustomReportResult summary) => new()
        {
            SchemaName = "dbo",
            ProcedureName = ProcedureName,
            QualifiedProcedureName = "dbo." + ProcedureName,
            ReportVisibilityRole = "public",
            ReportName = "Index Findings",
            DefaultFolder = SystemReports.IndexesFolder,
            Description = Description,
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                DBADash.CollectionType.IndexDefinitions.ToString(),
                DBADash.CollectionType.IndexUsage.ToString(),
                DBADash.CollectionType.MissingIndexes.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = summary,
                [1] = FindingsResult()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                    new() { ParamName = "@MinDaysTracked", ParamType = "INT" },
                    new() { ParamName = "@MinSizeMB", ParamType = "INT" },
                    new() { ParamName = "@MinWritesPerDay", ParamType = "INT" },
                    new() { ParamName = "@HighSizeMB", ParamType = "INT" },
                    new() { ParamName = "@HighWritesPerDay", ParamType = "INT" },
                    new() { ParamName = "@MissingMinUses", ParamType = "BIGINT" },
                    new() { ParamName = "@MissingMinImpact", ParamType = "FLOAT" },
                    new() { ParamName = "@MissingTop", ParamType = "INT" },
                    new() { ParamName = "@HeapMinMB", ParamType = "INT" },
                    new() { ParamName = "@MaxNonclusteredIndexes", ParamType = "INT" },
                    new() { ParamName = "@MaxKeyColumns", ParamType = "INT" },
                    new() { ParamName = "@MaxColumns", ParamType = "INT" },
                    new() { ParamName = "@MaxClusteredKeyBytes", ParamType = "INT" },
                    new() { ParamName = "@LowFillFactor", ParamType = "INT" },
                    new() { ParamName = "@FillFactorMinMB", ParamType = "INT" },
                    new() { ParamName = "@Finding", ParamType = "VARCHAR" },
                    new() { ParamName = "@Priority", ParamType = "INT" },
                    new() { ParamName = "@Top", ParamType = "INT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@MinDaysTracked",
                    Name = "Unused if tracked for",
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
                    ParameterName = "@MinSizeMB",
                    Name = "Ignore indexes under",
                    PickerItems = new Dictionary<object, string>
                    {
                        [0] = "(Show all)",
                        [10] = "10 MB",
                        [100] = "100 MB",
                        [1024] = "1 GB",
                        [5120] = "5 GB",
                        [10240] = "10 GB",
                        [51200] = "50 GB",
                        [102400] = "100 GB"
                    },
                    DefaultValue = 100,
                    MenuBar = true,
                    DataType = typeof(int)
                },
                new()
                {
                    ParameterName = "@HighSizeMB",
                    Name = "High priority from",
                    PickerItems = new Dictionary<object, string>
                    {
                        [1024] = "1 GB",
                        [5120] = "5 GB",
                        [10240] = "10 GB",
                        [51200] = "50 GB",
                        [102400] = "100 GB"
                    },
                    DefaultValue = 10240,
                    MenuBar = true,
                    DataType = typeof(int)
                },
                new()
                {
                    ParameterName = "@Top",
                    Name = "Top",
                    PickerItems = new Dictionary<object, string>
                    {
                        [100] = "100",
                        [1000] = "1,000",
                        [10000] = "10,000"
                    },
                    DefaultValue = 1000,
                    MenuBar = true,
                    DataType = typeof(int)
                }
            }
        };

        /// <summary>
        /// The findings of the clicked kind and/or priority, in a panel below - carrying the thresholds the summary was run
        /// with, so the list holds what the summary counted (up to Top).
        /// </summary>
        private static SystemDrillDownLinkColumnInfo ListLink(string title, params (string Parameter, string Column)[] map)
        {
            var columnMap = new Dictionary<string, string>();
            foreach (var (parameter, column) in map) columnMap[parameter] = column;
            return new SystemDrillDownLinkColumnInfo
            {
                ReportFactory = () => ListInstance,
                DrillDownMode = DrillDownMode.ChildPanel,
                ColumnToParameterMap = columnMap,
                CarryUserParameters = true,
                ChildPanelTitle = title
            };
        }

        private static CustomReportResult SummaryResult(bool withLinks) => new()
        {
            ResultName = "Summary",
            Columns = new Dictionary<string, ColumnMetadata>
            {
                ["Priority"] = new ColumnMetadata { Visible = false },
                ["PriorityName"] = new ColumnMetadata
                {
                    DisplayIndex = 1,
                    Alias = "Priority",
                    Description = withLinks ? "Click to list every finding of this priority." : null,
                    Link = withLinks ? ListLink("{PriorityName} priority findings", ("@Priority", "Priority")) : null
                },
                ["Finding"] = new ColumnMetadata
                {
                    DisplayIndex = 2,
                    Description = withLinks ? "Click to list these findings, at any priority." : null,
                    Link = withLinks ? ListLink("{Finding}", ("@Finding", "Finding")) : null
                },
                ["Findings"] = new ColumnMetadata
                {
                    DisplayIndex = 3,
                    FormatString = "N0",
                    Description = "All of them - the findings list shows the first rows only." + (withLinks ? "  Click to list them." : ""),
                    Link = withLinks ? ListLink("{Finding} | {PriorityName}", ("@Finding", "Finding"), ("@Priority", "Priority")) : null
                },
                ["Instances"] = new ColumnMetadata { DisplayIndex = 4, FormatString = "N0" },
                ["Databases"] = new ColumnMetadata { DisplayIndex = 5, FormatString = "N0" },
                ["SizeMB"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Size (MB)", FormatString = "N1" },
                ["Description"] = new ColumnMetadata { DisplayIndex = 7 }
            }
        };

        private static CustomReportResult FindingsResult() => new()
        {
            ResultName = "Findings",
            Columns = new Dictionary<string, ColumnMetadata>
            {
                ["InstanceID"] = new ColumnMetadata { Visible = false },
                ["DatabaseID"] = new ColumnMetadata { Visible = false },
                ["object_id"] = new ColumnMetadata { Visible = false },
                ["Priority"] = new ColumnMetadata { Visible = false },
                ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                ["PriorityName"] = new ColumnMetadata
                {
                    DisplayIndex = 3,
                    Alias = "Priority",
                    Description = "High: a big or busy index costing writes and space for nothing, or a table that can't be used - see the High size and High writes/day parameters.  Medium: worth acting on after a look.  Low: worth knowing."
                },
                ["Finding"] = new ColumnMetadata { DisplayIndex = 4 },
                ["TableName"] = new ColumnMetadata
                {
                    DisplayIndex = 5,
                    Alias = "Table",
                    Description = "Click for the table's indexes in a panel below - their sizes and usage, with the table's script beside them, from its latest schema snapshot or the instance where there is none and messaging is enabled.  Ctrl+click opens them in a window.  A missing index's suggestions on the table follow the script, checked against its indexes; where the IndexDefinitions collection doesn't have its table, the script opens alone.",
                    // A missing index's table is found among the collected index definitions - none where IndexDefinitions isn't collected
                    Link = new TableIndexesLinkColumnInfo { WithMissingIndexes = true }
                },
                ["IndexName"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Index" },
                ["Detail"] = new ColumnMetadata { DisplayIndex = 7 },
                ["SizeMB"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Size (MB)", FormatString = "N1" },
                ["Rows"] = new ColumnMetadata { DisplayIndex = 9, FormatString = "N0" },
                ["Reads"] = new ColumnMetadata { DisplayIndex = 10, FormatString = "N0", Description = "Unused and rarely used indexes: seeks, scans and lookups since tracked, on every availability group replica collected." },
                ["Writes"] = new ColumnMetadata { DisplayIndex = 11, FormatString = "N0", Description = "Unused and rarely used indexes: inserts, updates and deletes that maintained it since tracked." },
                ["WritesPerDay"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Writes/Day", FormatString = "N0", Description = "Inserts, updates and deletes a day that maintained it since its usage was tracked, on every availability group replica.  Blank where the IndexUsage collection doesn't cover the database.  With its size, decides whether a finding is too small to list, and whether it is high priority." },
                ["EstimatedBenefit"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Est. Benefit", FormatString = "N0", Description = "Missing indexes: what the index would have saved in the last 7 days, by the optimizer's estimate - in its cost units, for ranking suggestions against each other.  See Missing Indexes." },
                ["Advice"] = new ColumnMetadata
                {
                    DisplayIndex = 14,
                    Description = "What it means and what to weigh before acting.  Click to view.",
                    Link = new TextLinkColumnInfo { TargetColumn = "Advice" }
                },
                ["Script"] = new ColumnMetadata
                {
                    DisplayIndex = 15,
                    Description = "A script to review and run - none where it needs a closer look first, as for a unique index or one a captured query names in a hint.  Script an index before dropping it, so it can be created again.  A missing index's opens as Missing Indexes' Create Index does: checked against the table's definition, from its latest schema snapshot or the instance, and its other suggestions in this list - with the existing index changed instead, where that would do.  Click to view.",
                    Link = new IndexFindingScriptLinkColumnInfo()
                },
                // A missing index's suggestion, for the Script link
                ["SchemaName"] = new ColumnMetadata { Visible = false },
                ["ObjectName"] = new ColumnMetadata { Visible = false },
                ["EqualityColumns"] = new ColumnMetadata { Visible = false },
                ["InequalityColumns"] = new ColumnMetadata { Visible = false },
                ["IncludedColumns"] = new ColumnMetadata { Visible = false },
                ["AvgImpact"] = new ColumnMetadata { Visible = false }
            }
        };
    }
}
