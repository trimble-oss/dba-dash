using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;

namespace DBADash.QueryPlan.Model
{
    /// <summary>A column of one of the plan viewer's lists, for whichever front end shows it.</summary>
    /// <param name="Format">The .NET format of its values, or null for text and for values formatted some other way</param>
    public sealed record PlanGridColumn(string Name, string Header, Type Type, string? Format = null, string? ToolTip = null);

    /// <summary>
    /// The statements of a plan as a table, with the figures worth comparing them by.
    ///
    /// A table rather than a list of summaries: it sorts on any column without further work, and nullable figures come
    /// through as blanks rather than zeroes - an estimated plan's elapsed time is unknown, not nothing.
    /// </summary>
    public static class PlanStatementGrid
    {
        public const string Ordinal = "Ordinal";
        public const string Statement = "Statement";
        public const string CostPercent = "CostPercent";
        public const string EstimatedRows = "EstimatedRows";
        public const string ActualRows = "ActualRows";
        public const string Elapsed = "Elapsed";
        public const string EstimateError = "EstimateError";
        public const string Warnings = "Warnings";

        // Not for showing: the bar lengths and the colour of the warnings, carried on the row so they survive sorting.
        public const string CostShare = "CostShare";
        public const string ElapsedShare = "ElapsedShare";
        public const string Critical = "Critical";

        /// <summary>The columns to show, in order.</summary>
        public static IReadOnlyList<PlanGridColumn> Columns { get; } =
        [
            new(Ordinal, "#", typeof(int), "N0"),
            new("Type", "Type", typeof(string)),
            new(Statement, "Statement", typeof(string)),
            new(CostPercent, "Cost %", typeof(double), "0.0"),
            new("EstimatedCost", "Est. Cost", typeof(double), "#,##0.###"),
            new(EstimatedRows, "Est. Rows", typeof(double), "N0"),
            new(ActualRows, "Actual Rows", typeof(long), "N0"),
            new(Elapsed, "Elapsed (ms)", typeof(long), "N0"),
            new("Cpu", "CPU (ms)", typeof(long), "N0"),
            new(EstimateError, "Worst Estimate", typeof(double)),
            new("Granted", "Grant (KB)", typeof(long), "N0"),
            new("Used", "Used (KB)", typeof(long), "N0"),
            new("Dop", "DOP", typeof(int), "N0"),
            new(Warnings, "Warnings", typeof(int), "N0"),
            new("MissingIndexes", "Missing Indexes", typeof(int), "N0"),
            new("Operators", "Operators", typeof(int), "N0")
        ];

        public static DataTable Build(IReadOnlyList<PlanStatementSummary> summaries)
        {
            var table = new DataTable();
            foreach (var column in Columns) table.Columns.Add(column.Name, column.Type);
            table.Columns.Add(CostShare, typeof(double));
            table.Columns.Add(ElapsedShare, typeof(double));
            table.Columns.Add(Critical, typeof(bool));

            foreach (var summary in summaries)
            {
                var statement = summary.Statement;

                // Indented by nesting, so a statement inside a conditional branch reads as being
                // inside it rather than as another statement of the batch.
                var type = new string(' ', statement.NestingLevel * 3) +
                           (string.IsNullOrWhiteSpace(statement.StatementType) ? "Statement" : statement.StatementType);

                table.Rows.Add(
                    summary.Ordinal,
                    type,
                    summary.Text,
                    summary.CostShare * 100,
                    summary.EstimatedCost,
                    PlanGrids.Value(summary.EstimatedRows),
                    PlanGrids.Value(summary.ActualRows),
                    PlanGrids.Value(summary.ElapsedMs),
                    PlanGrids.Value(summary.CpuMs),
                    PlanGrids.Value(summary.WorstEstimateError),
                    PlanGrids.Value(summary.GrantedMemoryKb),
                    PlanGrids.Value(summary.UsedMemoryKb),
                    PlanGrids.Value(summary.DegreeOfParallelism),
                    summary.WarningCount,
                    summary.MissingIndexCount,
                    summary.OperatorCount,
                    summary.CostShare,
                    summary.ElapsedShare,
                    summary.HasCriticalWarning);
            }

            return table;
        }

        /// <summary>
        /// The columns no statement has a value for: an estimated plan has no timings, and a column of blanks is width
        /// taken from the statement text for nothing.
        /// </summary>
        public static IReadOnlySet<string> EmptyColumns(IReadOnlyList<PlanStatementSummary> summaries) => PlanGrids.Empty(
            (ActualRows, summaries.Any(s => s.IsActual)),
            (Elapsed, summaries.Any(s => s.ElapsedMs is not null)),
            ("Cpu", summaries.Any(s => s.CpuMs is not null)),
            (EstimateError, summaries.Any(s => s.WorstEstimateError is not null)),
            ("Granted", summaries.Any(s => s.GrantedMemoryKb is > 0)),
            ("Used", summaries.Any(s => s.UsedMemoryKb is not null)),
            ("Dop", summaries.Any(s => s.DegreeOfParallelism is > 1)));
    }

