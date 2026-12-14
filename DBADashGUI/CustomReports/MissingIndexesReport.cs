using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The missing indexes the MissingIndexes collection reads from the DMVs, ranked by what they would have saved in the
    /// window - see dbo.MissingIndexes_Get.
    ///
    /// <para>The DMV's figures are cumulative since the instance started.  The collection diffs them into days, so the
    /// window's figures are what was wanted in it whatever restarts it spans, and the DMV's own are shown beside them as
    /// "since start".  A suggestion is the same row as one read from a Query Stats plan, so the Plan Queries link lists
    /// the statements whose captured plans wanted it, and on SQL 2019 and later the second result lists the queries the
    /// instance itself recorded, by query hash.</para>
    ///
    /// <para>The Create Index and Table links are the Query Stats report's: each suggestion's script checked against the
    /// table's existing indexes and its other suggestions here.</para>
    /// </summary>
    internal class MissingIndexesReport
    {
        private const string ProcedureName = "MissingIndexes_Get";

        public static SystemReport Instance => new()
        {
            SchemaName = "dbo",
            ProcedureName = ProcedureName,
            QualifiedProcedureName = "dbo." + ProcedureName,
            ReportVisibilityRole = "public",
            ReportName = "Missing Indexes",
            DefaultFolder = SystemReports.IndexesFolder,
            Description =
                "Missing index suggestions from the DMVs, ranked by the estimated cost they would have saved in the window.  Collected by the MissingIndexes collection, which is disabled by default - every hour is the suggested schedule.",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { DBADash.CollectionType.MissingIndexes.ToString() },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Missing Indexes",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["MissingIndexID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["SchemaName"] = new ColumnMetadata { Visible = false },
                        ["ObjectName"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["TableName"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Alias = "Table",
                            Link = new TableIndexesLinkColumnInfo { WithMissingIndexes = true },
                            Description = "Click for the table's indexes in a panel below - their sizes and usage, with the table's script beside them, from its latest schema snapshot or the instance - and its suggestions in this list after the script, in comments, checked against its indexes.  Ctrl+click opens them in a window.  Where the IndexDefinitions collection doesn't have the table, the script opens alone."
                        },
                        ["EqualityColumns"] = new ColumnMetadata
                        {
                            DisplayIndex = 4,
                            Alias = "Equality Columns",
                            Description = "Columns the queries compared with =.  The first columns of the index's key."
                        },
                        ["InequalityColumns"] = new ColumnMetadata
                        {
                            DisplayIndex = 5,
                            Alias = "Inequality Columns",
                            Description = "Columns the queries compared any other way - a range, <>, IS NOT NULL.  Key columns after the equality columns."
                        },
                        ["IncludedColumns"] = new ColumnMetadata
                        {
                            DisplayIndex = 6,
                            Alias = "Included Columns",
                            Description = "Columns the queries read but did not filter on.  Included so the index covers the queries, at the cost of its size."
                        },
                        ["EstimatedBenefit"] = new ColumnMetadata
                        {
                            DisplayIndex = 7,
                            Alias = "Est. Benefit",
                            FormatString = "N0",
                            Description = "What the index would have saved in the window, by the optimizer's estimate: the estimated cost of each query that wanted it, weighted by the impact it gave, added up.  In the optimizer's cost units, so for ranking suggestions against each other rather than as a time.  Whole UTC days.  Sorted by this.  Blank where it wasn't wanted in the window."
                        },
                        ["Uses"] = new ColumnMetadata
                        {
                            DisplayIndex = 8,
                            FormatString = "N0",
                            Description = "Seeks and scans the index would have been used for in the window - compiles and executions of queries that wanted it."
                        },
                        ["UserSeeks"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Seeks", FormatString = "N0", Description = "Uses that would have been seeks." },
                        ["UserScans"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Scans", FormatString = "N0", Description = "Uses that would have been scans." },
                        ["AvgQueryCost"] = new ColumnMetadata
                        {
                            DisplayIndex = 11,
                            Alias = "Avg Query Cost",
                            FormatString = "N2",
                            Description = "The average estimated cost of the queries that wanted the index, in the window - the cost the index would reduce."
                        },
                        ["AvgImpact"] = new ColumnMetadata
                        {
                            DisplayIndex = 12,
                            Alias = "Avg Impact %",
                            FormatString = "N1",
                            Description = "How much cheaper the queries would be with the index, by the optimizer's estimate, on average: in the window where it was wanted in it, since the instance started otherwise.  Weigh it against Uses and Avg Query Cost - a high impact on a cheap, rare query is worth little."
                        },
                        ["PlanStatements"] = new ColumnMetadata
                        {
                            DisplayIndex = 13,
                            Alias = "Plan Queries",
                            FormatString = "N0",
                            Description = "Statements whose plans, captured by the Query Stats collection, wanted the index, and that ran under one of those plans in the window.  Click to list them with their CPU in the window.  Blank where none did - Query Stats only captures the plans of the heaviest queries, and may not be enabled.",
                            Link = new DrillDownLinkColumnInfo
                            {
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ReportProcedureName = "QueryStats_Get",
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    { "@InstanceID", "InstanceID" },
                                    { "@MissingIndexID", "MissingIndexID" }
                                },
                                CarryDrillDownDates = true,
                                ChildPanelTitle = "Queries wanting an index on {TableName}"
                            }
                        },
                        ["DMVQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 14,
                            Alias = "DMV Queries",
                            FormatString = "N0",
                            Description = "Queries the instance recorded wanting the index, by query hash - SQL Server 2019 and later.  Click to show just this suggestion and its queries.",
                            Link = new DrillDownLinkColumnInfo
                            {
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ReportProcedureName = ProcedureName,
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    { "@InstanceID", "InstanceID" },
                                    { "@MissingIndexID", "MissingIndexID" }
                                },
                                CarryUserParameters = true,
                                CarryDrillDownDates = true,
                                ChildPanelTitle = "Queries wanting an index on {TableName}"
                            }
                        },
                        ["OtherSuggestionsOnTable"] = new ColumnMetadata
                        {
                            DisplayIndex = 15,
                            Alias = "Others on Table",
                            FormatString = "N0",
                            Description = "Other suggestions in this list for the same table.  Several on one table are often met by one index - one whose key leads with the columns they share - rather than by each of them."
                        },
                        ["CreateIndex"] = new ColumnMetadata
                        {
                            DisplayIndex = 16,
                            Alias = "Create Index",
                            Link = new MissingIndexScriptLinkColumnInfo { ImpactColumn = "AvgImpact" },
                            Description = "A script for the index, checked against the table's existing indexes - from its latest schema snapshot, or the instance - and against the table's other suggestions in this list: an index that only needs a column added, suggestions one index could serve, how big it would be.  The one clicked first, ready to review and run; the others after it, commented out.  Click to view."
                        },
                        ["Status"] = new ColumnMetadata
                        {
                            DisplayIndex = 17,
                            Description = "Suggested: in the latest collection.  No longer suggested: an index created or dropped on the table clears its suggestions, so it has usually been dealt with - or the instance restarted and nothing has wanted it since."
                        },
                        ["LastUsed"] = new ColumnMetadata
                        {
                            DisplayIndex = 18,
                            Alias = "Last Wanted",
                            Description = "The last time a query wanted the index, as far back as the collection has read - it outlives a restart.  UTC."
                        },
                        ["SinceStartBenefit"] = new ColumnMetadata
                        {
                            DisplayIndex = 19,
                            Alias = "Est. Benefit Since Start",
                            FormatString = "N0",
                            Description = "Est. Benefit from the DMV's own figures as last read: since the instance started, or the suggestion was reset."
                        },
                        ["SinceStartUses"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Uses Since Start", FormatString = "N0", Description = "Seeks and scans since the instance started, as last read." },
                        ["SinceStartAvgQueryCost"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Avg Query Cost Since Start", FormatString = "N2", Description = "Average estimated cost of the queries that wanted it, since the instance started." },
                        ["SinceStartAvgImpact"] = new ColumnMetadata { DisplayIndex = 22, Alias = "Avg Impact % Since Start", FormatString = "N1", Description = "Average impact since the instance started." },
                        ["FirstSeen"] = new ColumnMetadata
                        {
                            DisplayIndex = 23,
                            Alias = "First Seen",
                            Description = "When DBA Dash first saw the suggestion - from the DMVs, or a captured plan that wanted it."
                        },
                        ["FirstCollected"] = new ColumnMetadata { DisplayIndex = 24, Alias = "First Collected", Description = "When the MissingIndexes collection first read the suggestion." },
                        ["LastCollected"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Last Collected", Description = "The latest collection the suggestion was in." },
                        ["object_id"] = new ColumnMetadata { Visible = false }
                    }
                },
                [1] = new CustomReportResult
                {
                    ResultName = "Queries",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["MissingIndexID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["TableName"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Table" },
                        ["QueryHash"] = new ColumnMetadata
                        {
                            DisplayIndex = 4,
                            Alias = "Query Hash",
                            Description = "The shape of the query that wanted the index.  Click for the query hash's detail window: its statements in the Query Stats collection, the running queries caught with it, and Query Store.",
                            Link = new QueryHashDetailLinkColumnInfo
                            {
                                TargetColumn = "QueryHash",
                                Kind = Performance.QueryHashDetailControl.HashKind.QueryHash,
                                DatabaseNameColumn = "Database"
                            }
                        },
                        ["PlanHash"] = new ColumnMetadata
                        {
                            DisplayIndex = 5,
                            Alias = "Plan Hash",
                            Description = "The plan shape that wanted the index.  Click for the plan hash's detail window.",
                            Link = new QueryHashDetailLinkColumnInfo
                            {
                                TargetColumn = "PlanHash",
                                Kind = Performance.QueryHashDetailControl.HashKind.PlanHash,
                                DatabaseNameColumn = "Database"
                            }
                        },
                        ["Query"] = new ColumnMetadata
                        {
                            DisplayIndex = 6,
                            Description = "The object a statement with this query hash belongs to, or {Ad hoc} - from the Query Stats collection's statements.  Blank where it has none of this shape."
                        },
                        ["Statement"] = new ColumnMetadata { DisplayIndex = 7, Description = "An example statement with this query hash, from the Query Stats collection." },
                        ["EstimatedBenefit"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Est. Benefit Since Start", FormatString = "N0", Description = "The query's estimated cost weighted by the impact the index would have, since the instance started - see the suggestion's Est. Benefit." },
                        ["Uses"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Uses Since Start", FormatString = "N0" },
                        ["UserSeeks"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Seeks", FormatString = "N0" },
                        ["UserScans"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Scans", FormatString = "N0" },
                        ["AvgQueryCost"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Avg Query Cost", FormatString = "N2" },
                        ["AvgImpact"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Avg Impact %", FormatString = "N1" },
                        ["LastUsed"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Last Wanted", Description = "UTC" }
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
                    // Presence of @FromDate/@ToDate is what shows the global date filter on the report.
                    new() { ParamName = "@FromDate", ParamType = "DATETIME2" },
                    new() { ParamName = "@ToDate", ParamType = "DATETIME2" },
                    new() { ParamName = "@StillSuggested", ParamType = "BIT" },
                    new() { ParamName = "@MissingIndexID", ParamType = "INT" },
                    new() { ParamName = "@Top", ParamType = "INT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@StillSuggested",
                    Name = "Status",
                    PickerItems = new Dictionary<object, string>
                    {
                        [true] = "Still suggested",
                        [false] = "Include no longer suggested"
                    },
                    DefaultValue = true,
                    MenuBar = true,
                    DataType = typeof(bool)
                },
                new()
                {
                    ParameterName = "@Top",
                    Name = "Top",
                    PickerItems = new Dictionary<object, string>
                    {
                        [25] = "Top 25",
                        [100] = "Top 100",
                        [250] = "Top 250",
                        [1000] = "Top 1000"
                    },
                    DefaultValue = 100,
                    MenuBar = true,
                    DataType = typeof(int)
                }
            }
        };
    }
}
