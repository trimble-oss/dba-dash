using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The statement level workload, over the deltas the QueryStats collection stores.
    ///
    /// Opens on the family grain - one row per query shape - because that is how people think about a
    /// query.  Every literal variant of the same statement is one problem, in the same way that two hundred
    /// occurrences of one deadlock are one problem; an ad hoc query is stored that way to begin with, as one
    /// statement per shape, and shown as a template rather than as any one variant's text.  The statement
    /// count links down to the statements behind a family - the same query in several procedures - and a
    /// statement's plan count links down to the plan shapes it ran under, which is where a plan regression
    /// shows up as two rows instead of an inference.
    ///
    /// Two results rather than one.  The collection keeps the top families each interval and rolls the rest
    /// up, and a plan seen for the first time with an old compile time cannot be placed in the interval at
    /// all, so the second result carries what the first cannot say about itself: how much of the window is
    /// rolled up, how much could not be attributed, and whether any intervals were skipped.  A grid of
    /// query costs with no way to ask "is this the whole picture" is the thing worth not shipping.
    /// </summary>
    internal class QueryStatsReport
    {
        public static SystemReport Instance => new()
        {
            SchemaName = "dbo",
            ProcedureName = "QueryStats_Get",
            QualifiedProcedureName = "dbo.QueryStats_Get",
            ReportVisibilityRole = "public",
            ReportName = "Query Stats",
            Description =
                "Statement level resource usage aggregated from the plan cache, grouped by query shape.  Totals for the window are complete: what the collection does not keep in detail is rolled up rather than dropped.",
            SinglePageLayout = true,
            // For a database, why it may be short or empty - the same note as the charts give
            ShowInfoMessages = true,
            //  Puts the Trigger Collection button on the toolbar, so an instance that has just been switched
            //  on does not have to wait for the schedule to produce its first interval.
            TriggerCollectionTypes = new List<string> { DBADash.CollectionType.QueryStats.ToString() },
            SwitchTo = new ReportSwitch
            {
                ProcedureName = "QueryStatsCharts_Get",
                Text = "Show Charts",
                ToolTipText = "Switch to charts of the same data: over time, by object, statement and database",
                Image = Properties.Resources.StackedAreaChart
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Queries",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["QueryName"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Alias = "Query",
                            Description =
                                "The object the statement belongs to, or a placeholder.  {Ad hoc} is a statement with no parent object: every literal variant of the query together, as one query shape.  {Other queries}, {Other variants} and {Other databases} are the rollups of what ranking did not keep in detail - their totals are real, only their breakdown is missing.  {Other databases} is the databases past the top N, combined.  Click an object to show its execution stats.  A query shape shared by statements in more than one object shows one of them and has no link: drill down to the statements to reach each object.",
                            Link = new ObjectExecutionLinkColumnInfo
                            {
                                // Not QueryName itself, which holds placeholders and, for a shape spanning
                                // several objects, just one of them
                                TargetColumn = "ObjectName",
                                DatabaseNameColumn = "Database"
                            }
                        },
                        ["ObjectName"] = new ColumnMetadata { Visible = false },
                        ["StatementText"] = new ColumnMetadata
                        {
                            DisplayIndex = 4,
                            Alias = "Statement",
                            Link = new TextLinkColumnInfo
                            {
                                TargetColumn = "StatementText",
                                TextHandling = SchemaCompare.CodeEditor.CodeEditorModes.SQL
                            },
                            Description =
                                "The statement itself, cut from the batch with its offsets.  Click to view.  An ad hoc query is shown as a template instead: one of its texts with the literal values replaced - '?', N'?', ? - and the comments removed, because those are what its variants differ in, and the figures are all of them together.  So is any row that includes one, such as its query shape.  A row of statements in procedures alone shows the heaviest one's text.  Blank means the text has not been collected yet - it is fetched separately from the statistics and capped per collection, so a new statement can show its numbers an interval or two before its text."
                        },
                        // The grid holds the id of the statement whose text is shown, not its batch, and the code
                        // viewer fetches the one batch that gets clicked.  See QueryStatementBatchTextLinkColumnInfo.
                        ["ViewBatch"] = new ColumnMetadata
                        {
                            DisplayIndex = 5,
                            Alias = "Batch",
                            Link = new QueryStatementBatchTextLinkColumnInfo { StatementIDColumn = "TextStatementID" },
                            Description = "The whole batch or object definition the statement came from.  Click to view.  For an ad hoc query it is an Example: the batch of one of the texts it ran with, with that execution's literal values, which other executions did not share - other values can cost far more or far less."
                        },
                        ["TextStatementID"] = new ColumnMetadata { Visible = false },
                        // Fetched when clicked, like the batch, and from the monitored instance where the collection
                        // did not capture it.  See QueryStatsPlanLinkColumnInfo.
                        ["ViewPlan"] = new ColumnMetadata
                        {
                            DisplayIndex = 6,
                            Alias = "Plan",
                            Link = new QueryStatsPlanLinkColumnInfo(),
                            Description = "The plan of the row's plan shape, where it ran under one - see Plan Hash.  Click to view.  View: captured with the statistics, or fetched since.  Example: an ad hoc query's, which is the plan of one of its texts - its operators are every text's that ran under the plan shape, but its literal values and estimates are that one's.  Find: not captured, so it is fetched from the plan cache on the monitored instance when clicked, and kept - which needs messaging enabled for the instance and the plan still cached.  Without messaging, a script that fetches it is shown instead.  The plan is the one the optimizer compiled, without the figures of any execution."
                        },
                        ["PlanStatementID"] = new ColumnMetadata { Visible = false },
                        // What the row's plans say about themselves, read by the collector - see PlanAnalysis
                        ["MissingIndexImpact"] = new ColumnMetadata
                        {
                            DisplayIndex = 7,
                            Alias = "Missing Index %",
                            FormatString = "N1",
                            // Opens the plan the percentage is from on its Missing Indexes tab, which has the index itself.
                            // Not the row's plan: another statement's compile of the same plan shape, or another plan shape,
                            // can be the one with the suggestion.
                            Link = new QueryStatsPlanLinkColumnInfo
                            {
                                StatementIDColumn = "MissingIndexStatementID",
                                PlanHashColumn = "MissingIndexPlanHash",
                                NoPlanMessage = null,
                                OpenMissingIndexes = true
                            },
                            Description = "The optimizer's estimate of how much cheaper the statement would be with an index it wanted, as a percentage of its estimated cost - the highest of any of the row's plans.  A ranking rather than a promise: weigh it against the row's CPU and reads, which are what it would save from.  Click to see the index, on the Missing Indexes tab of the plan the percentage is from.  Blank when none of the row's plans wanted one, or none has been read - see Plan Warnings.  Only the plans the collection captured, or that were fetched from the grid, are read: the heaviest, not all of them.  Indexes on temp tables and table variables are left out.  As of the plan's capture - see Plan Captured: the estimate is the optimizer's when it compiled the plan, and changes as the data does."
                        },
                        ["MissingIndexStatementID"] = new ColumnMetadata { Visible = false },
                        ["MissingIndexPlanHash"] = new ColumnMetadata { Visible = false },
                        ["PlanWarnings"] = new ColumnMetadata
                        {
                            DisplayIndex = 8,
                            Alias = "Plan Warnings",
                            Description = "What the row's plans show that commonly explains their cost: a missing index; an implicit conversion that prevents an index seek; a scalar UDF the optimizer did not inline, run once per row; a multi-statement TVF or table variable, which have no useful statistics; a join with no predicate; columns with no statistics; an optimizer timeout; a key lookup; a plan forced with USE PLAN; a plan guide.  Any of the row's plans - 'Missing index (1 of 3 plans)' where only some did.  {No plan captured}: none of the row's plans is stored - the collection captures the heaviest, up to its cap - so there is nothing to read; clicking Plan fetches one from the plan cache, and it is read as it is stored.  {Not analysed}: the row's plans were stored before plans were read, or by an older service, and are read the next time the collection sends them - once a day while they run.  Blank where the plans were read and showed none of these, or the row has no plan of its own."
                        },
                        ["NonParallelPlanReason"] = new ColumnMetadata
                        {
                            DisplayIndex = 37,
                            Alias = "Serial Plan Reason",
                            Description = "Why the plan can't run in parallel, as showplan gives it.  MaxDOPSetToOne and EstimatedDOPIsOne are configuration; TSQLUserDefinedFunctionsNotParallelizable and the table variable reasons are the query itself.  One plan's where the row's plans differ."
                        },
                        ["CompileCPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 38,
                            Alias = "Compile CPU (ms)",
                            FormatString = "N0",
                            Description = "CPU the optimizer spent compiling the plan - the largest of the row's plans.  Paid again at every compile, so it matters for a query that compiles often: see Compiled and Cache Entries."
                        },
                        ["EstimatedCost"] = new ColumnMetadata
                        {
                            DisplayIndex = 39,
                            Alias = "Est. Cost",
                            FormatString = "N2",
                            Description = "The optimizer's estimated cost of the plan - the largest of the row's plans.  The figure compared with the cost threshold for parallelism."
                        },
                        ["PlanCaptured"] = new ColumnMetadata
                        {
                            DisplayIndex = 40,
                            Alias = "Plan Captured",
                            Description = "When the row's plan was captured - the oldest of its plans.  Missing Index %, Plan Warnings and the other figures read from the plan are as of then: the optimizer's estimates when it compiled the plan.  A plan shape that still runs has its plan replaced, with what is read from it, once the stored one is a week old, so this is rarely older than that for a query still running.  Blank where none of the row's plans is stored."
                        },
                        ["RunningQueries"] = new ColumnMetadata
                        {
                            DisplayIndex = 9,
                            Alias = "Running Queries",
                            Link = new QueryHashRunningQueriesLinkColumnInfo(),
                            Description = "Executions with this query hash that the Running Queries collection caught in progress in the window, in this database: each with its actual text and literal values, its duration and its waits.  Snapshots catch whatever is running at the time, so they lean towards the long-running executions, which are the ones worth seeing.  The same query in a procedure has the same hash, so a shape shared with one shows both."
                        },
                        ["StatementCount"] = new ColumnMetadata
                        {
                            DisplayIndex = 10,
                            Alias = "Statements",
                            FormatString = "N0",
                            Description = "Distinct statements in this group.  More than one means the same query in several procedures, or in a procedure and in ad hoc SQL: the literal variants of an ad hoc query are one statement already - see Cache Entries.",
                            Link = new DrillDownLinkColumnInfo
                            {
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ReportProcedureName = "QueryStats_Get",
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    { "@QueryHash", "QueryHash" }
                                },
                                // Keeps the window and filters the family was read under, so the drill down
                                // opens the statements the row counted rather than every statement of that shape.
                                CarryUserParameters = true,
                                // And the dates of a chart bucket the grid was opened on, which the picker's range would otherwise replace
                                CarryDrillDownDates = true,
                                ChildPanelTitle = "Statements"
                            }
                        },
                        ["PlanCount"] = new ColumnMetadata
                        {
                            DisplayIndex = 11,
                            Alias = "Plans",
                            FormatString = "N0",
                            Description = "Distinct plan shapes.  A statement showing two in one window is the signature of a plan change.",
                            Link = new DrillDownLinkColumnInfo
                            {
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ReportProcedureName = "QueryStats_Get",
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    { "@StatementID", "StatementID" }
                                },
                                CarryUserParameters = true,
                                CarryDrillDownDates = true,
                                ChildPanelTitle = "Plans"
                            }
                        },
                        ["CacheEntries"] = new ColumnMetadata
                        {
                            DisplayIndex = 12,
                            Alias = "Cache Entries",
                            FormatString = "N0",
                            Description = "The most plan cache entries behind one plan of the row in a single interval.  One for a statement in a procedure.  An ad hoc query has an entry for each distinct text it ran with, so a large number is a query sending its values as literals, and the template shown stands for at least that many different texts."
                        },
                        ["Executions"] = new ColumnMetadata { DisplayIndex = 13, FormatString = "N0" },
                        ["CPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 14,
                            Alias = "CPU (ms)",
                            FormatString = "N0"
                        },
                        ["AvgCPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 15,
                            Alias = "Avg CPU (ms)",
                            FormatString = "N1"
                        },
                        ["DurationMs"] = new ColumnMetadata
                        {
                            DisplayIndex = 16,
                            Alias = "Duration (ms)",
                            FormatString = "N0"
                        },
                        ["AvgDurationMs"] = new ColumnMetadata
                        {
                            DisplayIndex = 17,
                            Alias = "Avg Duration (ms)",
                            FormatString = "N1"
                        },
                        ["PercentCPU"] = new ColumnMetadata
                        {
                            DisplayIndex = 18,
                            Alias = "CPU %",
                            FormatString = "N1",
                            Description = "Share of the CPU in what is shown, which unfiltered is the instance's whole window: the rollup rows are included, so the column sums to 100 rather than to whatever fraction the top N happens to cover.  In a drill down it is the share of the rows drilled into."
                        },
                        ["CPUmsPerSec"] = new ColumnMetadata
                        {
                            DisplayIndex = 19,
                            Alias = "CPU ms/sec",
                            FormatString = "N1",
                            Description = "Worker time per second of the time the collection actually covered, not of the window asked for.  Comparable between windows of different lengths and unaffected by intervals the service was not running for.  1000 is one core kept fully busy."
                        },
                        ["CPUmsPerSecPerCore"] = new ColumnMetadata
                        {
                            DisplayIndex = 20,
                            Alias = "CPU ms/sec/core",
                            FormatString = "N1",
                            Description = "The same figure divided by the instance's core count, so 100 means the whole box.  Blank where the core count is not known."
                        },
                        ["DurationMsPerSec"] = new ColumnMetadata
                        {
                            DisplayIndex = 21,
                            Alias = "Duration ms/sec",
                            FormatString = "N1",
                            Description = "Elapsed time per covered second.  Above 1000 means work overlapping itself: several executions running at once."
                        },
                        ["ExecutionsPerMin"] = new ColumnMetadata
                        {
                            DisplayIndex = 22,
                            Alias = "Executions/min",
                            FormatString = "N1"
                        },
                        ["LogicalReads"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Logical Reads", FormatString = "N0" },
                        ["LogicalWrites"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Logical Writes", FormatString = "N0" },
                        ["PhysicalReads"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Physical Reads", FormatString = "N0" },
                        ["Spills"] = new ColumnMetadata
                        {
                            DisplayIndex = 26,
                            FormatString = "N0",
                            NullValue = "n/a",
                            Description = "Blank where the monitored instance predates SQL 2016, which is not the same as no spills."
                        },
                        ["AvgGrantKB"] = new ColumnMetadata
                        {
                            DisplayIndex = 27,
                            Alias = "Avg Grant (KB)",
                            FormatString = "N0",
                            NullValue = "n/a",
                            Description = "Memory grant per execution.  An execution that needed no grant counts as zero, so a group mixing plans that do and do not need one averages lower than any plan that does.  Blank where the monitored instance predates SQL 2016."
                        },
                        ["AvgUsedGrantKB"] = new ColumnMetadata
                        {
                            DisplayIndex = 28,
                            Alias = "Avg Used Grant (KB)",
                            FormatString = "N0",
                            NullValue = "n/a",
                            Description = "How much of the grant each execution actually used.  Blank where the monitored instance predates SQL 2016."
                        },
                        ["GrantUsedPercent"] = new ColumnMetadata
                        {
                            DisplayIndex = 29,
                            Alias = "Grant Used %",
                            FormatString = "N1",
                            Description = "Used grant as a share of the grant.  Low against a large grant is memory reserved and never touched, usually from an overestimate, and it can hold other queries in RESOURCE_SEMAPHORE waits.  High alongside spills means the grant was too small.  Blank where there was no grant or the instance predates SQL 2016."
                        },
                        ["Rows"] = new ColumnMetadata { DisplayIndex = 30, FormatString = "N0", NullValue = "n/a" },
                        ["IncludesRollup"] = new ColumnMetadata
                        {
                            DisplayIndex = 31,
                            Alias = "Rolled Up",
                            BooleanTrueValue = "Yes",
                            BooleanFalseValue = "",
                            Description = "The group's total includes work that was rolled up, so the figure is complete but its breakdown is not."
                        },
                        ["IsCompile"] = new ColumnMetadata
                        {
                            DisplayIndex = 32,
                            Alias = "Compiled",
                            BooleanTrueValue = "Yes",
                            BooleanFalseValue = "",
                            Description = "A plan compiled inside the window, so its counters were taken whole rather than diffed.  Always set for a query whose plan never stays cached."
                        },
                        ["QueryHash"] = new ColumnMetadata
                        {
                            DisplayIndex = 33,
                            Alias = "Query Hash",
                            Description = "The shape of the query, shared by every literal variant of it and comparable across instances of the same major version.  Also stored on running queries, so the same value links the two.  Click for the query hash's detail window: its statements across the instance, the running queries caught with it, and Query Store, which needs Query Store enabled on the database and messaging enabled for the instance.  Opens on the statements.",
                            Link = new QueryHashDetailLinkColumnInfo
                            {
                                TargetColumn = "QueryHash",
                                Kind = Performance.QueryHashDetailControl.HashKind.QueryHash,
                                DatabaseNameColumn = "Database"
                            }
                        },
                        ["PlanHash"] = new ColumnMetadata
                        {
                            DisplayIndex = 34,
                            Alias = "Plan Hash",
                            Description = "The plan shape, where the row ran under exactly one.  Blank means more than one, which the Plans column counts, or a rollup row that has no plan of its own.  Click for the plan hash's detail window: the statements that ran under it, the running queries caught with it, and Query Store.  Opens on the statements.  The Plan column opens the plan captured with the statistics.",
                            Link = new QueryHashDetailLinkColumnInfo
                            {
                                TargetColumn = "PlanHash",
                                Kind = Performance.QueryHashDetailControl.HashKind.PlanHash,
                                DatabaseNameColumn = "Database"
                            }
                        },
                        ["StatementID"] = new ColumnMetadata { Visible = false },
                        ["FirstPeriodStart"] = new ColumnMetadata
                        {
                            DisplayIndex = 35,
                            Alias = "First Seen",
                            Description = "The start of the first collection interval in the window that the row ran in.  With Last Seen, the span its work was done in: it ran at some point in the first interval and the last, not necessarily at their edges."
                        },
                        ["LastSnapshotDate"] = new ColumnMetadata
                        {
                            DisplayIndex = 36,
                            Alias = "Last Seen",
                            Description = "The end of the last collection interval in the window that the row ran in - see First Seen."
                        }
                    }
                },
                [1] = new CustomReportResult
                {
                    ResultName = "Collection Quality",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Collections"] = new ColumnMetadata { DisplayIndex = 2, FormatString = "N0" },
                        ["SkippedCollections"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Alias = "Skipped",
                            FormatString = "N0",
                            Description = "Intervals where the read was skipped because the previous one took too long.  The interval has no detail by design rather than by failure."
                        },
                        ["FirstCollections"] = new ColumnMetadata
                        {
                            DisplayIndex = 4,
                            Alias = "First Collections",
                            FormatString = "N0",
                            Description = "Intervals with no baseline to diff against - a service restart, or the collection being switched on.  Only plans compiled inside such an interval can be attributed to it."
                        },
                        ["CoveredMinutes"] = new ColumnMetadata
                        {
                            DisplayIndex = 5,
                            Alias = "Covered (min)",
                            FormatString = "N1",
                            Description = "How much of the window the collection actually covered.  Well below the window length means the service was not collecting for part of it."
                        },
                        ["WindowMinutes"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Window (min)", FormatString = "N1" },
                        ["PercentUnattributed"] = new ColumnMetadata
                        {
                            DisplayIndex = 7,
                            Alias = "Unattributed %",
                            FormatString = "N1",
                            Description = "Share of the window's CPU the collection could not attribute to a statement: plans seen for the first time whose compile time predates the interval, mostly in a first collection.  An estimate - their last execution, which finished inside the interval, plus their earlier work prorated over their time in cache.  Blank for a database: it is only known for the instance."
                        },
                        ["UnattributedCPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 8,
                            Alias = "Unattributed CPU (ms)",
                            FormatString = "N0",
                            Description = "Estimated CPU in the window that could not be attributed to a statement - see Unattributed %."
                        },
                        ["UnattributedExecutions"] = new ColumnMetadata
                        {
                            DisplayIndex = 9,
                            Alias = "Unattributed Executions",
                            FormatString = "N0",
                            Description = "Estimated executions in the window that could not be attributed to a statement - see Unattributed %."
                        },
                        ["PercentRolledUp"] = new ColumnMetadata
                        {
                            DisplayIndex = 10,
                            Alias = "Rolled Up %",
                            FormatString = "N1",
                            Description = "Share of the window's CPU that is in a rollup row rather than named.  High means the top N is too small to describe this workload, not that anything was lost."
                        },
                        ["RolledUpCPUms"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Rolled Up CPU (ms)", FormatString = "N0" },
                        ["BaselineEvictions"] = new ColumnMetadata
                        {
                            DisplayIndex = 12,
                            Alias = "Baseline Evictions",
                            FormatString = "N0",
                            Description = "Baseline rows dropped to stay within the configured cap.  Anything other than zero means the cap is costing attribution."
                        },
                        ["MaxReadDurationMs"] = new ColumnMetadata
                        {
                            DisplayIndex = 13,
                            Alias = "Max Read (ms)",
                            FormatString = "N0",
                            Description = "The longest read of sys.dm_exec_query_stats in the window.  This is the cost the collection puts on the monitored instance."
                        }
                    }
                },
                // The indexes the window's plans wanted, and the queries that wanted each - see QueryStats_Get
                [2] = new CustomReportResult
                {
                    ResultName = "Missing Indexes",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = new ColumnMetadata { Visible = false },
                        ["MissingIndexID"] = new ColumnMetadata { Visible = false },
                        ["DatabaseID"] = new ColumnMetadata { Visible = false },
                        ["Instance"] = new ColumnMetadata { DisplayIndex = 1 },
                        ["Database"] = new ColumnMetadata { DisplayIndex = 2 },
                        ["TableName"] = new ColumnMetadata
                        {
                            DisplayIndex = 3,
                            Alias = "Table",
                            Link = new MissingIndexScriptLinkColumnInfo { IncludeDefinition = true },
                            Description = "Click for the table's definition - from its latest schema snapshot, or the instance - with its suggestions in this list after it, in comments, checked against its indexes: as the plan viewer's Tables tab shows a table."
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
                        ["MaxImpact"] = new ColumnMetadata
                        {
                            DisplayIndex = 7,
                            Alias = "Max Impact %",
                            FormatString = "N1",
                            Description = "The optimizer's estimate of how much cheaper a statement would be with the index, as a percentage of its estimated cost - the highest of the plans that wanted it.  Within one statement only: see Est. Benefit to compare suggestions.  As of the plans' capture - see Plan Captured."
                        },
                        ["EstimatedBenefitCPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 8,
                            Alias = "Est. Benefit CPU (ms)",
                            FormatString = "N0",
                            Description = "The CPU of the plans that wanted the index in the window, each weighted by the impact it gave.  The optimizer's estimate of what the index would save, in the units of what was actually spent, so a high impact on a query that hardly ran ranks below a moderate one on the busiest query.  An estimate built on an estimate: a ranking, not a promise.  Sorted by this."
                        },
                        ["CPUms"] = new ColumnMetadata
                        {
                            DisplayIndex = 9,
                            Alias = "CPU (ms)",
                            FormatString = "N0",
                            Description = "CPU of the plans that wanted the index in the window: each plan's own, not its statement's under other plans.  A plan that wanted two indexes counts against both, so the column does not add up to the instance's total."
                        },
                        ["Executions"] = new ColumnMetadata
                        {
                            DisplayIndex = 10,
                            FormatString = "N0",
                            Description = "Executions of the plans that wanted the index in the window."
                        },
                        ["Statements"] = new ColumnMetadata
                        {
                            DisplayIndex = 11,
                            Alias = "Queries",
                            FormatString = "N0",
                            Description = "Statements with a plan that wanted the index.  Click to list them, with only the plans that wanted it.",
                            Link = new DrillDownLinkColumnInfo
                            {
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ReportProcedureName = "QueryStats_Get",
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    { "@InstanceID", "InstanceID" },
                                    { "@MissingIndexID", "MissingIndexID" }
                                },
                                // Keeps the window and filters the suggestion was found under
                                CarryUserParameters = true,
                                CarryDrillDownDates = true,
                                ChildPanelTitle = "Queries wanting an index on {TableName}"
                            }
                        },
                        ["Plans"] = new ColumnMetadata
                        {
                            DisplayIndex = 12,
                            FormatString = "N0",
                            Description = "Plans that wanted the index: a statement's plan shape each."
                        },
                        // Opens like the Queries result's Plan column, from the same columns - see QueryStatsPlanLinkColumnInfo
                        ["ViewPlan"] = new ColumnMetadata
                        {
                            DisplayIndex = 13,
                            Alias = "Plan",
                            Link = new QueryStatsPlanLinkColumnInfo(),
                            Description = "The plan that gave the most of the benefit: the one the index would save the most CPU in, by the optimizer's estimate.  Click to view - its missing index cards and Tables tab show the suggestion against the table's existing indexes.  Example: an ad hoc query's, which is the plan of one of its texts, with that text's literal values.  The other plans that wanted the index: click Queries, and open each from there."
                        },
                        ["PlanStatementID"] = new ColumnMetadata { Visible = false },
                        ["PlanHash"] = new ColumnMetadata { Visible = false },
                        ["OtherSuggestionsOnTable"] = new ColumnMetadata
                        {
                            DisplayIndex = 14,
                            Alias = "Others on Table",
                            FormatString = "N0",
                            Description = "Other suggestions in this list for the same table.  Several on one table are often met by one index - one whose key leads with the columns they share - rather than by each of them."
                        },
                        ["SchemaName"] = new ColumnMetadata { Visible = false },
                        ["ObjectName"] = new ColumnMetadata { Visible = false },
                        // Built when clicked, weighed against the table's definition - see MissingIndexScriptLinkColumnInfo
                        ["CreateIndex"] = new ColumnMetadata
                        {
                            DisplayIndex = 15,
                            Alias = "Create Index",
                            Link = new MissingIndexScriptLinkColumnInfo(),
                            Description = "A script for the index, checked against the table's existing indexes - from its latest schema snapshot, or the instance - and against the table's other suggestions in this list, as the plan viewer checks a plan's: an index that only needs a column added, a filtered index the queries can't use, suggestions one index could serve, how big it would be.  The one clicked first, ready to review and run; the others after it, commented out.  Click to view."
                        },
                        ["FirstSeen"] = new ColumnMetadata
                        {
                            DisplayIndex = 16,
                            Alias = "First Seen",
                            Description = "When a plan first wanted the index, as far as the plans DBA Dash has read go back."
                        },
                        ["PlanCaptured"] = new ColumnMetadata
                        {
                            DisplayIndex = 17,
                            Alias = "Plan Captured",
                            Description = "When the plans that wanted the index were captured - the oldest of them.  Max Impact % and Est. Benefit are the optimizer's estimates as of then.  A plan shape that still runs has its plan replaced, with what is read from it, once the stored one is a week old."
                        }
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
                    new() { ParamName = "@GroupBy", ParamType = "VARCHAR" },
                    // The drill down targets.  Supplying either one implies the grain below it, so a link
                    // needs nothing but a column to parameter mapping.
                    new() { ParamName = "@QueryHash", ParamType = "VARCHAR" },
                    new() { ParamName = "@StatementID", ParamType = "BIGINT" },
                    // The statements that ran under one plan shape - the plan hash detail window's Query Stats tab
                    new() { ParamName = "@PlanHash", ParamType = "VARCHAR" },
                    // Set when a chart slice is drilled into: an object name, or the label built from a
                    // statement's own text.  Also usable as a filter from the Parameters dialog.
                    new() { ParamName = "@ObjectName", ParamType = "NVARCHAR" },
                    new() { ParamName = "@ExcludeRollups", ParamType = "BIT" },
                    new() { ParamName = "@MissingIndexOnly", ParamType = "BIT" },
                    // The Missing Indexes result's Queries link
                    new() { ParamName = "@MissingIndexID", ParamType = "INT" },
                    // The index reports' Plan Queries link: the plans that read one index
                    new() { ParamName = "@PlanIndexID", ParamType = "INT" },
                    new() { ParamName = "@Top", ParamType = "INT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@GroupBy",
                    Name = "Group By",
                    PickerItems = new Dictionary<object, string>
                    {
                        ["Family"] = "Query shape",
                        ["Statement"] = "Statement",
                        ["Plan"] = "Plan"
                    },
                    DefaultValue = "Family",
                    MenuBar = true,
                    DataType = typeof(string)
                },
                new()
                {
                    ParameterName = "@ExcludeRollups",
                    Name = "Rollups",
                    // Including them is the default and the honest one: the figures then add up to the work
                    // the instance did.  Named only answers a different question and should be read as a top
                    // N rather than as a total.
                    PickerItems = new Dictionary<object, string>
                    {
                        [false] = "Include",
                        [true] = "Named only"
                    },
                    DefaultValue = false,
                    MenuBar = true,
                    DataType = typeof(bool)
                },
                new()
                {
                    ParameterName = "@MissingIndexOnly",
                    Name = "Missing Indexes",
                    PickerItems = new Dictionary<object, string>
                    {
                        [false] = "All queries",
                        [true] = "With missing index"
                    },
                    DefaultValue = false,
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
                        [50] = "Top 50",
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