    /// <summary>
    /// The operators of a statement as a table: what each is, what it reads, and its cost, rows, time and I/O.
    /// </summary>
    public static class PlanOperatorGrid
    {
        public const string NodeId = "NodeId";
        public const string Operator = "Operator";
        public const string CostPercent = "CostPercent";
        public const string RowsIn = "RowsIn";
        public const string RowsOut = "RowsOut";
        public const string RowsDiff = "RowsDiff";
        public const string EstimateError = "EstimateError";
        public const string Elapsed = "Elapsed";
        public const string Cpu = "Cpu";
        public const string Insights = "Insights";
        public const string SeekPredicate = "SeekPredicate";
        public const string Predicate = "Predicate";

        // Not for showing: the worst severity among a row's insights, for the colour of its count.
        public const string WorstSeverity = "WorstSeverity";

        /// <summary>Longest predicate shown in a cell.  The whole of it is with the operator's properties.</summary>
        private const int MaxPredicateLength = 300;

        /// <summary>The columns to show, in order.</summary>
        public static IReadOnlyList<PlanGridColumn> Columns { get; } =
        [
            new(NodeId, "Node", typeof(int), "N0", "Showplan's node id for the operator."),
            new(Operator, "Operator", typeof(string)),
            new("LogicalOp", "Logical Operation", typeof(string)),
            new("Category", "Category", typeof(string), null, "The colour family the operator is drawn in on the plan."),
            new("Object", "Object", typeof(string), null, "The table, view or function the operator reads or writes."),
            new("Index", "Index", typeof(string)),
            new(CostPercent, "Cost %", typeof(double), "0.0", "The operator's own estimated cost as a share of the statement's - the figure SSMS shows on the node."),
            new("OperatorCost", "Est. Cost", typeof(double), "#,##0.####", "The operator's own estimated cost: its subtree cost less its inputs'."),
            new("SubtreeCost", "Est. Subtree Cost", typeof(double), "#,##0.####", "The estimated cost of the operator and everything feeding it."),
            new("EstimatedRows", "Est. Rows", typeof(double), "#,##0.##", "Rows the optimizer expected per execution."),
            new("EstimatedExecutions", "Est. Executions", typeof(double), "#,##0.##", "How many times the optimizer expected the operator to run."),
            new("EstimatedRowsAll", "Est. Rows (All)", typeof(double), "#,##0.##", "Rows the optimizer expected across all the executions it expected."),
            new("ActualRows", "Actual Rows", typeof(double), "N0", "Rows the operator returned, across every execution."),
            new("ActualExecutions", "Actual Executions", typeof(long), "N0"),
            new("RowsRead", "Rows Read", typeof(long), "N0", "Rows read before the residual predicate was applied.  Many more than Actual Rows means rows read and thrown away."),
            new(RowsIn, "Rows In", typeof(double), "N0", "Rows the operator's inputs handed it - zero for an operator with no inputs, such as a scan or seek.  Actual on an actual plan, estimated for all executions on an estimated one."),
            new(RowsOut, "Rows Out", typeof(double), "N0", "Rows the operator handed on, counted the same way as Rows In."),
            new(RowsDiff, "Rows Diff", typeof(double), "+#,##0;-#,##0;0", "Rows Out less Rows In: positive where the operator introduced rows - a scan or seek reading them, or a join multiplying them - and negative where it removed them.  Sort largest first to find where the plan's rows come from."),
            new(EstimateError, "Estimate Error", typeof(double), null, "How far the row estimate was out, as a multiple either way, comparing actual rows with the estimate for the executions that happened."),
            new(Elapsed, "Elapsed (ms)", typeof(long), "N0"),
            new(Cpu, "CPU (ms)", typeof(long), "N0"),
            new("LogicalReads", "Logical Reads", typeof(long), "N0"),
            new("PhysicalReads", "Physical Reads", typeof(long), "N0"),
            new("MemoryUsed", "Memory Used (KB)", typeof(long), "N0", "Memory grant the operator used."),
            new("Mode", "Mode", typeof(string), null, "Row or batch mode: as it ran on an actual plan, as the optimizer expected on an estimated one."),
            new("Parallel", "Parallel", typeof(string)),
            new(Insights, "Insights", typeof(int), null, "Warnings, missing indexes and DBA Dash's own findings about the operator - what the properties panel shows for it.  Click to go to the operator on the plan, where the panel shows them in full."),
            new(SeekPredicate, "Seek Predicate", typeof(string), null, "The part of the predicate that navigated the index.  Click to open it in full."),
            new(Predicate, "Predicate", typeof(string), null, "The residual predicate, tested against every row the operator reads.  Click to open it in full.")
        ];

