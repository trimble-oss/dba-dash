using DBADash.QueryPlan.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DBADash.QueryPlan.Indexes
{
    /// <summary>What a piece of <see cref="IndexAdviceFinding"/> is about.</summary>
    public enum IndexAdviceKind
    {
        /// <summary>An index the table has already seeks on these columns and holds every column the suggestion wants.</summary>
        AlreadyCovered,

        /// <summary>An index the table has seeks on these columns: adding included columns to it would do.</summary>
        WidenExisting,

        /// <summary>An index the table has is keyed on a prefix of the suggestion: re-created wider, it serves both.</summary>
        ReplaceExisting,

        /// <summary>An index the table has shares the leading key column(s), and no more.</summary>
        PartialOverlap,

        /// <summary>Two or more of the plan's suggestions for the table can be one index.</summary>
        Merge,

        /// <summary>How wide the index would be - large included columns, a key past the limit, most of the table copied.</summary>
        Width,

        /// <summary>Roughly how big the index would be.</summary>
        Size,

        /// <summary>What share of the table the predicate keeps, as the optimizer estimated it and as it turned out.</summary>
        Selectivity,

        /// <summary>A key of columns with very few values - bits - which narrows little on its own.</summary>
        Cardinality,

        /// <summary>
        /// More than one range column: only the first is sought, and the suggestion lists them in the table's order, so
        /// the one that narrows most may not be first.
        /// </summary>
        RangeOrder,

        /// <summary>What the plan's reads say: the lookups it removes, how the columns are used, a conversion in the way.</summary>
        Access,

        /// <summary>The reads the index would replace - which a script lists with their predicates instead.</summary>
        Replaces,

        /// <summary>
        /// The same index without the included columns that make it wide, keeping the key lookup - an option, offered where
        /// the seek finds few enough rows that the lookups cost little, never as a warning.
        /// </summary>
        Narrower,

        /// <summary>
        /// For a suggestion that copies the table: clustering the table on its equality columns instead - something to weigh,
        /// never a script, as it changes every other index.
        /// </summary>
        Clustering,

        /// <summary>Anything else - a column the definition doesn't have.</summary>
        Note
    }

    /// <summary>One thing worth saying about a missing index suggestion, with a script where there's one to run instead.</summary>
    public sealed class IndexAdviceFinding
    {
        internal IndexAdviceFinding(IndexAdviceKind kind, string text, bool isWarning = false, string? script = null, string? summary = null,
            string? label = null, string? scriptHeading = null)
        {
            _scriptHeading = scriptHeading;
            Kind = kind;
            Text = text;
            IsWarning = isWarning;
            Script = script;
            _summary = summary;
            Label = label ?? kind switch
            {
                IndexAdviceKind.AlreadyCovered or IndexAdviceKind.WidenExisting or IndexAdviceKind.ReplaceExisting
                    or IndexAdviceKind.PartialOverlap => "Existing index",
                IndexAdviceKind.Merge => "Combine",
                IndexAdviceKind.Cardinality => "Key",
                IndexAdviceKind.RangeOrder => "Range",
                IndexAdviceKind.Note => "Definition",
                _ => kind.ToString()
            };
        }

        public IndexAdviceKind Kind { get; }

        /// <summary>What the finding is about, in a word or two, ahead of it on its line: "Existing index", "Lookup", "Width".</summary>
        public string Label { get; }

        /// <summary>The finding as a line of a script's notes or a tooltip: "! Width: ..." for a warning, "- Lookup: ..." otherwise.</summary>
        public string Line => (IsWarning ? "! " : "- ") + Label + ": " + Text;

        private readonly string? _summary;

        /// <summary>
        /// The finding in a few words, for a grid cell - "Widen IX_Orders_Customer", "Bit-only key" - or null for one that
        /// is only information, like the size.
        /// </summary>
        public string? Summary => _summary ?? Kind switch
        {
            IndexAdviceKind.Cardinality => "Bit-only key",
            IndexAdviceKind.Width when IsWarning => "Wide",
            IndexAdviceKind.Selectivity when IsWarning => "Check selectivity",
            IndexAdviceKind.RangeOrder when Script is not null => "Range column order",
            IndexAdviceKind.Note => "Definition differs from plan",
            _ => null
        };

        /// <summary>
        /// The finding, as a sentence or two.  Never quotes a filter or a default - only names, types and figures - so it
        /// can go to an AI provider with masking on as it is.
        /// </summary>
        public string Text { get; }

        /// <summary>True when it's a reason to think again rather than information.</summary>
        public bool IsWarning { get; }

        /// <summary>A statement to run instead of the suggestion's own, where there is one - an existing index re-created wider.</summary>
        public string? Script { get; }

        /// <summary>What <see cref="Script"/> is, said above it where a script shows it: "Instead, ...", "Or narrower ...".</summary>
        public string ScriptHeading => _scriptHeading ?? Kind switch
        {
            IndexAdviceKind.WidenExisting => "Instead, the existing index with the columns added:",
            IndexAdviceKind.ReplaceExisting => "Instead, the existing index re-created to serve both:",
            IndexAdviceKind.Merge => "Instead, one index for these suggestions:",
            IndexAdviceKind.Narrower => "Or narrower - the same key, keeping the lookup:",
            IndexAdviceKind.RangeOrder => "Instead, the suggestion with the range column that narrows most sought first:",
            _ => "Instead:"
        };

        private readonly string? _scriptHeading;

        public override string ToString() => Text;
    }

    /// <summary>What <see cref="TableIndexAdvisor"/> found for one missing index suggestion.</summary>
    public sealed class MissingIndexAdvice
    {
        internal MissingIndexAdvice(int number, PlanMissingIndex index, IReadOnlyList<IndexAdviceFinding> findings, double? estimatedBytes)
        {
            Number = number;
            Index = index;
            // Warnings first - the reasons to think again - each group in the order it was worked out.
            Findings = findings.OrderByDescending(f => f.IsWarning).ToList();
            EstimatedBytes = estimatedBytes;
        }

        /// <summary>
        /// Its number, from 1, as the place it was shown numbers it - the statement's suggestions best first - and how other
        /// findings refer to it.
        /// </summary>
        public int Number { get; }

        public PlanMissingIndex Index { get; }

        public IReadOnlyList<IndexAdviceFinding> Findings { get; }

        /// <summary>The findings worth a word in a grid cell, warnings first, or empty when there are none.</summary>
        public string Summary => string.Join("; ", Findings.Select(f => f.Summary).Where(s => s is not null).Distinct());

        /// <summary>Every finding, a line each, warnings first and marked ! - a grid cell's tooltip.</summary>
        public string FullText => string.Join(Environment.NewLine, Findings.Select(f => f.Line));

        /// <summary>Roughly how big the index would be, from the column types and the table's rows - null when either isn't known.</summary>
        public double? EstimatedBytes { get; }
    }

    /// <summary>The advice for all of one table's missing index suggestions - see <see cref="TableIndexAdvisor"/>.</summary>
    public sealed class TableIndexAdvice
    {
        internal TableIndexAdvice(IReadOnlyList<MissingIndexAdvice> suggestions, bool hasDefinition, double? estimatedRows)
        {
            Suggestions = suggestions;
            HasDefinition = hasDefinition;
            EstimatedRows = estimatedRows;
        }

        public IReadOnlyList<MissingIndexAdvice> Suggestions { get; }

        /// <summary>False when there was no definition to compare with: the suggestions were only compared with each other.</summary>
        public bool HasDefinition { get; }

        /// <summary>The table's rows when the plan was compiled, where the plan says.</summary>
        public double? EstimatedRows { get; }

        public static TableIndexAdvice None { get; } = new([], false, null);

        /// <summary>
        /// The advice as lines of text - one per suggestion, its findings after it - for the AI analysis request, where the
        /// model reads it beside the definition it was worked out from.
        /// </summary>
        public IReadOnlyList<string> Describe()
        {
            var lines = new List<string>();
            foreach (var suggestion in Suggestions)
            {
                var index = suggestion.Index;
                var head = new StringBuilder();
                head.Append("Suggestion ").Append(suggestion.Number.ToString(CultureInfo.InvariantCulture))
                    .Append(" (impact ").Append(index.Impact.ToString("0.#", CultureInfo.InvariantCulture)).Append("%): ")
                    .Append(TableIndexAdvisor.DescribeSuggestion(index));
                lines.Add(head.ToString());

                foreach (var finding in suggestion.Findings) lines.Add("  " + finding.Line);
            }

            return lines;
        }
    }

    /// <summary>
    /// Weighs the optimizer's missing index suggestions for a table against the indexes it already has, and against each
    /// other, so the reader sees "add two included columns to IX_X" rather than a new index that is nearly IX_X.
    ///
    /// The suggestions are read for what they are.  Equality columns are listed in the table's column order, not by
    /// selectivity - for the query that asked, any order of them seeks equally well - so an index whose leading key
    /// columns are the same set, in any order, matches.  Only the first inequality column can be a range seek; the rest
    /// would be residual predicates.  A nonclustered index carries the clustering key, and the clustered index carries
    /// every column, so neither is asked to include what it has already.
    ///
    /// Indexes that can't simply be changed are said to be so rather than changed: the clustered index, the index behind
    /// a primary key or unique constraint (DROP_EXISTING can't alter one), a unique index (more key columns change what it
    /// enforces), and a filtered one (the optimizer asked for an index without that filter, so the query doesn't meet it,
    /// or compares its column with a parameter, which a filtered index can't be matched against) - but one that only leaves
    /// out NULLs, which a comparison with a parameter can't match either.  They're said so only where no other index can be
    /// changed to serve the suggestion.
    /// </summary>
    public static class TableIndexAdvisor
    {
        /// <summary>A share of the table past which a seek is reading most of it - the index helps by covering, not by seeking.</summary>
        internal const double UnselectiveShare = 0.3;

        /// <summary>Below this share a seek reads little - worth saying, as it's why the suggestion is good.</summary>
        internal const double SelectiveShare = 0.01;

        /// <summary>The most bytes a nonclustered index key can take (SQL Server 2016 and later).</summary>
        internal const int MaxNonClusteredKeyBytes = 1700;

        internal const int MaxKeyColumns = 16;

        /// <param name="number">
        /// The number each suggestion is shown with, where the caller numbers them - the statement's suggestions, best
        /// first - or null to number the table's own from 1.
        /// </param>
        /// <param name="access">
        /// Which of the statement's access paths each suggestion is for - see <see cref="PlanAccessPaths.Match"/> - or null
        /// when the caller has no statement to work them out from.  What the plan's reads say about a suggestion comes
        /// from it; without it, the suggestions are weighed against the definition and each other only.
        /// </param>
        public static TableIndexAdvice Advise(PlanTable table, TableDefinitionModel? definition, Func<PlanMissingIndex, int>? number = null,
            Func<PlanMissingIndex, PlanAccessMatch?>? access = null)
        {
            ArgumentNullException.ThrowIfNull(table);
            return Advise(table.MissingIndexes, definition, table.EstimatedRows, access, number);
        }

        /// <summary>Suggestions without the plan's figures - its row count and reads - compared with the definition, where there is one.</summary>
        public static TableIndexAdvice Advise(IReadOnlyList<PlanMissingIndex> missingIndexes, TableDefinitionModel? definition, double? estimatedRows = null)
        {
            ArgumentNullException.ThrowIfNull(missingIndexes);
            return Advise(missingIndexes, definition, estimatedRows, null);
        }

        /// <param name="missingIndexes">The table's suggestions, best first.</param>
        internal static TableIndexAdvice Advise(IReadOnlyList<PlanMissingIndex> missingIndexes, TableDefinitionModel? definition, double? estimatedRows,
            Func<PlanMissingIndex, PlanAccessMatch?>? access, Func<PlanMissingIndex, int>? number = null)
        {
            if (missingIndexes.Count == 0) return new TableIndexAdvice([], definition is not null, estimatedRows);
            var numbers = missingIndexes.Select((index, i) => number?.Invoke(index) ?? i + 1).ToList();

            var findings = missingIndexes.Select(_ => new List<IndexAdviceFinding>()).ToList();
            var sizes = new double?[missingIndexes.Count];
            var paths = new PlanAccessPath?[missingIndexes.Count];

            for (var i = 0; i < missingIndexes.Count; i++)
            {
                var index = missingIndexes[i];
                var match = access?.Invoke(index);
                paths[i] = match?.Path;
                if (definition is not null) findings[i].AddRange(CompareWithExisting(index, definition, match?.Path));
                if (RangeOrder(index, definition, match?.Path) is { } ranges) findings[i].Add(ranges);
                if (match is not null) findings[i].AddRange(AccessFindings(index, match));

                // Worked out first so the width finding leaves the lookup's figures to it.
                var narrower = definition is null ? null : Narrower(index, definition, match?.Path, estimatedRows);
                if (definition is not null)
                {
                    findings[i].AddRange(Width(index, definition, match?.Path, estimatedRows, narrower is not null));
                    if (Cardinality(index, definition) is { } flags) findings[i].Add(flags);

                    // The name the script gives it, from the table and the key, can be one the table has already.
                    if (definition.Indexes.FirstOrDefault(x => string.Equals(x.Name, index.IndexName(), StringComparison.OrdinalIgnoreCase)) is { } taken)
                    {
                        findings[i].Add(new IndexAdviceFinding(IndexAdviceKind.Note,
                            $"The table already has an index named {taken.Name}, the name the script gives this one: rename it before creating it.",
                            isWarning: true, summary: "Name in use", label: "Name"));
                    }
                }

                if (match?.Path is { } path && SelectivityOf(path, index) is { } kept) findings[i].AddRange(Describe(kept, index, definition));

                if (definition is not null)
                {
                    var (sizeFinding, bytes) = Size(index, definition, estimatedRows);
                    sizes[i] = bytes;
                    if (sizeFinding is not null) findings[i].Add(sizeFinding);
                    if (narrower is not null) findings[i].Add(narrower);
                    if (Clustering(index, definition, match?.Path) is { } clustering) findings[i].Add(clustering);
                }
            }

            foreach (var (member, finding) in Merges(missingIndexes, paths, definition, numbers)) findings[member].Add(finding);

            return new TableIndexAdvice(
                missingIndexes.Select((index, i) => new MissingIndexAdvice(numbers[i], index, findings[i], sizes[i])).ToList(),
                definition is not null, estimatedRows);
        }

        // ---------------------------------------------------------------- matching

        /// <summary>How far an index's key serves a suggestion's seek.</summary>
        private readonly record struct SeekMatch(int EqualityMatched, bool Full);

        /// <summary>
        /// How many of <paramref name="keys"/>' leading columns are the suggestion's equality columns, in any order, and
        /// whether the key serves the whole seek - every equality column first, then one of its inequality columns.
        /// </summary>
        private static SeekMatch Match(IReadOnlyList<string> keys, PlanMissingIndex index)
        {
            var equality = new HashSet<string>(index.EqualityColumns, StringComparer.Ordinal);
            var matched = 0;
            while (matched < keys.Count && equality.Contains(keys[matched])) matched++;

            var full = matched == equality.Count &&
                       (index.InequalityColumns.Count == 0 ||
                        (matched < keys.Count && index.InequalityColumns.Contains(keys[matched], StringComparer.Ordinal)));
            return new SeekMatch(matched, full);
        }

        /// <summary>The columns an index holds at its leaf - null for the clustered index, which holds them all.</summary>
        private static HashSet<string>? Holds(TableIndex index, TableDefinitionModel definition)
        {
            if (index.IsClustered) return null;
            var holds = new HashSet<string>(index.KeyNames, StringComparer.Ordinal);
            holds.UnionWith(index.Included);
            if (definition.Clustered is { } clustered) holds.UnionWith(clustered.KeyNames);
            return holds;
        }

        private static IEnumerable<string> Needs(PlanMissingIndex index) =>
            index.EqualityColumns.Concat(index.InequalityColumns).Concat(index.IncludedColumns).Distinct(StringComparer.Ordinal);

        /// <param name="path">The reads the suggestion would replace, where the plan says - to name the one that scans an index.</param>
        private static IEnumerable<IndexAdviceFinding> CompareWithExisting(PlanMissingIndex index, TableDefinitionModel definition, PlanAccessPath? path)
        {
            var behind = new List<(int Ahead, IndexAdviceFinding Finding)>();
            var covered = new List<(bool Usable, IndexAdviceFinding Finding)>();
            var widen = new List<(int Added, IndexAdviceFinding Finding)>();
            var replace = new List<(int Matched, IndexAdviceFinding Finding)>();
            var nearly = new List<(int Lacking, int Matched, IndexAdviceFinding Finding)>();
            var partial = new List<(int Matched, IndexAdviceFinding Finding)>();
            var needs = Needs(index).ToList();
            var keyCount = index.EqualityColumns.Count + index.InequalityColumns.Count;

            foreach (var existing in definition.Indexes.Where(i => i.CanServeSeeks))
            {
                var keys = existing.KeyNames.ToList();
                var match = Match(keys, index);
                var holds = Holds(existing, definition);
                var lacking = holds is null ? [] : needs.Where(c => !holds.Contains(c)).ToList();
                var name = existing.Name;
                var filter = existing.IsFiltered ? FilterFit(existing, index, definition, path) : default(FilterMatch?);

                if (match.Full && lacking.Count == 0)
                {
                    covered.Add((filter is not { Met: false }, Covered(existing, filter)));
                }
                else if (match.Full)
                {
                    widen.Add((lacking.Count, Widen(existing, lacking, index, filter)));
                }
                else if (match.EqualityMatched > 0 && match.EqualityMatched == keys.Count && !existing.IsClustered)
                {
                    replace.Add((match.EqualityMatched, Replace(existing, index, filter, path)));
                }
                else if (match.EqualityMatched == 0 && Behind(existing, index, path) is { } buried)
                {
                    behind.Add(buried);
                }
                else if (match.EqualityMatched > 0 && NearlyCovers(existing, match.EqualityMatched, lacking, needs, index, filter, path) is { } near)
                {
                    nearly.Add((lacking.Count, match.EqualityMatched, near));
                }
                else if (match.EqualityMatched > 0 && !IsWeakOverlap(keys.Take(match.EqualityMatched), lacking, needs, definition))
                {
                    var of = index.EqualityColumns.Count;
                    partial.Add((match.EqualityMatched, new IndexAdviceFinding(IndexAdviceKind.PartialOverlap,
                        $"{name} ({string.Join(", ", existing.Keys)}) starts with {match.EqualityMatched.ToString(CultureInfo.InvariantCulture)} of this " +
                        $"suggestion's {Count(of, "equality column", "equality columns")}: it can seek on {(match.EqualityMatched == 1 ? "that one" : "those")}, " +
                        $"leaving the rest as residual predicates.  Before adding an index of {keyCount.ToString(CultureInfo.InvariantCulture)} key column{(keyCount == 1 ? string.Empty : "s")}, " +
                        "check whether one index could serve both." + Caveats(existing), summary: "Overlaps " + name)));
                }
            }

            // An index that can serve it, as it is or changed - a change has a script - answers it alone.
            if (covered.Any(c => c.Usable)) return covered.Where(c => c.Usable).Select(c => c.Finding);
            var widest = widen.OrderBy(w => w.Added).Select(w => w.Finding).ToList();
            var longest = replace.OrderByDescending(r => r.Matched).Select(r => r.Finding).ToList();
            if (widest.Concat(longest).FirstOrDefault(f => f.Script is not null) is { } change) return [change];

            // The one that looks right but can't be used or changed - a filter the query doesn't meet, a constraint - as the
            // reason it isn't, then the index that is a column or two short of covering - the compromise to weigh - then the
            // others that share the leading columns, then why the plan scans the index it does.
            var best = covered.Select(c => c.Finding).Concat(widest).Concat(longest).Take(1)
                .Concat(nearly.OrderBy(n => n.Lacking).ThenByDescending(n => n.Matched).Take(1).Select(n => n.Finding))
                .ToList();
            return best
                .Concat(partial.OrderByDescending(p => p.Matched).Take(2 - best.Count).Select(p => p.Finding))
                .Concat(behind.OrderBy(b => b.Ahead).Take(1).Select(b => b.Finding));
        }

        /// <summary>
        /// The index the plan scans, when it has every one of the suggestion's equality columns in its key - or its range
        /// column, without them - but behind other columns, so it can't seek on them: why a plan scans an index that looks
        /// right.  Only that one, and as an explanation rather than a candidate: re-keying an index to lead with other
        /// columns changes it for every query that seeks on it now, which is rarely a safe trade, so an index the plan
        /// doesn't read isn't mentioned at all.
        /// </summary>
        private static (int Ahead, IndexAdviceFinding Finding)? Behind(TableIndex existing, PlanMissingIndex index, PlanAccessPath? path)
        {
            var keys = existing.KeyNames.ToList();
            var wanted = index.EqualityColumns.Count > 0 ? index.EqualityColumns : index.InequalityColumns.Take(1).ToList();
            if (wanted.Count == 0 || !wanted.All(c => keys.Contains(c, StringComparer.Ordinal))) return null;

            var ahead = keys.TakeWhile(k => !wanted.Contains(k, StringComparer.Ordinal)).ToList();
            if (ahead.Count == 0) return null;

            var scan = path?.Reads.FirstOrDefault(op => PlanTableIndexAccess.AccessOf(op) == PlanTableAccess.Scan &&
                                                        string.Equals(op.PrimaryObject?.Index, existing.Name, StringComparison.Ordinal));
            if (scan is null) return null;

            var text = $"{existing.Describe()} has {ColumnList(wanted)} in its key, but behind {ColumnList(ahead)}: an index only seeks on " +
                       $"its leading columns, so it can't seek on {(wanted.Count == 1 ? "it" : "them")} - which is why the plan scans it " +
                       $"(node {scan.NodeId.ToString(CultureInfo.InvariantCulture)}).  Re-keying it would change it for every query that seeks " +
                       $"on {ahead[0]} now, so another index is usually the safer fix.";
            return (ahead.Count, new IndexAdviceFinding(IndexAdviceKind.PartialOverlap, text, summary: "Key order of " + existing.Name));
        }

        /// <summary>
        /// The most of the columns a suggestion wants that an index can lack and still be nearly covering: two, and no more
        /// than a third of them - lacking one of two isn't nearly.
        /// </summary>
        private static int NearlyCoveringLimit(int needed) => Math.Min(2, needed / 3);

        /// <summary>
        /// An index that seeks on some of the suggestion's equality columns and holds every column it wants but one or two -
        /// so the plan passed it over, as each row its seek finds would need a lookup.  Adding those as included columns is
        /// the compromise: no lookups and no new index, but a seek only as narrow as the columns it already leads with.
        /// Null when it lacks more than that, or is the clustered or a disabled index, one with a filter the query doesn't
        /// meet, or a constraint's - which can't be re-created with included columns while the constraint uses it.
        /// </summary>
        private static IndexAdviceFinding? NearlyCovers(TableIndex existing, int matched, IReadOnlyList<string> lacking, IReadOnlyList<string> needs,
            PlanMissingIndex index, FilterMatch? filter, PlanAccessPath? path)
        {
            if (existing.IsClustered || existing.IsConstraint || existing.IsDisabled || filter is { Met: false } || lacking.Count == 0 ||
                lacking.Count > NearlyCoveringLimit(needs.Count))
            {
                return null;
            }

            var keys = existing.KeyNames.ToList();
            var leading = keys.Take(matched).ToList();
            var it = lacking.Count == 1 ? "it" : "them";
            var text = new StringBuilder();
            text.Append(existing.Describe()).Append(" seeks on ").Append(ColumnList(leading))
                .Append(" and holds every other column this query needs but ").Append(ColumnList(lacking)).Append('.');

            // Why the plan didn't use it, where it's plain the plan didn't: each row the seek finds would need a lookup.
            var used = path?.Reads.Any(op => string.Equals(op.PrimaryObject?.Index, existing.Name, StringComparison.Ordinal)) == true;
            if (path is not null && !used)
            {
                var checks = lacking.Where(c => path.FilteredColumns.Contains(c, StringComparer.Ordinal)).ToList();
                var fetches = lacking.Where(c => !checks.Contains(c, StringComparer.Ordinal)).ToList();
                var purpose = new List<string>(2);
                if (checks.Count > 0) purpose.Add("check " + ColumnList(checks));
                if (fetches.Count > 0) purpose.Add("fetch " + ColumnList(fetches));
                text.Append("  That is likely why the plan passes it over: every row its seek found would need a lookup to ")
                    .Append(string.Join(" and ", purpose)).Append('.');
            }

            // An IS NULL test is the one to check: a nullable reference column is often NULL in most rows.
            var nullTested = leading.Where(c => path?.Filters.Any(f => string.Equals(f.Use.Column.Column, c, StringComparison.Ordinal) &&
                                                                       f.Use.Comparison == "IS") == true).ToList();
            text.Append("  With ").Append(it).Append(lacking.Count == 1 ? " added as an included column" : " added as included columns")
                .Append(", it answers the query without lookups, but still seeks only on ").Append(ColumnList(leading))
                .Append(nullTested.Count > 0 ? " (an IS NULL test here)" : string.Empty)
                .Append(" and checks the rest row by row: worth it when few rows match that - check how many - and no new index to maintain.");

            // A seek on everything needs a new index: putting the rest in this one's key, ahead of what follows the columns it
            // leads with, would change it for every query that seeks on those now.
            var seekable = index.EqualityColumns.Where(c => !leading.Contains(c, StringComparer.Ordinal))
                .Concat(OrderedRanges(index, path).Take(1)).ToList();
            if (seekable.Count > 0 && keys.Count > matched)
            {
                var next = keys[matched];
                text.Append("  Seeking on ").Append(ColumnList(seekable)).Append(" too needs a new index: putting ")
                    .Append(seekable.Count == 1 ? "it" : "them").Append(" in this one's key ahead of ").Append(next)
                    .Append(" would change it for every query that seeks on ").Append(next).Append(" now.");
            }

            text.Append(filter?.Note).Append(Caveats(existing, filter: false));

            var included = existing.Included.Concat(lacking.Where(c => !keys.Contains(c, StringComparer.Ordinal)))
                .Distinct(StringComparer.Ordinal).ToList();
            return new IndexAdviceFinding(IndexAdviceKind.WidenExisting, text.ToString(),
                script: Recreate(existing, existing.Keys, included, index),
                summary: "Add " + ColumnList(lacking) + " to " + existing.Name,
                scriptHeading: $"Or, as a compromise, the existing index with {ColumnList(lacking)} included - no lookups, seeking on {ColumnList(leading)}:");
        }

        /// <summary>
        /// An index that shares only flags with the suggestion's key and holds little else it wants: a seek on a bit narrows
        /// little, so it is no starting point, and saying so only crowds out the indexes that are.
        /// </summary>
        private static bool IsWeakOverlap(IEnumerable<string> shared, IReadOnlyList<string> lacking, IReadOnlyList<string> needs, TableDefinitionModel definition) =>
            shared.All(c => definition.Column(c)?.TypeName == "bit") && lacking.Count * 2 > needs.Count;

        /// <summary>Why an index that seems to cover a suggestion didn't stop the optimizer asking for it.</summary>
        private static IndexAdviceFinding Covered(TableIndex existing, FilterMatch? filter)
        {
            var what = existing.IsClustered
                ? $"The clustered index {existing.Name} already seeks on these columns and holds every column"
                : $"{existing.Describe()} already seeks on these columns and holds every column wanted";

            string why;
            var summary = "Covered by ";
            if (existing.IsDisabled && filter is not { RulesOut: true })
            {
                why = ", but it is disabled: rebuilding it (ALTER INDEX ... REBUILD) enables it.";
                summary = "Disabled ";
            }
            else if (filter is { Met: false } fit)
            {
                why = ", but " + fit.Text;
                summary = fit.RulesOut ? "Filter doesn't match " : "Filtered ";
            }
            else
            {
                why = ".  The index is probably newer than the plan - check the plan is still current before adding anything." + filter?.Note;
            }

            return new IndexAdviceFinding(IndexAdviceKind.AlreadyCovered, what + why, isWarning: true, summary: summary + existing.Name);
        }

        /// <summary>The columns an index lacks, named when there are a few, counted against what's wanted when there are many.</summary>
        private static string Lacks(IReadOnlyList<string> lacking, PlanMissingIndex index) =>
            lacking.Count <= 6
                ? "only " + ColumnList(lacking)
                : $"{lacking.Count.ToString(CultureInfo.InvariantCulture)} of the {Needs(index).Count().ToString(CultureInfo.InvariantCulture)} columns this query wants";

        private static IndexAdviceFinding Widen(TableIndex existing, IReadOnlyList<string> lacking, PlanMissingIndex index, FilterMatch? filter)
        {
            var head = $"{existing.Describe()} already seeks on these columns and lacks {Lacks(lacking, index)}";

            if (existing.IsConstraint)
            {
                return new IndexAdviceFinding(IndexAdviceKind.WidenExisting,
                    head + $".  It is the index of the {(existing.IsPrimaryKey ? "primary key" : "unique constraint")}, which can't be " +
                    "re-created with included columns while the constraint uses it - the suggestion as a separate index, or the " +
                    "constraint dropped and added again, are the choices." + Caveats(existing, filter: false),
                    summary: "Close to " + existing.Name);
            }

            if (filter is { Met: false } fit)
            {
                // A filter the query doesn't meet is the reason, not the columns: widened, the index still can't be used.
                return fit.RulesOut
                    ? new IndexAdviceFinding(IndexAdviceKind.WidenExisting,
                        $"{existing.Describe()} already seeks on these columns, but {fit.Text}  Adding the columns it lacks wouldn't " +
                        "change that: the suggestion as a separate index, or a query that always meets the filter, are the choices.",
                        isWarning: true, summary: "Filter doesn't match " + existing.Name)
                    : new IndexAdviceFinding(IndexAdviceKind.WidenExisting, head + ", but " + fit.Text,
                        isWarning: true, summary: "Close to filtered " + existing.Name);
            }

            var included = existing.Included.Concat(lacking.Where(c => !existing.KeyNames.Contains(c, StringComparer.Ordinal)))
                .Distinct(StringComparer.Ordinal).ToList();
            return new IndexAdviceFinding(IndexAdviceKind.WidenExisting,
                head + $": adding {(lacking.Count == 1 ? "it as an included column" : "them as included columns")} " +
                "covers this query without another index to maintain.  Every query that uses it reads a wider index afterwards." +
                filter?.Note + Caveats(existing, filter: false),
                script: Recreate(existing, existing.Keys, included, index), summary: "Widen " + existing.Name);
        }

        /// <summary>A column's name as a filter writes it: in brackets, with any ] in it doubled, or plain.</summary>
        private const string Name = @"(?:\[(?<name>(?:[^\]]|\]\])+)\]|(?<name>[A-Za-z_][A-Za-z0-9_@#$]*))";

        private static string FilterName(Capture name) => name.Value.Replace("]]", "]", StringComparison.Ordinal);

        /// <summary>
        /// The columns a filter that only leaves out NULLs - [Col] IS NOT NULL, or several with AND - names, or null for any
        /// other filter.
        /// </summary>
        private static List<string>? NotNullColumns(TableIndex existing, TableDefinitionModel definition)
        {
            const string test = @"[\s(]*" + Name + @"\s+IS\s+NOT\s+NULL\b[\s)]*";
            var match = Regex.Match(existing.Filter ?? string.Empty, $@"^{test}(?:AND\b{test})*$", RegexOptions.IgnoreCase);
            if (!match.Success) return null;

            var columns = match.Groups["name"].Captures.Select(c => definition.Column(FilterName(c))?.Name).ToList();
            return columns.Contains(null) ? null : columns.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Whether a suggestion's query can use a filtered index.  Met when it can, with a note on what the index leaves out;
        /// otherwise why not, as the rest of a sentence after "but" - and RulesOut when nothing about the values could change it.
        /// </summary>
        private readonly record struct FilterMatch(bool Met, string Note, string Text, bool RulesOut);

        /// <summary>
        /// The columns a filtered index's filter names - only names, as a finding never quotes the filter itself - by the
        /// table's columns, so its keywords and values aren't taken for them.
        /// </summary>
        private static List<string> FilterColumns(TableIndex existing, TableDefinitionModel definition) =>
            existing.Filter is null
                ? []
                : Regex.Matches(Regex.Replace(existing.Filter, "'(?:[^']|'')*'", "''"), Name)
                    .Select(m => definition.Column(FilterName(m.Groups["name"]))?.Name)
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

        /// <summary>
        /// Whether the query can use a filtered index, from how the plan's reads compare the filter's columns, as the rest
        /// of a sentence after "but".  The optimizer only uses one when the query's predicate implies the filter: a filter
        /// column the read doesn't compare at all, or compares only inside an OR - "Deleted = 0 OR @all = 1" - rules it
        /// out, so RulesOut is true only for a filter the reads show the query can't be held to.  When every one is
        /// compared, it serves the query only if the values are literals that meet it.  Without the plan's reads, what to
        /// check.
        ///
        /// A filter that only leaves out NULLs is different: "Col = @p" can't match a NULL whatever the parameter holds, so
        /// the optimizer does match it - see <see cref="NotNullFit"/>.
        /// </summary>
        private static FilterMatch FilterFit(TableIndex existing, PlanMissingIndex index, TableDefinitionModel definition, PlanAccessPath? path)
        {
            if (NotNullColumns(existing, definition) is { } notNull) return NotNullFit(notNull, index, path);

            var columns = FilterColumns(existing, definition);
            var on = columns.Count > 0 ? " on " + ColumnList(columns) : string.Empty;
            const string literals = "a parameter can't be matched against a filtered index unless the statement is compiled for its value (OPTION (RECOMPILE)).";

            if (path is null || columns.Count == 0)
            {
                return Unmet($"it is filtered{on}, and the optimizer asked for an index without the filter: it serves only a query that " +
                             $"always meets the filter, with literals - {literals}", rulesOut: false);
            }

            var notCompared = new List<string>();
            var onlyInAlternative = new List<string>();
            foreach (var column in columns)
            {
                var uses = path.Filters.Where(f => f.Use.Role != PlanColumnRole.Probe && string.Equals(f.Use.Column.Column, column, StringComparison.Ordinal))
                    .Select(f => f.Use).ToList();
                if (uses.Count == 0) notCompared.Add(column);
                else if (uses.All(u => u.Comparison is null)) onlyInAlternative.Add(column);
            }

            if (notCompared.Count + onlyInAlternative.Count > 0)
            {
                var reasons = new List<string>(2);
                if (notCompared.Count > 0) reasons.Add($"doesn't filter {ColumnList(notCompared)} where it reads the table");
                if (onlyInAlternative.Count > 0) reasons.Add($"filters {ColumnList(onlyInAlternative)} only inside an OR or an expression");
                return Unmet($"it is filtered{on}, and this query can't use it: it {string.Join(", and ", reasons)}, so the filtered index " +
                             "may not hold every row the query wants.", rulesOut: true);
            }

            return Unmet($"it is filtered{on}, and the query filters {(columns.Count == 1 ? "it" : "them")} too: the index serves it only if the " +
                         $"values are literals that meet the filter - {literals}", rulesOut: false);
        }

        private static FilterMatch Unmet(string text, bool rulesOut) => new(false, string.Empty, text, rulesOut);

        /// <summary>
        /// Whether the query can use an index that only leaves out rows where <paramref name="columns"/> are NULL: it can when
        /// it compares each in a way NULL never matches, where it reads the table or at a join above that keeps no unmatched
        /// rows of it.  Not when it looks for the NULLs, doesn't compare one, or compares it only inside an OR.  Without the
        /// plan's reads, a suggestion's key columns are the ones it compares - though an equality column can be an IS NULL test.
        /// </summary>
        private static FilterMatch NotNullFit(IReadOnlyList<string> columns, PlanMissingIndex index, PlanAccessPath? path)
        {
            var on = ColumnList(columns);
            var leavesOut = $"rows where {on} {(columns.Count == 1 ? "is" : "are")} NULL";
            if (path is null)
            {
                if (columns.All(c => index.InequalityColumns.Contains(c, StringComparer.Ordinal))) return Met(", which this query can't match.");
                return columns.All(c => index.EqualityColumns.Concat(index.InequalityColumns).Contains(c, StringComparer.Ordinal))
                    ? Met(": that suits a query comparing with a value, but not one that tests IS NULL, so check which this is.")
                    : Unmet($"it is filtered and leaves out {leavesOut}: it serves only a query that can't want those.", rulesOut: false);
            }

            var reasons = new List<string>();
            foreach (var column in columns)
            {
                var uses = path.Filters.Where(f => f.Use.Role != PlanColumnRole.Probe && string.Equals(f.Use.Column.Column, column, StringComparison.Ordinal))
                    .Select(f => f.Use).ToList();
                if (uses.Any(u => u.NullMatchesNothing || u.Comparison == "IS NOT") || JoinDropsNulls(path, column)) continue;

                reasons.Add(uses.Any(u => u.Comparison == "IS") ? $"looks for rows where {column} is NULL"
                    : uses.Count > 0 ? $"filters {column} only inside an OR or an expression"
                    : $"doesn't filter {column} where it reads the table");
            }

            return reasons.Count == 0
                ? Met(", which this query can't match.")
                : Unmet($"it is filtered and leaves out {leavesOut}, and this query can't use it: it {string.Join(", and ", reasons)}.", rulesOut: true);

            FilterMatch Met(string why) => new(true, $"  It is filtered and leaves out {leavesOut}{why}", string.Empty, false);
        }

        /// <summary>
        /// True when a join above the path compares <paramref name="column"/> and keeps only the path's rows that match, so a
        /// NULL in it never gets through: an inner or semi join, or an outer join that keeps the other input's rows.
        /// </summary>
        private static bool JoinDropsNulls(PlanAccessPath path, string column)
        {
            return path.Consumers.GetValueOrDefault(column)?.Any(c => c is { Role: PlanColumnRole.Join, Operator: { Children.Count: >= 2 } join } && Drops(join)) == true;

            bool Drops(PlanOperator join) => join.LogicalOp switch
            {
                "Inner Join" or "Left Semi Join" or "Right Semi Join" => true,
                "Left Outer Join" => !Below(join.Children[0]),
                "Right Outer Join" => Below(join.Children[0]),
                _ => false
            };

            bool Below(PlanOperator op) => op == path.Driver || op.Children.Any(Below);
        }

        private static IndexAdviceFinding Replace(TableIndex existing, PlanMissingIndex index, FilterMatch? filter, PlanAccessPath? path)
        {
            var keys = existing.Keys.ToList();
            foreach (var column in index.EqualityColumns.Concat(OrderedRanges(index, path)))
            {
                if (!keys.Any(k => string.Equals(k.Name, column, StringComparison.Ordinal))) keys.Add(new IndexKeyColumn(column));
            }

            var keyNames = keys.Select(k => k.Name).ToHashSet(StringComparer.Ordinal);
            var included = existing.Included.Concat(index.IncludedColumns).Where(c => !keyNames.Contains(c))
                .Distinct(StringComparer.Ordinal).ToList();
            var head = $"{existing.Describe()} is keyed on the start of this suggestion's key";

            if (existing.IsUnique || existing.IsConstraint)
            {
                return new IndexAdviceFinding(IndexAdviceKind.ReplaceExisting,
                    head + ", but it is unique: more key columns would change what it enforces, so it can't simply be widened.",
                    isWarning: true, summary: "Close to unique " + existing.Name);
            }

            if (filter is { Met: false } fit)
            {
                return new IndexAdviceFinding(IndexAdviceKind.ReplaceExisting, head + ", but " + fit.Text, isWarning: true,
                    summary: (fit.RulesOut ? "Filter doesn't match " : "Close to filtered ") + existing.Name);
            }

            return new IndexAdviceFinding(IndexAdviceKind.ReplaceExisting,
                head + $": re-created as ({string.Join(", ", keys)}) with the included columns of both, it still serves every " +
                $"query {existing.Name} serves now - its key is the new key's leading columns - and this one too, one index to " +
                "maintain instead of two.  The key is wider, so the index is bigger." + filter?.Note + Caveats(existing, filter: false),
                script: Recreate(existing, keys, included, index), summary: "Re-create " + existing.Name);
        }

        /// <summary>What else to know about an existing index before changing it.</summary>
        private static string Caveats(TableIndex existing, bool filter = true)
        {
            var caveats = new List<string>();
            if (existing.IsDisabled) caveats.Add("it is disabled");
            if (filter && existing.IsFiltered) caveats.Add("it is filtered");
            if (existing.IsUnique && !existing.IsConstraint) caveats.Add("it is unique");
            return caveats.Count == 0 ? string.Empty : "  Note " + string.Join(" and ", caveats) + ".";
        }

        /// <summary>The index re-created with DROP_EXISTING, keeping its name, filter, options and storage.</summary>
        private static string Recreate(TableIndex existing, IReadOnlyList<IndexKeyColumn> keys, IReadOnlyList<string> included, PlanMissingIndex index)
        {
            var script = new StringBuilder();
            script.Append("CREATE ").Append(existing.IsUnique ? "UNIQUE " : string.Empty)
                .Append(existing.IsClustered ? "CLUSTERED" : "NONCLUSTERED")
                .Append(" INDEX ").Append(Quote(existing.Name)).Append('\n')
                .Append("    ON ").Append(index.StatementTableName).Append(" (")
                .Append(string.Join(", ", keys.Select(k => Quote(k.Name) + (k.Descending ? " DESC" : string.Empty)))).Append(')');

            if (included.Count > 0) script.Append('\n').Append("    INCLUDE (").Append(string.Join(", ", included.Select(Quote))).Append(')');
            if (existing.IsFiltered) script.Append('\n').Append("    WHERE ").Append(existing.Filter!.Trim());

            var options = existing.Options
                .Where(o => !o.TrimStart().StartsWith("DROP_EXISTING", StringComparison.OrdinalIgnoreCase))
                .Append("DROP_EXISTING = ON");
            script.Append('\n').Append("    WITH (").Append(string.Join(", ", options)).Append(')');
            if (!string.IsNullOrWhiteSpace(existing.Storage)) script.Append('\n').Append("    ON ").Append(existing.Storage!.Trim());

            return index.InDatabase(script.Append(';').ToString());
        }

        // ---------------------------------------------------------------- suggestions with each other

        /// <summary>
        /// Groups the suggestions that one index can serve, best first, and says so on each: the best of a group gets the
        /// combined index, the others a pointer to it.  A key serves a suggestion when its leading columns are the
        /// suggestion's equality columns, in any order, followed by one of its inequality columns - the one that narrows
        /// most, where the combined key can, and said so where it can't.
        /// </summary>
        /// <param name="paths">The access path each suggestion is for, where the plan says.</param>
        private static IEnumerable<(int Member, IndexAdviceFinding Finding)> Merges(IReadOnlyList<PlanMissingIndex> missingIndexes,
            IReadOnlyList<PlanAccessPath?> paths, TableDefinitionModel? definition, IReadOnlyList<int> shownAs)
        {
            var groups = new List<(List<string> Keys, List<int> Members)>();
            for (var i = 0; i < missingIndexes.Count; i++)
            {
                var index = missingIndexes[i];
                var joined = false;
                foreach (var group in groups)
                {
                    if (MergedKey(group.Keys, group.Members.Append(i).Select(m => (missingIndexes[m], paths[m])).ToList()) is not { } keys) continue;
                    group.Keys.Clear();
                    group.Keys.AddRange(keys);
                    group.Members.Add(i);
                    joined = true;
                    break;
                }

                if (!joined) groups.Add((index.EqualityColumns.Concat(OrderedRanges(index, paths[i])).ToList(), [i]));
            }

            foreach (var (groupKeys, members) in groups.Where(g => g.Members.Count > 1))
            {
                var first = missingIndexes[members[0]];
                var served = members.Select(m => missingIndexes[m]).ToList();

                // An index the table has that the combined one can grow out of: its key first, so it keeps serving what it
                // serves now, and its included columns kept - three indexes become one.
                var (host, keys) = Host(groupKeys, served, definition);
                var included = (host?.Included ?? []).Concat(served.SelectMany(Needs))
                    .Where(c => !keys.Contains(c, StringComparer.Ordinal))
                    .Distinct(StringComparer.Ordinal).ToList();
                var numbers = members.Select(m => shownAs[m].ToString(CultureInfo.InvariantCulture)).ToList();
                var list = string.Join(", ", numbers.Take(numbers.Count - 1)) + " and " + numbers[^1];

                var text = $"Suggestions {list} can be one index, keyed ({ColumnList(keys)})" +
                           (included.Count > 0 ? $" and including {ColumnList(included)}" : string.Empty) +
                           ": each seeks on its leading columns.";
                foreach (var member in members)
                {
                    if (LesserRange(keys, missingIndexes[member], paths[member]) is not { } lesser) continue;
                    text += $"  The trade-off: suggestion {shownAs[member].ToString(CultureInfo.InvariantCulture)} then seeks on {lesser.Sought} " +
                            $"({lesser.SoughtWords}) and checks {lesser.Best} ({lesser.BestWords}) row by row, so it may be better with an index of its own.";
                }

                if (host is not null)
                {
                    text += $"  {host.Describe()} is keyed on its leading column{(host.Keys.Count == 1 ? string.Empty : "s")}: re-created as " +
                            $"this index it still serves every query it serves now, so one index does the work of {(members.Count + 1).ToString(CultureInfo.InvariantCulture)}." +
                            Caveats(host);
                }

                if (definition is not null && KeyBytes(keys, definition) is > MaxNonClusteredKeyBytes)
                {
                    text += "  Its key could pass the 1,700-byte limit, so check the widths first.";
                }

                var script = host is null
                    ? Create(first, keys, included)
                    : Recreate(host, host.Keys.Concat(keys.Skip(host.Keys.Count).Select(k => new IndexKeyColumn(k))).ToList(), included, first);
                yield return (members[0], new IndexAdviceFinding(IndexAdviceKind.Merge, text, script: script,
                    summary: "Combine with " + string.Join(", ", numbers.Skip(1)) + (host is null ? string.Empty : " into " + host.Name)));
                foreach (var member in members.Skip(1))
                {
                    yield return (member, new IndexAdviceFinding(IndexAdviceKind.Merge,
                        $"Served by the index combining suggestions {list} - see suggestion {numbers[0]}.", summary: "See " + numbers[0]));
                }
            }
        }

        /// <summary>
        /// The existing index a combined one can be re-created from - nonclustered, and neither unique, filtered nor a
        /// constraint, so its key can grow - with the combined key put after its key, where that still serves every
        /// suggestion.  The one with the longest key that does, or none and the key as it was.
        /// </summary>
        private static (TableIndex? Host, List<string> Keys) Host(List<string> keys, IReadOnlyList<PlanMissingIndex> served, TableDefinitionModel? definition)
        {
            if (definition is null) return (null, keys);

            foreach (var index in definition.Indexes
                         .Where(i => i.CanServeSeeks && !i.IsClustered && !i.IsUnique && !i.IsConstraint && !i.IsFiltered && i.Keys.Count > 0)
                         .OrderByDescending(i => i.Keys.Count))
            {
                var hosted = index.KeyNames.Concat(keys).Distinct(StringComparer.Ordinal).ToList();
                if (hosted.Count <= MaxKeyColumns && served.All(m => Match(hosted, m).Full)) return (index, hosted);
            }

            return (null, keys);
        }

        /// <summary>A key that serves every one of <paramref name="members"/>, built from <paramref name="current"/>, or null.</summary>
        private static List<string>? MergedKey(IReadOnlyList<string> current, IReadOnlyList<(PlanMissingIndex Index, PlanAccessPath? Path)> members)
        {
            var (added, path) = members[^1];
            var ranges = OrderedRanges(added, path);
            var candidates = new List<List<string>>
            {
                // The new one's columns after the group's: serves it when the group's key is its equality columns' prefix.
                Distinct(current.Concat(added.EqualityColumns).Concat(ranges)),
                // The new one's equality columns first: serves the group when they are equality columns of all of it.
                Distinct(added.EqualityColumns.Concat(current).Concat(ranges))
            };
            foreach (var inequality in ranges.Where(c => current.Contains(c, StringComparer.Ordinal)))
            {
                // Its equality columns, then its range column, then the rest - serves it when the group seeks on all of those.
                candidates.Add(Distinct(added.EqualityColumns.Append(inequality).Concat(current)));
            }

            // The one that gives the fewest a lesser range column to seek on.
            return candidates.Where(keys => keys.Count <= MaxKeyColumns && members.All(m => Match(keys, m.Index).Full))
                .MinBy(keys => members.Count(m => LesserRange(keys, m.Index, m.Path) is not null));

            static List<string> Distinct(IEnumerable<string> columns) => columns.Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// The range column a key seeks on for a suggestion, where another of the suggestion's narrows more by how the path
        /// compares them - see <see cref="RangeOf"/> - and that other.  Null when it seeks on the best, or nothing says.
        /// </summary>
        private static (string Sought, string SoughtWords, string Best, string BestWords)? LesserRange(IReadOnlyList<string> keys, PlanMissingIndex index,
            PlanAccessPath? path)
        {
            if (path is null || index.InequalityColumns.Count < 2) return null;

            var sought = keys.FirstOrDefault(k => !index.EqualityColumns.Contains(k, StringComparer.Ordinal));
            if (sought is null || !index.InequalityColumns.Contains(sought, StringComparer.Ordinal)) return null;

            var best = OrderedRanges(index, path)[0];
            var (soughtRank, soughtWords) = RangeOf(path, sought);
            var (bestRank, bestWords) = RangeOf(path, best);
            return soughtRank >= 0 && soughtRank < bestRank ? (sought, soughtWords, best, bestWords) : null;
        }

        /// <summary>A new index with these keys and included columns, named the way the suggestion's own statement is.</summary>
        private static string Create(PlanMissingIndex index, IReadOnlyList<string> keys, IReadOnlyList<string> included)
        {
            var name = "IX_" + (index.Table ?? "Table") + string.Concat(keys.Select(k => "_" + k));
            if (name.Length > 116) name = name[..116];

            var script = "CREATE NONCLUSTERED INDEX " + Quote(name) + "\n    ON " + index.StatementTableName +
                         " (" + string.Join(", ", keys.Select(Quote)) + ")";
            if (included.Count > 0) script += "\n    INCLUDE (" + string.Join(", ", included.Select(Quote)) + ")";
            return index.InDatabase(script + ";");
        }

        // ---------------------------------------------------------------- width and size

        /// <param name="narrowerOffered">True when the narrower option is offered, which weighs the lookup in its own words.</param>
        private static IEnumerable<IndexAdviceFinding> Width(PlanMissingIndex index, TableDefinitionModel definition, PlanAccessPath? path, double? tableRows,
            bool narrowerOffered)
        {
            var unknown = Needs(index).Where(c => definition.Column(c) is null).ToList();
            if (unknown.Count > 0)
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Note,
                    $"The definition has no column {ColumnList(unknown)}: it is older or newer than the plan, so compare with care.",
                    isWarning: true);
            }

            var keys = index.EqualityColumns.Concat(index.InequalityColumns).ToList();
            if (keys.Count > MaxKeyColumns)
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Width,
                    $"{keys.Count.ToString(CultureInfo.InvariantCulture)} key columns - an index can have no more than {MaxKeyColumns.ToString(CultureInfo.InvariantCulture)}.",
                    isWarning: true, summary: "Too many key columns");
            }

            if (KeyBytes(keys, definition) is int keyBytes and > MaxNonClusteredKeyBytes)
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Width,
                    $"The key can be up to {keyBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes, past the 1,700-byte limit for a " +
                    "nonclustered index: it creates with a warning, and a row whose values are that long then fails to insert or update.",
                    isWarning: true, summary: "Key over 1,700 bytes");
            }

            var included = index.IncludedColumns.Select(definition.Column).OfType<TableColumn>().ToList();
            var lob = included.Where(c => c.Width.IsLob).ToList();
            var wide = included.Where(c => !c.Width.IsLob && c.Width.IsWide).ToList();
            var pastTipping = false;
            var againstTipping = narrowerOffered ? "The narrower option below weighs that lookup." : AgainstTipping(path, index, definition, tableRows, out pastTipping);

            // Most of the table copied: one finding, with the large and wide columns it copies named in it - they are the
            // same point, and three warnings of it crowd out the rest.
            if (CopiesTable(index, definition, out var held))
            {
                var columns = definition.Columns.Count;
                var count = columns.ToString(CultureInfo.InvariantCulture);
                var copied = new List<string>(2);
                if (lob.Count > 0) copied.Add($"large-object data ({Typed(lob)})");
                if (wide.Count > 0) copied.Add($"wide columns ({Typed(wide)})");
                yield return new IndexAdviceFinding(IndexAdviceKind.Width,
                    (held >= columns
                        ? $"Holds every one of the table's {count} columns: a second copy of the table"
                        : $"Holds {held.ToString(CultureInfo.InvariantCulture)} of the table's {count} columns: close to a second copy of the table") +
                    (copied.Count > 0 ? ", including " + string.Join(" and ", copied) : string.Empty) +
                    " - usually from a query selecting every column.  " +
                    (pastTipping
                        ? "Selecting fewer columns may be the better trade."
                        : "Selecting fewer columns, or keeping the key and accepting a key lookup for the rest, may be the better trade.") +
                    (againstTipping is null ? string.Empty : "  " + againstTipping),
                    isWarning: true, summary: "Copies most of the table");
                yield break;
            }

            if (lob.Count > 0)
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Width,
                    $"Includes large-object data - {Typed(lob)}: the index would keep its own copy of every value, which makes it big " +
                    $"and makes every insert and update of {(lob.Count == 1 ? "it" : "them")} slower.  Left out of the index, " +
                    $"{(lob.Count == 1 ? "it" : "they")} would be fetched from the table with a key lookup for each row the seek finds" +
                    (againstTipping is null ? " - usually the better trade, unless the seek finds many rows." : ".  " + againstTipping),
                    isWarning: true, summary: "Includes LOB");
            }

            if (wide.Count > 0)
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Width,
                    $"Includes wide columns - {Typed(wide)}: up to {wide.Sum(c => c.Width.MaxBytes ?? 0).ToString("N0", CultureInfo.InvariantCulture)} " +
                    "bytes a row between them.");
            }

            // "Score1 to Score10 are nvarchar(200)": the columns of each type together.
            static string Typed(IEnumerable<TableColumn> columns) =>
                string.Join("; ", columns.GroupBy(c => c.DisplayType, StringComparer.Ordinal)
                    .Select(g => ColumnList(g.Select(c => c.Name)) + (g.Count() == 1 ? " is " : " are ") + g.Key));
        }

        /// <summary>
        /// True when the suggestion holds most of the table's columns - four or more of them included, and with the
        /// clustering key, at least four in five of a table of six or more: a second copy of the table, usually from a
        /// query selecting every column.  <paramref name="held"/> is how many it holds.
        /// </summary>
        private static bool CopiesTable(PlanMissingIndex index, TableDefinitionModel definition, out int held)
        {
            var columns = Needs(index).ToHashSet(StringComparer.Ordinal);
            if (definition.Clustered is { } clustered) columns.UnionWith(clustered.KeyNames);
            held = columns.Count;
            return index.IncludedColumns.Count >= 4 && definition.Columns.Count >= 6 && held >= definition.Columns.Count * 0.8;
        }

        /// <summary>
        /// Roughly where looking rows up starts to cost more than scanning the table - a quarter of its pages, in rows, by
        /// rule of thumb (see <see cref="Narrower"/>) - from the table's estimated size; null when that isn't known.
        /// </summary>
        private static double? TippingRows(TableDefinitionModel definition, double? tableRows)
        {
            if (tableRows is not > 0) return null;
            var tableRow = RowBytes(definition.Columns.Where(c => !c.IsComputed).Select(c => c.Name), definition, out _, out _);
            return tableRow is null ? null : Bytes(tableRows.Value, tableRow.Value) / 8192 / 4;
        }

        /// <summary>
        /// The rows a seek on the suggestion's key finds each time it runs: what the path produces, by estimate or as it ran,
        /// whichever is more - or, when key columns are only compared by a join above the read, what the join keeps for each
        /// row joined (see <see cref="JoinedSeekOf"/>), as the path then returns every row for the join to check.
        /// </summary>
        private static double SeekRows(PlanAccessPath path, PlanMissingIndex index) =>
            JoinedSeekOf(path, index) is { } joined ? joined.RowsPerJoinedRow : Math.Max(path.EstimatedRowsPerExecution, path.ActualRowsPerExecution ?? 0);

        /// <summary>
        /// Key columns the read doesn't compare - a join above it does - with that join and what it keeps for each row it
        /// joins: the rows a seek on them would find, were the table sought once a row instead of read whole.
        /// </summary>
        internal sealed record JoinedSeek(IReadOnlyList<string> Keys, PlanOperator Join, double JoinedRows, double RowsPerJoinedRow);

        /// <summary>
        /// The suggestion's key columns that the path doesn't filter but a join above it compares - "c.Name = o.Name" on a
        /// nested loops join over a scan - with the join's estimate of the rows it keeps for each row of its other input.  Null
        /// when every key column is filtered at the read, or the join's inputs can't be told apart.
        /// </summary>
        internal static JoinedSeek? JoinedSeekOf(PlanAccessPath path, PlanMissingIndex index)
        {
            var keys = index.EqualityColumns.Concat(index.InequalityColumns)
                .Where(k => !path.FilteredColumns.Contains(k, StringComparer.Ordinal) && path.IsJoinedOn(k))
                .ToList();
            if (keys.Count == 0) return null;

            var join = keys.SelectMany(k => path.Consumers.GetValueOrDefault(k) ?? [])
                .FirstOrDefault(c => c.Role == PlanColumnRole.Join && c.Operator is not null).Operator;
            if (join is null || join.Children.Count != 2) return null;

            // The join's other input: the rows the table would be sought for, one seek each.
            var other = join.Children.FirstOrDefault(child => !Holds(child, path.Driver));
            if (other is null || other.EstimateRows <= 0) return null;
            return new JoinedSeek(keys, join, other.EstimateRows, join.EstimateRows / other.EstimateRows);

            static bool Holds(PlanOperator op, PlanOperator target) => op == target || op.Children.Any(child => Holds(child, target));
        }

        /// <summary>"1 row", "12 rows", "less than one row".</summary>
        private static string RowCount(double rows) => rows < 0.5 ? "less than one row" : N(rows) + (Math.Round(rows) == 1 ? " row" : " rows");

        /// <summary>"well short of", "about 30% of the way to", "past" - where <paramref name="rows"/> stand against the tipping point.</summary>
        private static string TowardsTipping(double rows, double tipping)
        {
            var share = rows / tipping;
            if (share < NarrowerTippingMargin) return "well short of";
            if (share >= 1) return "past";
            return "about " + Math.Max(10, Math.Round(share * 10) * 10).ToString("0", CultureInfo.InvariantCulture) + "% of the way to";
        }

        /// <summary>
        /// Where the path's seek stands against the tipping point, as a sentence: what leaving columns out of the index - and
        /// looking them up - would cost here.  Null without the plan's reads or the table's size.
        /// </summary>
        /// <param name="past">True when the seek finds more rows than the tipping point: lookups aren't a way out here.</param>
        private static string? AgainstTipping(PlanAccessPath? path, PlanMissingIndex index, TableDefinitionModel definition, double? tableRows, out bool past)
        {
            past = false;
            if (path is null || TippingRows(definition, tableRows) is not { } tipping || tipping <= 0) return null;

            var rows = SeekRows(path, index);
            past = rows >= tipping;
            var text = $"Here the seek finds about {RowCount(rows)}{(JoinedSeekOf(path, index) is null ? string.Empty : " for each row joined")}, " +
                       $"{TowardsTipping(rows, tipping)} where looking rows up tends to cost " +
                       $"more than scanning (roughly {N(Rough(tipping))} rows by rule of thumb, from the table's estimated size)";
            return text + (past ? ", so an index that needs lookups would likely be passed over for a scan." : ".");
        }

        private static string N(double value) => Math.Round(value).ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>To two significant figures: a fraction of an estimated size, so any more digits would claim precision it hasn't got.</summary>
        private static double Rough(double value)
        {
            if (value < 100) return Math.Round(value);
            var scale = Math.Pow(10, Math.Floor(Math.Log10(value)) - 1);
            return Math.Round(value / scale) * scale;
        }

        /// <summary>
        /// For a suggestion that copies the table, keyed on its equality columns: clustering the table on them instead - a
        /// seek that holds every column with no second copy.  Only something to weigh, never a script: it changes every other
        /// index and where rows are inserted.  Null when the table is clustered on them already, the clustered index isn't a
        /// b-tree, or the seek reads much of the table.
        /// </summary>
        private static IndexAdviceFinding? Clustering(PlanMissingIndex index, TableDefinitionModel definition, PlanAccessPath? path)
        {
            // A flag narrows a seek little and widens every index that carries the clustering key: left to be checked.
            var equality = index.EqualityColumns.Where(c => definition.Column(c)?.TypeName != "bit").ToList();
            if (equality.Count == 0 || !CopiesTable(index, definition, out _)) return null;
            if (path is not null && path.TableRows is > 0 && SeekRows(path, index) / path.TableRows.Value >= UnselectiveShare) return null;

            var table = (string.IsNullOrEmpty(definition.Schema) ? string.Empty : definition.Schema + ".") + definition.Name;
            if (definition.IsHeap)
            {
                return new IndexAdviceFinding(IndexAdviceKind.Clustering,
                    $"Or, as {table} is a heap: a clustered index on ({string.Join(", ", equality)}) would give this query a seek that holds " +
                    "every column, with no second copy - to weigh against the table's other queries and how rows are inserted.");
            }

            if (definition.Clustered is not { Kind: TableIndexKind.Rowstore } clustered) return null;
            var keys = clustered.KeyNames.ToList();
            if (keys.Take(equality.Count).ToHashSet(StringComparer.Ordinal).SetEquals(equality)) return null;

            var newKey = equality.Concat(keys.Where(k => !equality.Contains(k, StringComparer.Ordinal))).ToList();
            return new IndexAdviceFinding(IndexAdviceKind.Clustering,
                $"Or, if most queries on {table} filter on {ColumnList(equality)}, clustering the table on ({string.Join(", ", newKey)}) instead " +
                "would give this one a seek that holds every column, with no second copy.  A big change to weigh, not a quick fix: " +
                (clustered.IsPrimaryKey ? $"the primary key {clustered.Name} would become nonclustered, " : $"{clustered.Name} would be re-created, ") +
                "every other index is rebuilt and carries the wider clustering key, and rows are stored in " +
                $"{ColumnList(equality)} order rather than {ColumnList(keys)} order.");
        }

        /// <summary>
        /// Columns as a list, a run of numbered ones - Score1, Score2 ... Score10 - as "Score1 to Score10": a table
        /// with numbered columns otherwise fills a finding with them.  Only runs of three or more, in the order given.
        /// </summary>
        public static string ColumnList(IEnumerable<string> columns)
        {
            var list = columns.ToList();
            var parts = new List<string>(list.Count);
            for (var i = 0; i < list.Count;)
            {
                var end = i;
                if (Numbered(list[i]) is { } first)
                {
                    while (end + 1 < list.Count && Numbered(list[end + 1]) is { } next &&
                           string.Equals(next.Prefix, first.Prefix, StringComparison.Ordinal) && next.Number == first.Number + (end + 1 - i))
                    {
                        end++;
                    }
                }

                if (end - i >= 2)
                {
                    parts.Add(list[i] + " to " + list[end]);
                }
                else
                {
                    for (var j = i; j <= end; j++) parts.Add(list[j]);
                }

                i = end + 1;
            }

            return string.Join(", ", parts);

            static (string Prefix, long Number)? Numbered(string name)
            {
                var digits = name.Length;
                while (digits > 0 && char.IsAsciiDigit(name[digits - 1])) digits--;
                var number = name[digits..];
                if (digits == 0 || number.Length == 0 || number.Length > 9 || (number.Length > 1 && number[0] == '0')) return null;
                return (name[..digits], long.Parse(number, CultureInfo.InvariantCulture));
            }
        }

        /// <summary>The most bytes the key can take, or null when a column's width isn't known.</summary>
        private static int? KeyBytes(IEnumerable<string> keys, TableDefinitionModel definition)
        {
            var total = 0;
            foreach (var key in keys)
            {
                if (definition.Column(key)?.Width is not { MaxBytes: { } bytes, IsLob: false }) return null;
                total += bytes;
            }

            return total;
        }

        /// <summary>
        /// Roughly how big the index would be: the estimated bytes of its columns and row locator, a row's overhead, and as
        /// many rows to a page as fit, against the table's estimated size the same way.  Variable-length columns are taken
        /// as half full, and large-object columns are left out - said so in the finding.
        /// </summary>
        private static (IndexAdviceFinding? Finding, double? Bytes) Size(PlanMissingIndex index, TableDefinitionModel definition, double? rows)
        {
            if (rows is not > 0) return (null, null);

            var columns = Needs(index).ToHashSet(StringComparer.Ordinal);
            if (definition.Clustered is { } clustered) columns.UnionWith(clustered.KeyNames);

            var indexRow = RowBytes(columns, definition, out var lobLeftOut, out _);
            if (indexRow is null) return (null, null);
            if (definition.IsHeap) indexRow += 8;

            var bytes = Bytes(rows.Value, indexRow.Value);
            var text = $"Roughly {FormatBytes(bytes)} for {rows.Value.ToString("N0", CultureInfo.InvariantCulture)} rows";
            var basis = "from the column types, variable-length columns taken as half full" + (lobLeftOut ? " and large-object data left out" : string.Empty);

            // Against the table's own rows only when they're mostly fixed width: a notes column's nvarchar(4000) taken as
            // half full is a guess that can be a hundred times out, and so would the comparison be.
            if (RowBytes(definition.Columns.Where(c => !c.IsComputed).Select(c => c.Name), definition, out _, out var guessed) is { } tableRow &&
                guessed <= tableRow / 2)
            {
                var share = bytes / Bytes(rows.Value, tableRow);
                text += $", about {(share * 100).ToString(share < 0.1 ? "0.#" : "0", CultureInfo.InvariantCulture)}% of the size of the table's own rows";
            }

            text += " (" + basis + ").";
            return (new IndexAdviceFinding(IndexAdviceKind.Size, text), bytes);
        }

        /// <summary>
        /// The estimated bytes a row of these columns takes, overhead included - null when a width isn't known - and how
        /// many of them are a guess at how full a variable-length column is.
        /// </summary>
        private static double? RowBytes(IEnumerable<string> names, TableDefinitionModel definition, out bool lobLeftOut, out double guessed)
        {
            lobLeftOut = false;
            guessed = 0;
            var total = 9.0; // Row header, null bitmap and the variable-length column count.
            foreach (var name in names)
            {
                if (definition.Column(name) is not { } column) return null;
                var width = column.Width;
                if (width.IsLob)
                {
                    lobLeftOut = true;
                    total += 24; // The in-row pointer to it.
                    continue;
                }

                if (width.EstimatedBytes is not { } bytes) return null;
                total += bytes;
                if (width.IsVariable) guessed += bytes;
            }

            return total;
        }

        /// <summary>Pages of 8,096 usable bytes, a 2-byte slot each row, and a percent for the levels above the leaf.</summary>
        private static double Bytes(double rows, double rowBytes)
        {
            var perPage = Math.Max(1, Math.Floor(8096 / (rowBytes + 2)));
            return Math.Ceiling(rows / perPage) * 8192 * 1.01;
        }

        // ---------------------------------------------------------------- a narrower option

        /// <summary>Dropped included columns past this many bytes a row are worth weighing against a lookup.</summary>
        internal const int NarrowerMinBytesSaved = 100;

        /// <summary>A seek finding more rows than this share of the tipping point is too close to it to give up covering.</summary>
        internal const double NarrowerTippingMargin = 0.1;

        /// <summary>
        /// The same, when the covering index would be a second copy of the table: keeping that copy in step costs every
        /// insert and update, so lookups nearer the tipping point are still the better trade.
        /// </summary>
        internal const double NarrowerCopyMargin = 0.5;

        /// <summary>More lookups than this for one run of the statement add up, however cheap each is.</summary>
        internal const double NarrowerMaxLookups = 10_000;

        /// <summary>
        /// The same index keyed alike but without the included columns that make it wide, keeping a key lookup for them -
        /// offered when the lookups would cost little and the columns a lot, and only then.
        ///
        /// A lookup costs about a clustered index seek a row, so it's cheap while a seek finds few rows.  The optimizer
        /// only picks an index that needs lookups while its estimate stays below the tipping point - where looking every
        /// row up costs more than scanning.  That is a rule of thumb, not a documented threshold: somewhere between a
        /// quarter and a third of the table's pages in rows, which agrees with the cost model's random I/O costing about
        /// as much as 4.2 sequential pages.  The optimizer costs both plans instead, discounting lookups it expects to find
        /// cached, against whichever index it would scan - so the option is offered only with the rows a seek finds,
        /// estimated or actual, under a tenth of the lower end (half, when the covering index would copy the table), from the
        /// table's estimated size, and the figure is shown rounded.  The only included columns kept are those a predicate
        /// checks where the table is read: without them each row is looked up only to be thrown away.  The lookup fetches
        /// everything else, a column joined above the read included, so keeping that saves nothing.  It is an option, not a
        /// warning: the covering index is still the one the plan asked for.
        /// </summary>
        private static IndexAdviceFinding? Narrower(PlanMissingIndex index, TableDefinitionModel definition, PlanAccessPath? path, double? tableRows)
        {
            if (path is null || index.IncludedColumns.Count == 0 || tableRows is not > 0) return null;

            var keys = index.EqualityColumns.Concat(OrderedRanges(index, path)).ToList();
            // Only what the read itself checks - a residual predicate, a bitmap probe - which then cuts the rows before each is
            // looked up.  A column joined, sorted or returned above the read is fetched by the lookup like the rest: keeping
            // it would make the index wider without saving a lookup.
            var checkedAtRead = path.Filters.Select(f => f.Use.Column.Column).ToHashSet(StringComparer.Ordinal);
            var kept = index.IncludedColumns.Where(checkedAtRead.Contains).ToList();
            var dropped = index.IncludedColumns.Where(c => !kept.Contains(c, StringComparer.Ordinal)).ToList();
            if (keys.Count == 0 || dropped.Count == 0) return null;

            var locator = definition.Clustered?.KeyNames.ToList() ?? [];
            var narrowColumns = keys.Concat(kept).Concat(locator).Distinct(StringComparer.Ordinal).ToList();
            var narrowRow = RowBytes(narrowColumns, definition, out _, out _);
            var fullRow = RowBytes(narrowColumns.Concat(dropped).Distinct(StringComparer.Ordinal), definition, out _, out _);
            var tableRow = RowBytes(definition.Columns.Where(c => !c.IsComputed).Select(c => c.Name), definition, out _, out _);
            if (narrowRow is null || fullRow is null || tableRow is null) return null;
            if (definition.IsHeap)
            {
                narrowRow += 8;
                fullRow += 8;
            }

            // What dropping them saves: worth a lookup only when it's a good deal more than the narrow index itself.
            var saved = fullRow.Value - narrowRow.Value;
            if (saved < NarrowerMinBytesSaved || saved < 2 * narrowRow.Value) return null;

            // Few enough rows a seek, with room to spare below the tipping point, and few enough lookups altogether.  Nearer
            // it when the covering index would be a second copy of the table: then covering costs more than the risk does.
            var copies = CopiesTable(index, definition, out _);
            var rows = SeekRows(path, index);

            // Sought once for each row joined, where a join is what compares the key; otherwise as often as the path ran.
            var executions = JoinedSeekOf(path, index) is { } joined
                ? Math.Max(1, joined.JoinedRows)
                : Math.Max(1, path.Driver.Runtime?.LogicalExecutions ?? path.Driver.EstimatedExecutions);
            var tablePages = Bytes(tableRows.Value, tableRow.Value) / 8192;
            var tipping = tablePages / 4;
            var margin = copies ? NarrowerCopyMargin : NarrowerTippingMargin;
            if (rows > tipping * margin || rows * executions > NarrowerMaxLookups) return null;

            // Page reads a seek: down the index and along its leaf, plus a trip down the clustered index for each row.
            var narrowPages = Bytes(tableRows.Value, narrowRow.Value) / 8192;
            var fullPages = Bytes(tableRows.Value, fullRow.Value) / 8192;
            var lookupDepth = definition.IsHeap ? 1 : Levels(tablePages, KeyBytes(locator, definition) ?? 8);
            var narrowReads = Levels(narrowPages, KeyBytes(keys, definition) ?? 16) + Math.Ceiling(rows / RowsPerPage(narrowRow.Value)) + rows * lookupDepth;
            var coveringReads = Levels(fullPages, KeyBytes(keys, definition) ?? 16) + Math.Ceiling(rows / RowsPerPage(fullRow.Value));

            var text = $"Keyed alike but {(kept.Count > 0 ? "including only " + ColumnList(kept) : "with no included columns")}, the index would be " +
                       $"roughly {FormatBytes(narrowPages * 8192)} rather than {FormatBytes(fullPages * 8192)}, and keep the lookup for " +
                       $"{ColumnList(dropped)}.  A seek finds about {RowCount(rows)}{(JoinedSeekOf(path, index) is null ? string.Empty : " for each row joined")}, {TowardsTipping(rows, tipping)} where looking rows up tends to cost " +
                       $"more than scanning: by rule of thumb around a quarter of the table's pages, here roughly {N(Rough(tipping))} from its " +
                       "estimated size.  The optimizer doesn't use a fixed threshold - it costs both plans, and the scan it weighs can be of " +
                       "a narrower index - so treat that as a guide" +
                       (rows > tipping * NarrowerTippingMargin ? ", and this is nearer it than would usually be worth offering - offered because the covering index would be a second copy of the table" : string.Empty) +
                       $".  At {RowCount(rows)} that is about {N(narrowReads)} page reads a seek against " +
                       $"{N(coveringReads)} for the covering index.  The catch: an index that needs lookups is only chosen while the " +
                       "estimate stays low, so a value matching many more rows - another parameter value, a table that has grown - " +
                       "gets a scan instead, and lookups add up if the statement runs often.";
            return new IndexAdviceFinding(IndexAdviceKind.Narrower, text, script: Create(index, keys, kept), summary: "Narrower option", label: "Narrower",
                scriptHeading: $"Or narrower - the same key, keeping the lookup: roughly {FormatBytes(narrowPages * 8192)}, against " +
                               $"{FormatBytes(fullPages * 8192)} for the covering index");

            static double RowsPerPage(double rowBytes) => Math.Max(1, Math.Floor(8096 / (rowBytes + 2)));
        }

        /// <summary>The levels of a b-tree with this many leaf pages and keys this wide: one for the leaf, one for each level above.</summary>
        private static int Levels(double leafPages, int keyBytes)
        {
            var fanout = Math.Max(2, Math.Floor(8096 / (keyBytes + 11.0)));
            var levels = 1;
            for (var pages = leafPages; pages > 1; pages = Math.Ceiling(pages / fanout)) levels++;
            return levels;
        }

        internal static string FormatBytes(double bytes) => bytes switch
        {
            >= 1024d * 1024 * 1024 => (bytes / 1024 / 1024 / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
            >= 1024d * 1024 => (bytes / 1024 / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
            _ => Math.Max(1, bytes / 1024).ToString("0", CultureInfo.InvariantCulture) + " KB"
        };

        // ---------------------------------------------------------------- selectivity

        /// <summary>An estimate this many times out is worth saying so: the suggestion was worked out from it.</summary>
        internal const double EstimateErrorWorthSaying = 10;

        /// <summary>
        /// How much of the table an access path keeps: as the optimizer estimated it without any row goal, as the plan
        /// expected with one, and as it turned out in an actual plan - each per execution of the path.
        /// </summary>
        internal sealed record PredicateSelectivity(double Rows, double TableRows, string Where)
        {
            /// <summary>The rows the plan expected under a row goal - a TOP, EXISTS, IN or FAST n above it - when one cut the estimate.</summary>
            public double? RowGoalRows { get; init; }

            /// <summary>The rows it produced each time it ran, in an actual plan.</summary>
            public double? ActualRows { get; init; }

            /// <summary>True when the path probes a hash join's bitmap, which filters its rows on the join's columns.</summary>
            public bool HasBitmap { get; init; }

            /// <summary>Other columns the path filters on, besides the suggestion's.</summary>
            public IReadOnlyList<string> OtherColumns { get; init; } = [];

            /// <summary>Parameters compiled as NULL that the path compares with - see <see cref="PlanAccessPath.NullCompiledParameters"/>.</summary>
            public IReadOnlyList<string> NullParameters { get; init; } = [];

            /// <summary>Key columns a join above the read compares instead of the read - see <see cref="JoinedSeekOf"/>.</summary>
            public JoinedSeek? Joined { get; init; }

            /// <summary>True when the path filters on more than the suggestion's key, so its figures aren't the key's alone.</summary>
            public bool IsWholePredicate => HasBitmap || OtherColumns.Count > 0;

            public double Share => TableRows > 0 ? Rows / TableRows : 0;

            /// <summary>
            /// The actual share - but not under a row goal, where the plan stopped once it had what it wanted, so the rows
            /// it produced say how soon it stopped rather than how many the predicate matches.
            /// </summary>
            public double? ActualShare => ActualRows is { } actual && TableRows > 0 && RowGoalRows is null ? actual / TableRows : null;

            /// <summary>What to judge it by: what happened, where the plan says, or else the estimate.</summary>
            public double Basis => ActualShare ?? Share;
        }

        /// <summary>
        /// How much of the table the access path the suggestion is for keeps: the rows it produces - after its lookups'
        /// residual predicates, after the intersection of its indexes - against the table's.  A plan has no figures for
        /// a column's distinct values, but this is what the optimizer thought of the path's predicates as a whole.
        /// </summary>
        internal static PredicateSelectivity? SelectivityOf(PlanAccessPath path, PlanMissingIndex index)
        {
            if (path.TableRows is not > 0 || (index.EqualityColumns.Count == 0 && index.InequalityColumns.Count == 0)) return null;

            var wanted = index.EqualityColumns.Concat(index.InequalityColumns).Concat(index.IncludedColumns).ToHashSet(StringComparer.Ordinal);
            return new PredicateSelectivity(path.EstimatedRowsPerExecution, path.TableRows.Value, Reads(path))
            {
                RowGoalRows = path.RowGoalRowsPerExecution,
                ActualRows = path.ActualRowsPerExecution,
                HasBitmap = path.HasBitmap,
                OtherColumns = path.FilteredColumns.Where(c => !wanted.Contains(c)).ToList(),
                NullParameters = path.NullCompiledParameters,
                Joined = JoinedSeekOf(path, index)
            };
        }

        /// <summary>"the Index Seek (node 2) and Key Lookup (node 4)" - a path's reads, as a finding names them.</summary>
        private static string Reads(PlanAccessPath path)
        {
            var reads = path.Reads.Select(op => op.DisplayName + " (node " + op.NodeId.ToString(CultureInfo.InvariantCulture) + ")").ToList();
            return "the " + (reads.Count == 1 ? reads[0] : string.Join(", ", reads.Take(reads.Count - 1)) + " and " + reads[^1]);
        }

        private static IEnumerable<IndexAdviceFinding> Describe(PredicateSelectivity kept, PlanMissingIndex index, TableDefinitionModel? definition)
        {
            var figures = $"Keeps {Rows(kept.Rows)} of {Rows(kept.TableRows)} rows ({Percent(kept.Share)}%) by estimate";
            if (kept.RowGoalRows is { } rowGoal) figures += $" without the row goal ({Rows(rowGoal)} with it)";
            if (kept.ActualShare is { } actualShare) figures += $"; actually {Rows(kept.ActualRows!.Value)} ({Percent(actualShare)}%)";

            var flags = BitOnlyKey(index, definition);
            string text;
            var warning = false;
            string? summary = null;
            if (kept.NullParameters.Count > 0)
            {
                // Compiled for NULL: the estimate is of a comparison that matches nothing, not of the table.
                var one = kept.NullParameters.Count == 1;
                text = $"{figures} - but the plan was compiled with {string.Join(", ", kept.NullParameters)} as NULL, and " +
                       $"{(one ? "it is" : "they are")} compared here: a comparison with NULL matches nothing, so next to no " +
                       "rows was what the optimizer expected, not what the table holds.  This estimate, the suggestion's impact and the " +
                       "plan around it were all worked out for that - judge the index by how many rows a real value matches.";
                warning = true;
                summary = "Compiled for NULL";
            }
            else if (kept.Joined is { } joined)
            {
                // Compared by a join above the read: what the read returns is the join's work, not what a seek would find.
                var one = joined.Keys.Count == 1;
                var reads = $"Reads {Rows(kept.Rows)} of {Rows(kept.TableRows)} rows ({Percent(kept.Share)}%) by estimate";
                text = $"{reads}, but that isn't what a seek on {ColumnList(joined.Keys)} would read: {(one ? "it is" : "they are")} compared at " +
                       $"{joined.Join.DisplayName} (node {joined.Join.NodeId.ToString(CultureInfo.InvariantCulture)}), above the read, so the read " +
                       $"returns {(kept.Share >= 0.999 ? "every row" : "these rows")} for the join to check.  Keyed on {(one ? "it" : "them")}, a seek " +
                       $"would find about {RowCount(joined.RowsPerJoinedRow)} for each row it's joined to, by the join's estimate - which expects " +
                       $"{RowCount(joined.JoinedRows)} to join.";
            }
            else if (kept.IsWholePredicate)
            {
                var also = new List<string>(2);
                if (kept.HasBitmap) also.Add("probe a hash join's bitmap");
                if (kept.OtherColumns.Count > 0) also.Add("filter on " + ColumnList(kept.OtherColumns));
                text = $"{figures} - but the reads also {string.Join(" and ", also)}, so that is the whole predicate's share, not these " +
                       "columns' alone, which keep at least as many.";
                if (kept.Basis >= UnselectiveShare)
                {
                    text += "  Even so, a seek would read most of the table: the index would help by covering the query, not by seeking.";
                    warning = true;
                }
            }
            else if (kept.Basis >= UnselectiveShare)
            {
                text = $"{figures}: a seek would still read most of the table, so the index would help by covering the query, not by " +
                       "seeking - and covering that much is close to a copy of the table.  Check the query needs that many rows.";
                warning = true;
            }
            else if (kept.Basis < SelectiveShare && flags.Count > 0)
            {
                // A flag the optimizer thinks is almost all the other value - it may be right, but it is the commonest wrong estimate.
                text = $"{figures}: selective only if that value really is that rare - {ColumnList(flags)} " +
                       $"{(flags.Count == 1 ? "is a bit" : "are bits")}, and a flag is usually mostly one value.  Check its statistics " +
                       "before trusting the estimate.";
                warning = kept.ActualShare is null;
            }
            else if (kept.Basis < SelectiveShare)
            {
                text = $"{figures}: selective, so a seek on this key reads little.";
            }
            else
            {
                text = figures + ".";
            }

            yield return new IndexAdviceFinding(IndexAdviceKind.Selectivity, text, warning, summary: summary);

            // In an actual plan: an estimate far out is why the optimizer asked, and the impact it gave was worked out from it.
            // Under a row goal the plan stops early, so its rows are held against what it expected under the goal.
            var expected = kept.RowGoalRows ?? kept.Rows;
            if (kept.ActualRows is { } actual && PlanOperator.EstimateErrorMultiple(actual, expected) is var error && error >= EstimateErrorWorthSaying)
            {
                var times = error.ToString("N0", CultureInfo.InvariantCulture);
                yield return new IndexAdviceFinding(IndexAdviceKind.Selectivity,
                    $"{times} times out - {Rows(expected)} rows expected, {Rows(actual)} produced.  The suggestion and its impact were " +
                    "worked out from that estimate, so they are as wrong as it is: out-of-date or unrepresentative statistics on " +
                    ColumnList(index.EqualityColumns.Concat(index.InequalityColumns)) + " would explain it, and are worth fixing first.",
                    isWarning: true, summary: $"Estimate {times}x out", label: "Estimate");
            }

            static string Rows(double rows) => PlanFormat.Rows(rows);

            static string Percent(double share) =>
                (share * 100).ToString(share < 0.001 ? "0.###" : share < 0.1 ? "0.#" : "0", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- the reads it would replace

        /// <summary>
        /// What the plan's reads say about a suggestion: which reads it would replace, the lookups it does away with, what
        /// the plan does with its columns, and a key column compared through an implicit conversion.  When the plan reads
        /// the table more than once and can't say which read the suggestion is for, only that.
        /// </summary>
        private static IEnumerable<IndexAdviceFinding> AccessFindings(PlanMissingIndex index, PlanAccessMatch match)
        {
            if (match.IsAmbiguous)
            {
                var nodes = string.Join(", ", match.Candidates.Select(p => p.Driver.NodeId.ToString(CultureInfo.InvariantCulture)));
                yield return new IndexAdviceFinding(IndexAdviceKind.Access,
                    $"{index.Table} is read more than once here (nodes {nodes}), and nothing in the plan says which read this is for, so " +
                    "what its reads say is left out.",
                    summary: "Read more than once", label: "Reads");
                yield break;
            }

            if (match.Path is not { } path) yield break;

            var keys = index.EqualityColumns.Concat(index.InequalityColumns).ToList();
            var wanted = keys.Concat(index.IncludedColumns).Distinct(StringComparer.Ordinal).ToList();

            // What it replaces - in a script, the notes list the reads with their predicates instead.
            var seeks = path.Reads.Where(op => !path.Lookups.Contains(op)).Select(PlanAccessPath.Describe).ToList();
            var replaces = string.Join(" and ", seeks) +
                           (path.Intersection is { } intersection ? ", intersected by " + PlanAccessPath.Describe(intersection) : string.Empty) +
                           string.Concat(path.Lookups.Select(op => ", then " + PlanAccessPath.Describe(op)));
            yield return new IndexAdviceFinding(IndexAdviceKind.Replaces, replaces + ".");

            // The lookups an index holding every column does away with: what they fetch, and what they filter.
            if (path.Lookups.Count > 0)
            {
                var fetched = path.Lookups.SelectMany(op => op.OutputList.Where(c => path.Instance.Owns(c) && c.Column is not null).Select(c => c.Column!))
                    .Distinct(StringComparer.Ordinal).ToList();
                var filtered = path.Lookups.SelectMany(op => op.ColumnUses
                        .Where(u => u.Role == PlanColumnRole.Residual && path.Instance.Owns(u.Column) && u.Column.Column is not null)
                        .Select(u => u.Column.Column!))
                    .Distinct(StringComparer.Ordinal).ToList();
                var still = fetched.Concat(filtered).Where(c => !wanted.Contains(c, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();

                var text = path.ActualLookups is { } actual
                    ? $"Ran {actual.ToString("N0", CultureInfo.InvariantCulture)} times (estimated {path.EstimatedLookups.ToString("N0", CultureInfo.InvariantCulture)})"
                    : $"Estimated to run {path.EstimatedLookups.ToString("N0", CultureInfo.InvariantCulture)} times";
                var purpose = new List<string>(2);
                if (fetched.Count > 0) purpose.Add("fetching " + ColumnList(fetched));
                if (filtered.Count > 0) purpose.Add("filtering " + ColumnList(filtered));
                if (purpose.Count > 0) text += ", " + string.Join(" and ", purpose);

                yield return still.Count == 0
                    ? new IndexAdviceFinding(IndexAdviceKind.Access, text + " - this index holds them, so the lookup goes.",
                        summary: "Removes " + (path.ActualLookups ?? (long)Math.Round(path.EstimatedLookups)).ToString("N0", CultureInfo.InvariantCulture) + " lookups",
                        label: path.Lookups.Count == 1 ? "Lookup" : "Lookups")
                    : new IndexAdviceFinding(IndexAdviceKind.Access, text + $" - this index lacks {ColumnList(still)}, so the lookup would still be needed.",
                        label: path.Lookups.Count == 1 ? "Lookup" : "Lookups");
            }

            // What the plan does with the columns, grouped by what it does: why each column is in the suggestion.
            var groups = new List<(string Use, List<string> Columns)>();
            var elsewhere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var column in wanted)
            {
                var uses = UsesOf(path, column);
                foreach (var (use, isElsewhere) in uses.Count == 0 ? [("not used elsewhere in the plan", false)] : uses)
                {
                    if (isElsewhere) elsewhere.Add(use);
                    var group = groups.FirstOrDefault(g => g.Use == use);
                    if (group.Columns is null) groups.Add(group = (use, []));
                    group.Columns.Add(column);
                }
            }

            // Every column returned - a query selecting all of them: where each is joined or sorted besides says nothing about
            // the index, and at a table's width it runs to a paragraph, so it is counted instead.
            var elsewhereGroups = groups.Where(g => elsewhere.Contains(g.Use)).ToList();
            if (elsewhereGroups.Count > MaxElsewhereNamed &&
                groups.Any(g => g.Use == ReturnedByStatement && g.Columns.Count == wanted.Count))
            {
                var columns = elsewhereGroups.SelectMany(g => g.Columns).Distinct(StringComparer.Ordinal).Count();
                var verbs = new[] { "joined", "filtered", "used" }
                    .Where(v => elsewhereGroups.SelectMany(g => g.Columns).Any(c => path.Consumers.GetValueOrDefault(c)?.Any(u => u.Operator is not null && u.Verb == v) == true))
                    .ToList();
                groups.RemoveAll(g => elsewhere.Contains(g.Use));

                // Said as it is: no columns of its own to name.
                groups.Add(($"{columns.ToString(CultureInfo.InvariantCulture)} of them {(columns == 1 ? "is" : "are")} also " +
                            $"{(verbs.Count == 1 ? verbs[0] : string.Join(", ", verbs.Take(verbs.Count - 1)) + " or " + verbs[^1])} elsewhere in the plan", []));
            }

            // The same columns said once: "are used at nodes 1, 2 and returned by the statement".
            for (var i = 0; i < groups.Count; i++)
            {
                for (var j = i + 1; j < groups.Count;)
                {
                    if (groups[i].Columns.Count > 0 && groups[j].Columns.SequenceEqual(groups[i].Columns, StringComparer.Ordinal) &&
                        !groups[i].Use.StartsWith("not ", StringComparison.Ordinal) && !groups[j].Use.StartsWith("not ", StringComparison.Ordinal))
                    {
                        groups[i] = (groups[i].Use + " and " + groups[j].Use, groups[i].Columns);
                        groups.RemoveAt(j);
                    }
                    else
                    {
                        j++;
                    }
                }
            }

            yield return new IndexAdviceFinding(IndexAdviceKind.Access,
                string.Join("; ", groups.Select((g, i) =>
                {
                    if (g.Columns.Count == 0) return g.Use;
                    var all = g.Columns.Count == wanted.Count && wanted.Count > 2;
                    var subject = all ? (i == 0 ? "All " : "all ") + wanted.Count.ToString(CultureInfo.InvariantCulture) + " of its columns" : ColumnList(g.Columns);
                    var verb = all || g.Columns.Count > 1 ? " are " : " is ";
                    return subject + (g.Use.StartsWith("not ", StringComparison.Ordinal) ? verb.TrimEnd() + "n't " + g.Use[4..] : verb + g.Use);
                })) + ".",
                label: "Columns");

            // A key column the path doesn't filter at all: the suggestion is for a join the optimizer costed and didn't choose.
            foreach (var key in keys.Where(k => !path.FilteredColumns.Contains(k, StringComparer.Ordinal) && path.IsJoinedOn(k)))
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Access,
                    $"{key} isn't filtered where {index.Table} is read - it is {Consumer(path, key)}.  Keyed on it, the index lets a nested " +
                    $"loops join seek {index.Table} for each row it's joined to: the plan the suggestion's impact is for, which the " +
                    "optimizer costed and didn't choose.  Worth it when few rows are joined; not when most of the table is.",
                    summary: "Key for a join", label: "Join");
            }

            // A key column compared with a value of another type: the conversion is in the way of the seek and the estimate.
            foreach (var (op, use) in path.Filters.Where(f => f.Use.IsImplicitlyConverted && keys.Contains(f.Use.Column.Column!, StringComparer.Ordinal))
                         .GroupBy(f => f.Use.Column.Column, StringComparer.Ordinal).Select(g => g.First()))
            {
                yield return new IndexAdviceFinding(IndexAdviceKind.Access,
                    $"{use.Column.Column} is compared through {use.WrappedIn} at {op.DisplayName} (node {op.NodeId.ToString(CultureInfo.InvariantCulture)}) - " +
                    "the value it is compared with is another type.  An index keyed on it can then only seek through a range worked out " +
                    "from the conversion, if at all, and the estimate suffers: giving the value the column's type fixes both, and may " +
                    "make the suggestion unnecessary.",
                    isWarning: true, summary: "Implicit conversion", label: "Conversion");
            }
        }

        /// <summary>
        /// What the plan does with <paramref name="column"/>, each once: how the path's reads filter it - "filtered by the Key
        /// Lookup (node 4)" - then what the rest of the plan does with it, in one phrase - "joined at nodes 23, 32 and used at
        /// Sort (node 26)" - then "returned by the statement".  The reads and the statement stay apart from the phrase, as
        /// they are what columns most often share.
        /// </summary>
        private static List<(string Use, bool Elsewhere)> UsesOf(PlanAccessPath path, string column)
        {
            var uses = new List<(string Use, bool Elsewhere)>();
            foreach (var (op, use) in path.Filters.Where(f => string.Equals(f.Use.Column.Column, column, StringComparison.Ordinal)))
            {
                var how = use.Role switch
                {
                    PlanColumnRole.SeekKey => "sought by",
                    PlanColumnRole.Probe => "probed by",
                    _ => "filtered by"
                };
                var described = how + " the " + op.DisplayName + " (node " + op.NodeId.ToString(CultureInfo.InvariantCulture) + ")";
                if (use.WrappedIn is { } wrap) described += " through " + wrap;
                if (!uses.Contains((described, false))) uses.Add((described, false));
            }

            var consumers = path.Consumers.GetValueOrDefault(column) ?? [];

            // The operators that do the same with it, together: one named, more by their nodes.
            var phrases = consumers.Where(c => c.Operator is not null)
                .GroupBy(c => c.Verb, StringComparer.Ordinal)
                .Select(g =>
                {
                    var operators = g.Select(c => c.Operator!).DistinctBy(op => op.NodeId).ToList();
                    return operators.Count == 1
                        ? g.Key + " at " + operators[0].DisplayName + " (node " + operators[0].NodeId.ToString(CultureInfo.InvariantCulture) + ")"
                        : g.Key + " at nodes " + string.Join(", ", operators.Select(op => op.NodeId).Order().Select(n => n.ToString(CultureInfo.InvariantCulture)));
                })
                .ToList();
            if (phrases.Count > 0)
            {
                uses.Add((phrases.Count == 1 ? phrases[0] : string.Join(", ", phrases.Take(phrases.Count - 1)) + " and " + phrases[^1], true));
            }

            if (consumers.Any(c => c.Operator is null)) uses.Add((ReturnedByStatement, false));
            return uses;
        }

        private const string ReturnedByStatement = "returned by the statement";

        /// <summary>
        /// The most columns' uses elsewhere in the plan named when the statement returns every column: past this, they're
        /// counted - "13 of them are also joined or used elsewhere in the plan".
        /// </summary>
        private const int MaxElsewhereNamed = 3;

        private static string Consumer(PlanAccessPath path, string column) =>
            path.Consumers.GetValueOrDefault(column)?.FirstOrDefault(c => c.Role is PlanColumnRole.Join or PlanColumnRole.OuterReference or PlanColumnRole.SeekValue).Describe()
            ?? "joined above it";

        /// <summary>The suggestion's key columns when every one of them is a bit - none when any isn't, or isn't known.</summary>
        private static IReadOnlyList<string> BitOnlyKey(PlanMissingIndex index, TableDefinitionModel? definition)
        {
            if (definition is null) return [];
            var keys = index.EqualityColumns.Concat(index.InequalityColumns).ToList();
            return keys.Count > 0 && keys.All(k => definition.Column(k)?.TypeName == "bit") ? keys : [];
        }

        /// <summary>
        /// A key of nothing but flags: at most two values each, so a seek on it only narrows to the rarer value, and an
        /// index keyed on the common one is most of the table in another order.
        /// </summary>
        private static IndexAdviceFinding? Cardinality(PlanMissingIndex index, TableDefinitionModel definition)
        {
            var flags = BitOnlyKey(index, definition);
            if (flags.Count == 0) return null;

            var values = flags.Count == 1 ? "two values" : $"{(1 << Math.Min(flags.Count, 16)).ToString("N0", CultureInfo.InvariantCulture)} combinations of values";
            return new IndexAdviceFinding(IndexAdviceKind.Cardinality,
                $"Keyed only on {string.Join(", ", flags)} ({(flags.Count == 1 ? "a bit" : "bits")}): at most {values}, so a seek on it narrows " +
                "the rows only when the query wants a rare value, and does nothing to narrow or order them further.  If the query always " +
                $"wants the same value, a filtered index (WHERE {flags[0]} = that value) keyed on the columns it joins, filters or sorts on " +
                "usually serves it better.  For the common value, an index keyed on the flag alone is most of the table in another order.",
                isWarning: true);
        }

        // ---------------------------------------------------------------- range columns

        /// <summary>
        /// How well a comparison on <paramref name="column"/> narrows the rows, from how the path compares it: bounded on
        /// both sides (a date between two values) best, then one side or a LIKE prefix, then &lt;&gt; or IS NOT NULL.  Only
        /// the form of the predicate - the plan has no figures for one column's share of it.
        /// </summary>
        private static (int Rank, string Words) RangeOf(PlanAccessPath path, string column)
        {
            var uses = path.Filters.Where(f => f.Use.Role != PlanColumnRole.Probe && string.Equals(f.Use.Column.Column, column, StringComparison.Ordinal))
                .Select(f => f.Use).ToList();

            // Not compared where the table is read - filtered above it, say: nothing to judge it by.
            if (uses.Count == 0) return (-1, "not compared where the table is read");

            // A LIKE prefix is sought as a range from it to the next prefix, so it looks bounded: it is as narrow as the prefix.
            if (uses.Any(u => u.Comparison == "LIKE")) return (1, "a LIKE prefix");

            var lower = uses.Any(u => u.IsLowerBound);
            var upper = uses.Any(u => u.IsUpperBound);
            if (lower && upper) return (2, "bounded on both sides");
            if (lower || upper) return (1, "bounded on one side");
            if (uses.Any(u => u.Comparison == "NE")) return (0, "only compared with <>");
            if (uses.Any(u => u.Comparison == "IS NOT")) return (0, "only tested IS NOT NULL");
            return (0, "not bounded here");
        }

        /// <summary>
        /// The suggestion's inequality columns with the one that narrows most first, by <see cref="RangeOf"/> - as listed,
        /// in the table's column order, where the path doesn't tell them apart, doesn't compare one of them, or there's no
        /// path.
        /// </summary>
        private static IReadOnlyList<string> OrderedRanges(PlanMissingIndex index, PlanAccessPath? path)
        {
            if (path is null || index.InequalityColumns.Count < 2) return index.InequalityColumns;

            var ranks = index.InequalityColumns.ToDictionary(c => c, c => RangeOf(path, c).Rank, StringComparer.Ordinal);
            return ranks.Values.Any(r => r < 0)
                ? index.InequalityColumns
                : index.InequalityColumns.OrderByDescending(c => ranks[c]).ToList();
        }

        /// <summary>
        /// A suggestion with more than one inequality column: a key can be sought on only the first, and the suggestion
        /// lists them in the table's column order, not by how much each narrows the rows.  Where the plan's predicates
        /// show a later one is bounded on both sides and the first isn't - a date between two values behind a LIKE prefix -
        /// the key with that one first, as a warning; otherwise only that the order matters.
        /// </summary>
        private static IndexAdviceFinding? RangeOrder(PlanMissingIndex index, TableDefinitionModel? definition, PlanAccessPath? path)
        {
            var ranges = index.InequalityColumns;
            if (ranges.Count < 2) return null;

            var first = ranges[0];
            var rest = ColumnList(ranges.Skip(1));
            const string head = "A key is sought on only its first inequality column, and the suggestion lists them in the table's column order";
            if (path is null)
            {
                return new IndexAdviceFinding(IndexAdviceKind.RangeOrder,
                    $"{head}, not by how much each narrows the rows: as written it seeks on {first} and checks {rest} row by row.  Put the " +
                    "one that narrows the rows most first.");
            }

            var ordered = OrderedRanges(index, path);
            var best = ordered[0];
            var (_, firstWords) = RangeOf(path, first);
            if (string.Equals(best, first, StringComparison.Ordinal))
            {
                return new IndexAdviceFinding(IndexAdviceKind.RangeOrder,
                    $"{head}: as written it seeks on {first} ({firstWords}) and checks {rest} row by row.  If {rest} narrows the rows " +
                    "more, put it first.");
            }

            var (_, bestWords) = RangeOf(path, best);
            var text = $"{head}: as written it seeks on {first} - {firstWords} - and checks {rest} row by row.  {best} is {bestWords} " +
                       "here, which usually narrows the rows far more: sought first, it does the work.";
            if (definition?.Clustered?.KeyNames.Contains(first, StringComparer.Ordinal) == true)
            {
                text += $"  {first} is the clustered key, so every nonclustered index holds it already: in the key it serves only that range.";
            }

            return new IndexAdviceFinding(IndexAdviceKind.RangeOrder, text, isWarning: true,
                script: Create(index, index.EqualityColumns.Concat(ordered).ToList(), index.IncludedColumns));
        }

        // ---------------------------------------------------------------- text

        /// <summary>"keys (A, B) range (C) include (D)" - a suggestion in a line.</summary>
        internal static string DescribeSuggestion(PlanMissingIndex index)
        {
            var parts = new List<string>(3);
            if (index.EqualityColumns.Count > 0) parts.Add("equality (" + string.Join(", ", index.EqualityColumns) + ")");
            if (index.InequalityColumns.Count > 0) parts.Add("inequality (" + string.Join(", ", index.InequalityColumns) + ")");
            if (index.IncludedColumns.Count > 0) parts.Add("include (" + string.Join(", ", index.IncludedColumns) + ")");
            return string.Join(" ", parts);
        }

        private static string Count(int count, string one, string many) =>
            count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? one : many);

        private static string Quote(string name) => PlanObjectReference.Quote(name);
    }
}
