using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DBADash.QueryPlan.Model
{
    /// <summary>
    /// Which table a <see cref="PlanTable"/> is: its database, schema and name compared exactly.  Exactly, because in a
    /// case-sensitive database dbo.Foo and dbo.foo are different tables, and showplan names every object as its catalog
    /// does, so one table never appears in a plan spelt two ways.  Kept apart rather than joined with dots, which names
    /// can contain.
    /// </summary>
    public readonly record struct PlanTableKey(string Database, string Schema, string Name);

    /// <summary>
    /// A table, view or function the plan reads or writes, with the indexes and operators that touch it - one row of the
    /// viewer's Tables tab, from which its definition can be scripted.  Names are compared exactly - see <see cref="PlanTableKey"/>.
    /// </summary>
    public sealed class PlanTable
    {
        internal PlanTable(string database, string schema, string name)
        {
            Database = database;
            Schema = schema;
            Name = name;
        }

        public string Database { get; }

        public string Schema { get; }

        public string Name { get; }

        /// <summary>Which table this is, to tell it apart from the others - the plan's next capture included.</summary>
        public PlanTableKey Key => new(Database, Schema, Name);

        /// <summary>The indexes the plan uses, in the order the plan first uses them.  None for a heap or a function.</summary>
        public IReadOnlyList<string> Indexes => _indexes;

        /// <summary>Every operator that touches it, in statement then node order.</summary>
        public IReadOnlyList<PlanOperator> Operators => _operators;

        /// <summary>How many of the plan's statements touch it.</summary>
        public int StatementCount { get; internal set; }

        /// <summary>schema.name - how it is listed, as the database is the same for nearly every table in a plan.</summary>
        public string SchemaQualifiedName => Schema + "." + Name;

        /// <summary>database.schema.name, unbracketed - for showing; <see cref="Key"/> tells tables apart.</summary>
        public string QualifiedName => Database + "." + Schema + "." + Name;

        /// <summary>Seeks on any of its indexes - lookups not included.</summary>
        public int Seeks { get; private set; }

        /// <summary>Scans of the heap or any of its indexes.</summary>
        public int Scans { get; private set; }

        /// <summary>Key and RID lookups - columns fetched that the index read didn't cover.</summary>
        public int Lookups { get; private set; }

        /// <summary>Operators that insert, update, delete or merge rows.</summary>
        public int Writes { get; private set; }

        /// <summary>The estimated cost of its operators - their own, not their subtrees.</summary>
        public double EstimatedCost { get; private set; }

        /// <summary><see cref="EstimatedCost"/> as a share of the plan's total, from 0 to 1.</summary>
        public double CostPercent { get; private set; }

        /// <summary>True when the plan has actual runtime figures for its operators - the totals below are null otherwise.</summary>
        public bool HasRuntime { get; private set; }

        /// <summary>How many times its operators ran, all added up.</summary>
        public long? Executions { get; private set; }

        /// <summary>Rows its seeks, scans and lookups read - before a residual predicate threw any away.</summary>
        public long? RowsRead { get; private set; }

        /// <summary>Pages its operators read, as STATISTICS IO reports them - LOB pages not included.</summary>
        public long? LogicalReads { get; private set; }

        /// <summary>LOB pages its operators read, which STATISTICS IO lists apart.</summary>
        public long? LobLogicalReads { get; private set; }

        /// <summary>
        /// The rows the optimizer believed the table had when it compiled the plan - the largest TableCardinality of its
        /// operators - or null when none says.  As at compile time, so it can be out of date; in an estimated plan too.
        /// </summary>
        public double? EstimatedRows { get; private set; }

        /// <summary>How each index is used: one entry per index and access - a seek and a scan of the same index are two.</summary>
        public IReadOnlyList<PlanTableIndexAccess> IndexAccess => _access;

        /// <summary>
        /// The indexes the optimizer suggested for it, best first.  The same suggestion from several statements is
        /// listed once, with the highest impact.
        /// </summary>
        public IReadOnlyList<PlanMissingIndex> MissingIndexes => _missingIndexes;

        /// <summary>Each index and how the plan uses it, one a line: "IX_Score: Index Seek x2 - 3 executions, 500 rows read, 6 logical reads".</summary>
        public string DescribeAccess()
        {
            var lines = _access.Select(access =>
            {
                var line = (access.Index ?? (access.Access == PlanTableAccess.Other ? Name : "Heap")) + ": " + access.OperatorName;
                if (access.Operators > 1) line += " x" + access.Operators.ToString(CultureInfo.CurrentCulture);

                var figures = new List<string>(3);
                if (access.Executions is { } executions) figures.Add(Count(executions, "execution"));
                if (access.RowsRead is { } rows) figures.Add(Count(rows, "row") + " read");
                if (access.LogicalReads is { } reads) figures.Add(Count(reads, "logical read"));
                return figures.Count == 0 ? line : line + " - " + string.Join(", ", figures);
            });
            return string.Join(Environment.NewLine, lines);

            static string Count(long value, string noun) =>
                value.ToString("N0", CultureInfo.CurrentCulture) + " " + noun + (value == 1 ? string.Empty : "s");
        }

        internal readonly List<string> _indexes = [];
        internal readonly List<PlanOperator> _operators = [];
        private readonly List<PlanTableIndexAccess> _access = [];
        private List<PlanMissingIndex> _missingIndexes = [];

        /// <summary>Works out the totals from <see cref="Operators"/>, once they are all in.</summary>
        internal void Summarize(double planCost, IEnumerable<PlanMissingIndex> missingIndexes)
        {
            foreach (var op in _operators)
            {
                var access = PlanTableIndexAccess.AccessOf(op);
                switch (access)
                {
                    case PlanTableAccess.Seek: Seeks++; break;
                    case PlanTableAccess.Scan: Scans++; break;
                    case PlanTableAccess.Lookup: Lookups++; break;
                    case PlanTableAccess.Write: Writes++; break;
                }

                EstimatedCost += op.OperatorCost;
                if (op.TableCardinality is { } cardinality && cardinality > (EstimatedRows ?? -1)) EstimatedRows = cardinality;

                // An operator maintaining several indexes lists each of them - its figures go to the first.
                var index = op.Objects.FirstOrDefault(Matches)?.Index;
                var entry = _access.FirstOrDefault(a => a.Access == access && a.Kind == op.Kind &&
                                                        string.Equals(a.Index, index, StringComparison.Ordinal));
                if (entry == null)
                {
                    entry = new PlanTableIndexAccess(index, access, op.Kind, op.DisplayName);
                    _access.Add(entry);
                }

                entry.Add(op);

                if (op.Runtime is not { } runtime) continue;

                HasRuntime = true;
                Executions = (Executions ?? 0) + runtime.ActualExecutions;
                if (PlanTableIndexAccess.Reads(access)) RowsRead = (RowsRead ?? 0) + (runtime.ActualRowsRead ?? runtime.ActualRows);
                if (runtime.ActualLogicalReads is { } reads) LogicalReads = (LogicalReads ?? 0) + reads;
                if (runtime.ActualLobLogicalReads is { } lob) LobLogicalReads = (LobLogicalReads ?? 0) + lob;
            }

            CostPercent = planCost > 0 ? Math.Min(1, EstimatedCost / planCost) : 0;

            _missingIndexes = missingIndexes
                .Where(m => !m.IsTempTable &&
                            string.Equals(m.Database, Database, StringComparison.Ordinal) &&
                            string.Equals(m.Schema, Schema, StringComparison.Ordinal) &&
                            string.Equals(m.Table, Name, StringComparison.Ordinal))
                .GroupBy(m => m.CreateStatement, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(m => m.Impact).First())
                .OrderByDescending(m => m.Impact)
                .ToList();
        }

        /// <summary>True when <paramref name="reference"/> names this table, whichever of its indexes it uses.</summary>
        public bool Matches(PlanObjectReference? reference) =>
            reference is not null &&
            string.Equals(reference.Database, Database, StringComparison.Ordinal) &&
            string.Equals(reference.Schema, Schema, StringComparison.Ordinal) &&
            string.Equals(reference.Table, Name, StringComparison.Ordinal);

        public override string ToString() => QualifiedName;
    }

    /// <summary>How an operator gets at a table - see <see cref="PlanTable"/>.</summary>
    public enum PlanTableAccess
    {
        Seek,
        Scan,
        Lookup,
        Write,

        /// <summary>Anything else that names it - a table-valued function, a remote query.</summary>
        Other
    }

    /// <summary>One index of a <see cref="PlanTable"/> and one way the plan gets at it, with the figures of the operators that do.</summary>
    public sealed class PlanTableIndexAccess
    {
        internal PlanTableIndexAccess(string? index, PlanTableAccess access, PlanOperatorKind kind, string operatorName)
        {
            Index = index;
            Access = access;
            Kind = kind;
            OperatorName = operatorName;
        }

        /// <summary>The index, or null for a heap or a function.</summary>
        public string? Index { get; }

        public PlanTableAccess Access { get; }

        internal PlanOperatorKind Kind { get; }

        /// <summary>The operator, as the plan draws it - Index Seek, Key Lookup, Clustered Index Insert.</summary>
        public string OperatorName { get; }

        /// <summary>How many operators get at it this way.</summary>
        public int Operators { get; private set; }

        public long? Executions { get; private set; }

        /// <summary>Rows read - null for a write, or without runtime figures.</summary>
        public long? RowsRead { get; private set; }

        public long? LogicalReads { get; private set; }

        internal void Add(PlanOperator op)
        {
            Operators++;
            if (op.Runtime is not { } runtime) return;

            Executions = (Executions ?? 0) + runtime.ActualExecutions;
            if (Reads(Access)) RowsRead = (RowsRead ?? 0) + (runtime.ActualRowsRead ?? runtime.ActualRows);
            if (runtime.ActualLogicalReads is { } reads) LogicalReads = (LogicalReads ?? 0) + reads;
        }

        internal static bool Reads(PlanTableAccess access) => access is PlanTableAccess.Seek or PlanTableAccess.Scan or PlanTableAccess.Lookup;

        internal static PlanTableAccess AccessOf(PlanOperator op) => AccessOf(op.Kind);

        internal static PlanTableAccess AccessOf(PlanOperatorKind kind) => kind switch
        {
            PlanOperatorKind.ClusteredIndexSeek or PlanOperatorKind.NonClusteredIndexSeek => PlanTableAccess.Seek,
            PlanOperatorKind.TableScan or PlanOperatorKind.ClusteredIndexScan or PlanOperatorKind.NonClusteredIndexScan
                or PlanOperatorKind.ColumnstoreIndexScan => PlanTableAccess.Scan,
            PlanOperatorKind.KeyLookup or PlanOperatorKind.RidLookup => PlanTableAccess.Lookup,
            PlanOperatorKind.Insert or PlanOperatorKind.Update or PlanOperatorKind.Delete or PlanOperatorKind.Merge
                or PlanOperatorKind.ClusteredUpdate => PlanTableAccess.Write,
            _ => PlanTableAccess.Other
        };
    }

    /// <summary>
    /// The tables, views and functions in a plan whose definition can be looked up - see <see cref="PlanTable"/>.
    ///
    /// Left out, because there is no definition anywhere to look up: table variables and table-valued parameters (@t),
    /// temp tables (#t - in tempdb under a different name, and only for the session that made them), worktables and
    /// other objects showplan names without a database, and the system objects in the sys and INFORMATION_SCHEMA
    /// schemas that a catalog view query reads.
    /// </summary>
    public static class PlanTables
    {
        /// <summary>Every table the plan touches, across all its statements, ordered by database, schema and name.</summary>
        public static IReadOnlyList<PlanTable> In(ExecutionPlan plan) => In(plan.Statements);

        /// <summary>The tables one statement touches - its cost shares are of the statement's cost.</summary>
        public static IReadOnlyList<PlanTable> In(PlanStatement statement) => In([statement]);

        /// <summary>
        /// The tables <paramref name="statements"/> touch, ordered by database, schema and name.  Cost shares are of those
        /// statements' cost, and missing indexes those statements suggested.
        /// </summary>
        public static IReadOnlyList<PlanTable> In(IReadOnlyCollection<PlanStatement> statements)
        {
            var tables = new Dictionary<PlanTableKey, PlanTable>();

            foreach (var statement in statements)
            {
                var seen = new HashSet<PlanTable>();
                foreach (var op in statement.Operators.OrderBy(op => op.NodeId))
                {
                    foreach (var reference in op.Objects.Where(IsScriptable))
                    {
                        var key = new PlanTableKey(reference.Database!, reference.Schema!, reference.Table!);
                        if (!tables.TryGetValue(key, out var table))
                        {
                            table = new PlanTable(reference.Database!, reference.Schema!, reference.Table!);
                            tables.Add(key, table);
                        }

                        if (!table._operators.Contains(op)) table._operators.Add(op);
                        if (!string.IsNullOrEmpty(reference.Index) &&
                            !table._indexes.Contains(reference.Index!, StringComparer.Ordinal))
                        {
                            table._indexes.Add(reference.Index!);
                        }

                        if (seen.Add(table)) table.StatementCount++;
                    }
                }
            }

            var planCost = statements.Where(s => s.HasPlan).Sum(s => s.StatementSubTreeCost);
            var missingIndexes = statements.SelectMany(s => s.MissingIndexes).ToList();
            foreach (var table in tables.Values) table.Summarize(planCost, missingIndexes);

            return tables.Values
                .OrderBy(t => t.Database, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.QualifiedName, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>True when the object is one whose definition can be looked up - see <see cref="PlanTables"/>.</summary>
        public static bool IsScriptable(PlanObjectReference? reference)
        {
            if (reference is null) return false;
            if (string.IsNullOrEmpty(reference.Database) || string.IsNullOrEmpty(reference.Schema) || string.IsNullOrEmpty(reference.Table)) return false;
            if (reference.IsTableVariable || reference.Table!.StartsWith('#')) return false;
            if (string.Equals(reference.Database, "mssqlsystemresource", StringComparison.OrdinalIgnoreCase)) return false;
            return !(string.Equals(reference.Schema, "sys", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(reference.Schema, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The table <paramref name="reference"/> names, or null when it isn't one of <paramref name="tables"/>.</summary>
        public static PlanTable? Find(IEnumerable<PlanTable> tables, PlanObjectReference? reference) =>
            tables.FirstOrDefault(t => t.Matches(reference));

        /// <summary>The first table the operator touches that can be scripted, or null.</summary>
        public static PlanTable? For(IEnumerable<PlanTable> tables, PlanOperator? op) =>
            op is null ? null : op.Objects.Where(IsScriptable).Select(o => Find(tables, o)).FirstOrDefault(t => t is not null);
    }
}