        public static DataTable NewTable()
        {
            var table = new DataTable();
            foreach (var column in Columns) table.Columns.Add(column.Name, column.Type);
            table.Columns.Add(WorstSeverity, typeof(int));
            return table;
        }

        /// <summary>
        /// One row per operator, in the plan's own order - parents first, each input after the
        /// operator it feeds - which is the order the reader meets them reading the plan from the left.
        /// </summary>
        public static IEnumerable<(int NodeId, object?[] Values)> Rows(PlanStatement statement, OperatorTimeMode timeMode)
        {
            var includeDatabase = statement.Operators
                .SelectMany(op => op.Objects)
                .Select(o => o.Database)
                .Where(database => !string.IsNullOrEmpty(database))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() > 1;

            foreach (var op in statement.Operators)
            {
                var runtime = op.Runtime;
                var insights = PlanInsights.ForOperator(op, statement);

                yield return (op.NodeId,
                [
                    op.NodeId,
                    op.DisplayName,
                    op.LogicalOp,
                    PlanOperatorClassifier.CategoryName(op.Category),
                    ObjectNames(op, includeDatabase),
                    IndexNames(op),
                    op.CostPercent * 100,
                    op.OperatorCost,
                    op.EstimatedTotalSubtreeCost,
                    op.EstimateRows,
                    op.EstimatedExecutions,
                    op.EstimatedTotalRows,
                    PlanGrids.Value(op.ActualRows),
                    runtime is null ? DBNull.Value : runtime.ActualExecutions,
                    PlanGrids.Value(runtime?.ActualRowsRead),
                    op.RowsIn,
                    op.RowsForDisplay,
                    op.RowsDiff,
                    PlanGrids.Value(op.RowEstimateError),
                    PlanGrids.Value(op.ElapsedMs(timeMode)),
                    PlanGrids.Value(op.CpuMs(timeMode)),
                    PlanGrids.Value(runtime?.ActualLogicalReads),
                    PlanGrids.Value(runtime?.ActualPhysicalReads),
                    PlanGrids.Value(runtime?.UsedMemoryGrantKb),
                    runtime?.ActualExecutionMode ?? op.EstimatedExecutionMode,
                    op.IsParallel ? "Yes" : string.Empty,
                    insights.Count,
                    OneLine(op.SeekPredicate),
                    OneLine(op.Predicate),
                    insights.Count == 0 ? DBNull.Value : (int)insights.Max(i => i.Severity)
                ]);
            }
        }

        /// <summary>
        /// The columns no operator has a value for - an estimated plan has no actuals, and most
        /// plans have no memory consumers or parallelism - so the width goes to the columns that say something.
        /// </summary>
        public static IReadOnlySet<string> EmptyColumns(PlanStatement statement, OperatorTimeMode timeMode)
        {
            var ops = statement.Operators.ToList();
            var actual = ops.Any(op => op.HasRuntime);

            return PlanGrids.Empty(
                ("ActualRows", actual),
                ("ActualExecutions", actual),
                (EstimateError, actual),
                ("Object", ops.Any(op => op.Objects.Count > 0)),
                ("Index", ops.Any(op => op.Objects.Any(o => !string.IsNullOrEmpty(o.Index)))),
                ("RowsRead", ops.Any(op => op.Runtime?.ActualRowsRead is not null)),
                (Elapsed, ops.Any(op => op.ElapsedMs(timeMode) is not null)),
                (Cpu, ops.Any(op => op.CpuMs(timeMode) is not null)),
                ("LogicalReads", ops.Any(op => op.Runtime?.ActualLogicalReads is not null)),
                ("PhysicalReads", ops.Any(op => op.Runtime?.ActualPhysicalReads is not null)),
                ("MemoryUsed", ops.Any(op => op.Runtime?.UsedMemoryGrantKb is > 0)),
                ("Parallel", ops.Any(op => op.IsParallel)),
                (SeekPredicate, ops.Any(op => !string.IsNullOrWhiteSpace(op.SeekPredicate))),
                (Predicate, ops.Any(op => !string.IsNullOrWhiteSpace(op.Predicate))));
        }

        // A Clustered Update names every index it maintains; the table is usually the same for all.
        // The database is left off when every object is in the same one, where it is the same words on
        // every row and pushes the table name out of the column.
        private static string ObjectNames(PlanOperator op, bool includeDatabase) =>
            string.Join(", ", op.Objects.Select(o =>
                {
                    var name = includeDatabase
                        ? o.QualifiedTableName
                        : string.Join(".", new[] { o.Schema, o.Table }.Where(part => !string.IsNullOrEmpty(part)));
                    return string.IsNullOrEmpty(o.Alias) || o.Alias == o.Table || name.Length == 0 ? name : name + " AS " + o.Alias;
                })
                .Where(name => name.Length > 0)
                .Distinct());

