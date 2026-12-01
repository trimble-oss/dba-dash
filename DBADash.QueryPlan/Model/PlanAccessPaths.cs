using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DBADash.QueryPlan.Model
{
    /// <summary>
    /// One reference to a table in a statement: the table, and the alias the query gave it.  Two references to the same
    /// table under different aliases - a self-join - are two instances, read separately.
    /// </summary>
    public readonly record struct PlanTableInstance(string Database, string Schema, string Table, string? Alias)
    {
        public PlanTableKey Key => new(Database, Schema, Table);

        /// <summary>True when <paramref name="column"/> is this instance's: its table and alias, where it names them.</summary>
        public bool Owns(PlanColumnReference column) =>
            column.Table is not null &&
            string.Equals(column.Table, Table, StringComparison.Ordinal) &&
            string.Equals(column.Alias ?? string.Empty, Alias ?? string.Empty, StringComparison.Ordinal) &&
            (column.Schema is null || string.Equals(column.Schema, Schema, StringComparison.Ordinal)) &&
            (column.Database is null || string.Equals(column.Database, Database, StringComparison.Ordinal));

        internal static PlanTableInstance? Of(PlanOperator op) =>
            op.PrimaryObject is { Table: { Length: > 0 } table } target
                ? new PlanTableInstance(target.Database ?? string.Empty, target.Schema ?? string.Empty, table, string.IsNullOrEmpty(target.Alias) ? null : target.Alias)
                : null;

        public override string ToString() => Schema + "." + Table + (Alias is null ? string.Empty : " AS " + Alias);
    }

    /// <summary>A column an operator outside an access path does something with - joins on it, sorts by it, returns it.</summary>
    public readonly record struct PlanColumnConsumer(PlanOperator? Operator, PlanColumnRole Role)
    {
        /// <summary>"joined at Hash Match (node 0)", "returned by the statement".</summary>
        public string Describe() =>
            Operator is null
                ? "returned by the statement"
                : Verb + " at " + Operator.DisplayName + " (node " + Operator.NodeId.ToString(CultureInfo.InvariantCulture) + ")";

        /// <summary>What the operator does with the column: "joined", "filtered" or "used" - or "returned" by the statement.</summary>
        public string Verb => Operator is null
            ? "returned"
            : Role switch
            {
                PlanColumnRole.Join or PlanColumnRole.OuterReference or PlanColumnRole.SeekValue => "joined",
                PlanColumnRole.Filter or PlanColumnRole.Residual or PlanColumnRole.SeekKey or PlanColumnRole.Probe => "filtered",
                _ => "used"
            };
    }

    /// <summary>
    /// How a statement gets at one instance of a table: the reads that together produce its rows - a seek and the key
    /// lookup that fetches the columns the index lacks, two seeks joined on the clustering key (index intersection) and
    /// their lookup, or a single scan - and what the rest of the plan does with its columns.
    ///
    /// A missing index suggestion is for an access path like this, not for the one operator that happens to read the
    /// table first: its key columns are what the path filters on, or what a join above it joins on, and its included
    /// columns are what the path hands on - which can come from the lookup rather than the seek.
    /// </summary>
    public sealed class PlanAccessPath
    {
        internal PlanAccessPath(PlanTableInstance instance, List<PlanOperator> reads, List<PlanOperator> joins)
        {
            Instance = instance;
            Reads = reads.OrderBy(op => op.NodeId).ToList();
            Joins = joins.OrderBy(op => op.NodeId).ToList();
            Lookups = Reads.Where(op => op.Kind is PlanOperatorKind.KeyLookup or PlanOperatorKind.RidLookup).ToList();
            Driver = Reads.FirstOrDefault(op => !Lookups.Contains(op)) ?? Reads[0];
            Intersection = Joins.FirstOrDefault(op => op.Kind != PlanOperatorKind.NestedLoops);
        }

        public PlanTableInstance Instance { get; }

        /// <summary>The seeks, scans and lookups of the instance that make up the path, in node order.</summary>
        public IReadOnlyList<PlanOperator> Reads { get; }

        /// <summary>The joins inside the path: the nested loops that drive a lookup, the join that intersects two indexes.</summary>
        public IReadOnlyList<PlanOperator> Joins { get; }

        public IReadOnlyList<PlanOperator> Lookups { get; }

        /// <summary>The read the path starts from - the seek or scan, not a lookup.</summary>
        public PlanOperator Driver { get; }

        /// <summary>The join that intersects two of the table's indexes, where the path has one.</summary>
        public PlanOperator? Intersection { get; }

        public IEnumerable<PlanOperator> Operators => Reads.Concat(Joins).OrderBy(op => op.NodeId);

        /// <summary>
        /// Operators between a read and the path's join that only pass its rows on - a Sort ahead of a merge join, a
        /// Compute Scalar, a parallelism exchange.  Part of the path, so a sort on the row locator isn't taken for the
        /// plan using the column.
        /// </summary>
        public IReadOnlyList<PlanOperator> Intermediates { get; internal set; } = [];

        /// <summary>The kinds of operator that only pass a read's rows on to the join that completes its path.</summary>
        internal static bool PassesRowsOn(PlanOperator op) =>
            op.Kind is PlanOperatorKind.Sort or PlanOperatorKind.ComputeScalar or PlanOperatorKind.GatherStreams
                or PlanOperatorKind.RepartitionStreams or PlanOperatorKind.DistributeStreams;

        /// <summary>Where the path filters each column: its seeks' keys, its residual predicates, its bitmap probes.</summary>
        public IReadOnlyList<(PlanOperator Operator, PlanColumnUse Use)> Filters { get; private set; } = [];

        /// <summary>
        /// Parameters the plan was compiled for as NULL that the path's reads compare a column with - "col &gt;= @from" - or
        /// that a Filter over them tests on its own - "@flag = 1" - where a NULL matches nothing, so the optimizer expected
        /// next to no rows.  Empty when there are none, and for a parameter that ran as NULL as well.
        /// </summary>
        public IReadOnlyList<string> NullCompiledParameters { get; private set; } = [];

        internal static bool IsNull(string? value) => string.Equals(value, "NULL", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when <paramref name="op"/>'s predicates - a seek's, a residual, a filter's, a join's - compare with
        /// <paramref name="parameter"/> where a NULL matches nothing: not an IS NULL test, not under an OR, and not an
        /// expression the operator computes, which filters nothing.
        /// </summary>
        internal static bool ComparesWith(PlanOperator op, string parameter) =>
            op.ColumnUses.Any(use => use.Role is PlanColumnRole.Residual or PlanColumnRole.SeekValue or PlanColumnRole.Filter or PlanColumnRole.Join &&
                                     use.NullMatchesNothing && use.Column.Table is null &&
                                     string.Equals(use.Column.Column, parameter, StringComparison.OrdinalIgnoreCase));

        /// <summary>What the rest of the plan does with each column the path hands on, by column.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<PlanColumnConsumer>> Consumers { get; private set; } =
            new Dictionary<string, IReadOnlyList<PlanColumnConsumer>>();

        /// <summary>
        /// True when another path reads the same table under the same alias - or none - so the columns the rest of the
        /// plan uses can't be told apart between them.
        /// </summary>
        public bool SharesInstance { get; internal set; }

        public bool HasBitmap => Filters.Any(f => f.Use.Role == PlanColumnRole.Probe);

        /// <summary>The columns the path filters on - a bitmap probe's column is a join's, not a filter's.</summary>
        public IEnumerable<string> FilteredColumns => Filters.Where(f => f.Use.Role != PlanColumnRole.Probe)
            .Select(f => f.Use.Column.Column!).Distinct(StringComparer.Ordinal);

        /// <summary>True when the path, or the plan above it, joins on <paramref name="column"/>.</summary>
        public bool IsJoinedOn(string column) =>
            Filters.Any(f => f.Use.Role == PlanColumnRole.Probe && string.Equals(f.Use.Column.Column, column, StringComparison.Ordinal)) ||
            Consumers.GetValueOrDefault(column)?.Any(c => c.Role is PlanColumnRole.Join or PlanColumnRole.OuterReference or PlanColumnRole.SeekValue) == true;

        /// <summary>Every column of the instance the path filters on or hands on - what an index serving it has to hold.</summary>
        public IReadOnlySet<string> Columns { get; private set; } = new HashSet<string>();

        /// <summary>The table's rows when the plan was compiled, where its reads say.</summary>
        public double? TableRows => Reads.Max(op => op.TableCardinality);

        /// <summary>Rows the path produces each time it runs, as estimated without any row goal.</summary>
        public double EstimatedRowsPerExecution { get; private set; }

        /// <summary>The same under the row goal the plan was compiled with, where one cut the estimate.</summary>
        public double? RowGoalRowsPerExecution { get; private set; }

        /// <summary>Rows it produced each time it ran, in an actual plan.</summary>
        public double? ActualRowsPerExecution { get; private set; }

        /// <summary>How many times its lookups were estimated to run, all together - none without lookups.</summary>
        public double EstimatedLookups => Lookups.Sum(op => op.EstimatedExecutions);

        /// <summary>How many times its lookups ran, in an actual plan.</summary>
        public long? ActualLookups => Lookups.Count > 0 && Lookups.All(op => op.Runtime is not null) ? Lookups.Sum(op => op.Runtime!.ActualExecutions) : null;

        /// <summary>"Index Seek on IX_Orders_Customer (node 2), Key Lookup on PK_Orders (node 4)" - its operators, in node order.</summary>
        public string Describe() => string.Join(", ", Operators.Select(Describe));

        internal static string Describe(PlanOperator op)
        {
            var index = op.PrimaryObject?.Index;
            return op.DisplayName + (string.IsNullOrEmpty(index) ? string.Empty : " on " + index) +
                   " (node " + op.NodeId.ToString(CultureInfo.InvariantCulture) + ")";
        }

        internal void Summarize(PlanStatement statement, PlanOperator? root)
        {
            var inPath = new HashSet<PlanOperator>(Operators.Concat(Intermediates));

            // A lookup's seek is on the row locator another read handed it: it finds rows rather than filtering them.  A
            // range seek names its column at both ends, which is kept: its start and end are what make it a range.
            Filters = Reads
                .SelectMany(op => op.ColumnUses
                    .Where(use => (use.Role is PlanColumnRole.Residual or PlanColumnRole.Probe ||
                                   (use.Role == PlanColumnRole.SeekKey && !Lookups.Contains(op))) &&
                                  Instance.Owns(use.Column) && use.Column.Column is not null)
                    .DistinctBy(use => (use.Role, use.Column.Column, use.WrappedIn, use.Comparison))
                    .Select(use => (op, use)))
                .ToList();

            // A parameter compiled as NULL that the reads compare with: the comparison matches nothing, so the optimizer
            // expected next to no rows here.  Not one that ran as NULL too - then nothing is what it got.
            var compiledNull = statement.Parameters
                .Where(p => IsNull(p.CompiledValue) && !IsNull(p.RuntimeValue))
                .Select(p => p.Name)
                .ToList();
            var gates = compiledNull.Count == 0 ? [] : Gates().ToList();
            NullCompiledParameters = compiledNull.Where(name => Reads.Concat(gates).Any(op => ComparesWith(op, name))).ToList();

            // Pass-through output lists say nothing - the optimizer prunes them to what is needed above - so a column counts
            // as used where an operator joins on it, filters it, sorts or computes with it, and where the statement returns it.
            var consumers = new Dictionary<string, List<PlanColumnConsumer>>(StringComparer.Ordinal);
            foreach (var op in statement.Operators.Where(op => !inPath.Contains(op)))
            {
                // Another read of the same instance: its own filters are its own, not this path's columns being used.  And
                // a column's values only flow up, so an operator that has none of this path's reads below it is using
                // another read's - which, with the same name, only the tree can tell apart.
                if (SharesInstance && (PlanTableInstance.Of(op) == Instance || !Reads.Any(read => IsBelow(read, op)))) continue;

                foreach (var use in op.ColumnUses.Where(u => u.Role != PlanColumnRole.Defined && Instance.Owns(u.Column) && u.Column.Column is not null))
                {
                    Add(use.Column.Column!, new PlanColumnConsumer(op, use.Role));
                }
            }

            foreach (var column in root?.OutputList.Where(c => Instance.Owns(c) && c.Column is not null) ?? [])
            {
                Add(column.Column!, new PlanColumnConsumer(null, PlanColumnRole.Other));
            }

            Consumers = consumers.ToDictionary(c => c.Key, c => (IReadOnlyList<PlanColumnConsumer>)c.Value, StringComparer.Ordinal);
            Columns = FilteredColumns.Concat(Consumers.Keys).ToHashSet(StringComparer.Ordinal);

            EstimateRows();
            return;

            // Filters over the path that test only parameters - "AND @flag = 1", which decides whether the reads run at all.  The
            // optimizer estimates the reads for it too.  Only ones straight above the path: past a join the rows aren't its alone.
            IEnumerable<PlanOperator> Gates()
            {
                for (var op = Driver.Parent; op is not null && (inPath.Contains(op) || PassesRowsOn(op) || op.Kind == PlanOperatorKind.Filter); op = op.Parent)
                {
                    var tested = op.Kind == PlanOperatorKind.Filter ? op.ColumnUses.Where(use => use.Role == PlanColumnRole.Filter).ToList() : [];
                    if (tested.Count > 0 && tested.All(IsConstant)) yield return op;
                }

                // A parameter, or the constant expression showplan names for a comparison of one.
                static bool IsConstant(PlanColumnUse use) =>
                    use.Column is { Table: null, Column: { } column } &&
                    (column.StartsWith('@') || column.StartsWith("ConstExpr", StringComparison.Ordinal));
            }

            void Add(string column, PlanColumnConsumer consumer)
            {
                if (!consumers.TryGetValue(column, out var list)) consumers[column] = list = [];
                if (!list.Contains(consumer)) list.Add(consumer);
            }
        }

        /// <summary>
        /// The rows the path produces each time it runs: its driving read's - or its intersection's - times the share of
        /// them each lookup's residual predicate lets through.
        ///
        /// A lookup runs once for each row it is handed and finds one row, so without a residual predicate it lets them
        /// all through.  With one, showplan gives the lookup the rows it lets through across all its executions - 13,320
        /// for 40,000 lookups - rather than per execution as for other operators on the inner side of a loop, so the
        /// share is that over its executions.
        /// </summary>
        private void EstimateRows()
        {
            // Estimates are for one execution already; actual figures are for all of them.
            var source = Intersection ?? Driver;
            var passed = Lookups.Aggregate(1.0, (share, lookup) => share * LetThrough(lookup));

            EstimatedRowsPerExecution = (source.EstimateRowsWithoutRowGoal ?? source.EstimateRows) * passed;
            if (source.EstimateRowsWithoutRowGoal is { } withoutGoal && withoutGoal > source.EstimateRows)
            {
                RowGoalRowsPerExecution = source.EstimateRows * passed;
            }

            if (source.Runtime is { } runtime && Lookups.All(op => op.Runtime is not null))
            {
                var produced = Lookups.Count > 0 ? Lookups.Min(op => op.Runtime!.ActualRows) : runtime.ActualRows;
                ActualRowsPerExecution = (double)produced / Math.Max(1, runtime.LogicalExecutions);
            }
        }

        private static bool IsBelow(PlanOperator op, PlanOperator ancestor)
        {
            for (var parent = op.Parent; parent is not null; parent = parent.Parent)
            {
                if (ReferenceEquals(parent, ancestor)) return true;
            }

            return false;
        }

        /// <summary>The share of the rows it's handed a lookup lets through - see <see cref="EstimateRows"/>.</summary>
        private double LetThrough(PlanOperator lookup) =>
            lookup.ColumnUses.Any(u => u.Role == PlanColumnRole.Residual)
                ? Math.Min(1, lookup.EstimateRows / Math.Max(1, lookup.EstimatedExecutions))
                : 1;

        public override string ToString() => Instance + ": " + Describe();
    }

    /// <summary>Which access path a missing index suggestion is for, or the ones it could be when the plan can't say.</summary>
    public sealed record PlanAccessMatch(PlanAccessPath? Path, IReadOnlyList<PlanAccessPath> Candidates)
    {
        /// <summary>True when more than one path could be the one, and nothing in the plan tells them apart.</summary>
        public bool IsAmbiguous => Path is null && Candidates.Count > 1;
    }

    /// <summary>
    /// The access paths of a statement - see <see cref="PlanAccessPath"/>.
    ///
    /// Reads of one instance of a table are one path when one locates rows for the other: a key or RID lookup, a seek
    /// for the row-locating column the other read handed it, or a join of two of the table's indexes on that column.
    /// The test is that the read or join matches the instance's column with the same column of the same instance -
    /// OrderID = OrderID - which is what locating a row is; a self-join matches different columns (OrderID = ParentID)
    /// or different aliases, and stays apart.
    /// </summary>
    public static class PlanAccessPaths
    {
        public static IReadOnlyList<PlanAccessPath> In(PlanStatement statement)
        {
            ArgumentNullException.ThrowIfNull(statement);

            var reads = statement.Operators
                .Where(op => PlanTableIndexAccess.AccessOf(op) is PlanTableAccess.Seek or PlanTableAccess.Scan or PlanTableAccess.Lookup &&
                             PlanTableInstance.Of(op) is not null)
                .ToList();
            if (reads.Count == 0) return [];

            var parent = reads.ToDictionary(op => op, op => op);
            var joins = new Dictionary<PlanOperator, List<PlanOperator>>();

            // A read that locates its rows by the row-locating column of another read of the same instance: joined to the
            // nearest read of the instance on the outer side of the nested loops that drives it.
            foreach (var read in reads.Where(LocatesRows))
            {
                var instance = PlanTableInstance.Of(read)!.Value;
                for (var (child, ancestor) = (read, read.Parent); ancestor is not null; (child, ancestor) = (ancestor, ancestor.Parent))
                {
                    if (ancestor.Kind != PlanOperatorKind.NestedLoops || ancestor.Children.Count < 2 || ReferenceEquals(ancestor.Children[0], child)) continue;

                    var outer = Subtree(ancestor.Children[0]).Where(op => parent.ContainsKey(op) && PlanTableInstance.Of(op) == instance).ToList();
                    if (outer.Count == 0) continue;

                    foreach (var other in outer) Union(read, other);
                    AddJoin(read, ancestor);
                    break;
                }
            }

            // Two of the table's indexes joined on the row-locating column: index intersection.
            foreach (var join in statement.Operators.Where(op => op.Kind is PlanOperatorKind.HashMatchJoin or PlanOperatorKind.MergeJoin or PlanOperatorKind.AdaptiveJoin && op.Children.Count >= 2))
            {
                if (IntersectedInstance(join) is not { } instance) continue;

                var sides = join.Children.Take(2)
                    .Select(side => Subtree(side).Where(op => parent.ContainsKey(op) && PlanTableInstance.Of(op) == instance).ToList())
                    .ToList();
                if (sides.Any(side => side.Count == 0)) continue;

                var first = sides[0][0];
                foreach (var other in sides.SelectMany(side => side)) Union(first, other);
                AddJoin(first, join);
            }

            var paths = reads.GroupBy(Find)
                .Select(group =>
                {
                    var members = group.ToList();
                    var pathJoins = members.SelectMany(m => joins.GetValueOrDefault(m) ?? []).Distinct().ToList();
                    return new PlanAccessPath(PlanTableInstance.Of(members[0])!.Value, members, pathJoins);
                })
                .OrderBy(path => path.Driver.NodeId)
                .ToList();

            foreach (var path in paths)
            {
                path.SharesInstance = paths.Count(p => p.Instance == path.Instance) > 1;

                // What lies between each read and the join that completes its path, where it only passes the rows on.
                var between = new List<PlanOperator>();
                foreach (var join in path.Joins)
                {
                    foreach (var read in path.Reads)
                    {
                        var chain = new List<PlanOperator>();
                        var ancestor = read.Parent;
                        while (ancestor is not null && !ReferenceEquals(ancestor, join) && PlanAccessPath.PassesRowsOn(ancestor))
                        {
                            chain.Add(ancestor);
                            ancestor = ancestor.Parent;
                        }

                        if (ReferenceEquals(ancestor, join)) between.AddRange(chain);
                    }
                }

                path.Intermediates = between.Distinct().ToList();
            }

            var root = statement.Operators.FirstOrDefault(op => op.Parent is null);
            foreach (var path in paths) path.Summarize(statement, root);
            return paths;

            PlanOperator Find(PlanOperator read)
            {
                while (!ReferenceEquals(parent[read], read)) read = parent[read] = parent[parent[read]];
                return read;
            }

            void Union(PlanOperator a, PlanOperator b)
            {
                var (rootA, rootB) = (Find(a), Find(b));
                if (!ReferenceEquals(rootA, rootB)) parent[rootB] = rootA;
            }

            void AddJoin(PlanOperator read, PlanOperator join)
            {
                if (!joins.TryGetValue(read, out var list)) joins[read] = list = [];
                if (!list.Contains(join)) list.Add(join);
            }
        }

        /// <summary>
        /// True for a read that finds its rows by a row locator another read handed it: a key or RID lookup, or a seek
        /// whose every value is the same column of the same instance it seeks on.
        /// </summary>
        private static bool LocatesRows(PlanOperator read)
        {
            if (read.Kind is PlanOperatorKind.KeyLookup or PlanOperatorKind.RidLookup) return true;
            if (PlanTableIndexAccess.AccessOf(read) != PlanTableAccess.Seek) return false;

            var instance = PlanTableInstance.Of(read)!.Value;
            var keys = read.ColumnUses.Where(u => u.Role == PlanColumnRole.SeekKey).Select(u => u.Column).ToList();
            var values = read.ColumnUses.Where(u => u.Role == PlanColumnRole.SeekValue).Select(u => u.Column).ToList();
            return values.Count > 0 && values.Count == keys.Count &&
                   values.All(v => keys.Any(k => SameLocator(instance, k, v)));
        }

        /// <summary>The instance a join joins to itself on its row-locating columns, or null when it joins anything else.</summary>
        private static PlanTableInstance? IntersectedInstance(PlanOperator join)
        {
            var columns = join.ColumnUses.Where(u => u.Role == PlanColumnRole.Join).Select(u => u.Column).ToList();
            if (columns.Count < 2) return null;

            var instances = join.Children.Take(2).SelectMany(Subtree).Select(PlanTableInstance.Of).OfType<PlanTableInstance>().Distinct().ToList();
            foreach (var instance in instances)
            {
                // Every join column is the instance's - or a bookmark - and each one is matched with itself.
                if (columns.All(c => instance.Owns(c) || IsBookmark(c)) &&
                    columns.GroupBy(c => c.Column, StringComparer.Ordinal).All(g => g.Count() >= 2))
                {
                    return instance;
                }
            }

            return null;
        }

        private static bool SameLocator(PlanTableInstance instance, PlanColumnReference key, PlanColumnReference value) =>
            string.Equals(key.Column, value.Column, StringComparison.Ordinal) &&
            ((instance.Owns(key) && instance.Owns(value)) || (IsBookmark(key) && IsBookmark(value)));

        /// <summary>A heap's row locator, or a uniquifier: named by the plan, with no table.</summary>
        private static bool IsBookmark(PlanColumnReference column) =>
            column.Table is null && column.Column is { } name &&
            (name.StartsWith("Bmk", StringComparison.Ordinal) || name.StartsWith("Uniq", StringComparison.Ordinal));

        private static IEnumerable<PlanOperator> Subtree(PlanOperator op)
        {
            yield return op;
            foreach (var child in op.Children)
            {
                foreach (var descendant in Subtree(child)) yield return descendant;
            }
        }

        /// <summary>
        /// The access path <paramref name="index"/> is for: the path on its table whose columns hold every column it
        /// asks for - preferring the one that filters or joins on its key columns where more than one does.  None when
        /// no path holds them all, and several when the plan can't tell which.
        /// </summary>
        public static PlanAccessMatch Match(IReadOnlyList<PlanAccessPath> paths, PlanMissingIndex index)
        {
            ArgumentNullException.ThrowIfNull(paths);
            ArgumentNullException.ThrowIfNull(index);

            var candidates = paths.Where(p =>
                    string.Equals(p.Instance.Table, index.Table, StringComparison.Ordinal) &&
                    string.Equals(p.Instance.Schema, index.Schema ?? string.Empty, StringComparison.Ordinal) &&
                    string.Equals(p.Instance.Database, index.Database ?? string.Empty, StringComparison.Ordinal))
                .ToList();
            if (candidates.Count == 0) return new PlanAccessMatch(null, []);

            var keys = index.EqualityColumns.Concat(index.InequalityColumns).ToList();
            var wanted = keys.Concat(index.IncludedColumns).ToList();
            var holding = candidates.Where(p => wanted.All(p.Columns.Contains)).ToList();

            if (holding.Count == 1) return new PlanAccessMatch(holding[0], holding);
            if (holding.Count == 0) return new PlanAccessMatch(null, candidates);

            var keyed = holding.Where(p => keys.All(k => p.FilteredColumns.Contains(k, StringComparer.Ordinal) || p.IsJoinedOn(k))).ToList();
            return keyed.Count == 1 ? new PlanAccessMatch(keyed[0], holding) : new PlanAccessMatch(null, holding);
        }
    }
}