        private static string IndexNames(PlanOperator op) =>
            string.Join(", ", op.Objects.Select(o => o.Index).Where(index => !string.IsNullOrEmpty(index)).Distinct());

        // Collapsed onto one line and cut short, so a predicate laid out over many lines fits a row.
        private static string OneLine(string? predicate)
        {
            if (string.IsNullOrWhiteSpace(predicate)) return string.Empty;
            var collapsed = string.Join(' ', predicate.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Length <= MaxPredicateLength ? collapsed : collapsed[..MaxPredicateLength] + "…";
        }
    }

    /// <summary>A line of the plan viewer's Insights list.</summary>
    /// <param name="IsAnalysis">DBA Dash's own finding, rather than a warning SQL Server put in the plan</param>
    /// <param name="Operator">The operators it is about, or "Plan"</param>
    /// <param name="NodeId">The operator to go to, if it is about one</param>
    public sealed record PlanInsightLine(PlanWarningSeverity Severity, bool IsAnalysis, string Operator, string? Title, string? Detail, int? NodeId);

    /// <summary>What the plan viewer's lists have in common.</summary>
    public static class PlanGrids
    {
        internal static object Value<T>(T? value) where T : struct => value is { } v ? v : DBNull.Value;

        internal static IReadOnlySet<string> Empty(params (string Name, bool HasValues)[] columns) =>
            columns.Where(c => !c.HasValues).Select(c => c.Name).ToHashSet();

        /// <summary>How far out an estimate was, as the multiple a reader would say out loud.</summary>
        public static string EstimateError(double error) => error.ToString(error >= 10 ? "0" : "0.#", CultureInfo.InvariantCulture) + "x";

        /// <summary>
        /// The plan's warnings and DBA Dash's own findings in one list, so a reader who has seen a card in the overview
        /// finds it here too.  All in one order, worst first, so an analysis finding that matters more than a plan
        /// warning isn't pushed below it.  Missing indexes are left to their own list, which has the columns and scripts
        /// for them.
        /// </summary>
        public static IReadOnlyList<PlanInsightLine> Insights(PlanStatement statement)
        {
            var rows = new List<PlanInsightLine>();

            foreach (var warning in statement.Warnings)
            {
                // A conversion showplan reported against the statement happens in one operator, and
                // the reader wants that one - so the row names it and goes there, the
                // same as a warning the plan put on an operator itself.
                rows.Add(new PlanInsightLine(warning.Severity, false,
                    warning.Operators.Count == 0 ? "Plan" : warning.OperatorsDescription,
                    warning.Title,
                    warning.Detail,
                    warning.Operators.Count == 0 ? null : warning.Operators[0].NodeId));
            }

            foreach (var op in statement.Operators)
            {
                foreach (var warning in op.Warnings)
                {
                    rows.Add(new PlanInsightLine(warning.Severity, false, op.ToString(), warning.Title, warning.Detail, op.NodeId));
                }
            }

            foreach (var insight in PlanInsights.AnalysisFor(statement))
            {
                rows.Add(new PlanInsightLine(insight.Severity, true,
                    insight.Operators.Count == 0 ? "Plan" : string.Join(", ", insight.Operators.Select(op => op.ToString())),
                    insight.Title,
                    insight.Text,
                    insight.Operator?.NodeId));
            }

            // Stable, so plan level warnings still come before the operators' own within a severity.
            return rows.OrderByDescending(r => r.Severity).ToList();
        }

        /// <summary>
        /// One line about the statement: the shape of the plan, and the two or three
        /// figures that say whether it is worth looking at.
        /// </summary>
        public static string Summarise(PlanStatement statement, int operators)
        {
            var parts = new List<string>
            {
                operators.ToString(CultureInfo.InvariantCulture) + (operators == 1 ? " operator" : " operators"),
                statement.IsActualPlan ? "actual plan" : "estimated plan",
                "cost " + statement.StatementSubTreeCost.ToString("0.###", CultureInfo.InvariantCulture)
            };

            if (statement.DegreeOfParallelism is > 1)
            {
                parts.Add("DOP " + statement.DegreeOfParallelism.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (statement.QueryTimeStats?.ElapsedMs is { } elapsed)
            {
                parts.Add(elapsed.ToString("N0", CultureInfo.InvariantCulture) + " ms elapsed");
            }

            if (statement.MemoryGrant?.GrantedMemoryKb is { } granted)
            {
                parts.Add("grant " + granted.ToString("N0", CultureInfo.InvariantCulture) + " KB");
            }

            return string.Join("  ·  ", parts);
        }
    }
}
