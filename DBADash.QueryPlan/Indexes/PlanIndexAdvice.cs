using DBADash.QueryPlan.Model;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.QueryPlan.Indexes
{
    /// <summary>
    /// The advice on every missing index suggestion of one or more statements, from <see cref="TableIndexAdvisor"/>, so the
    /// Missing Indexes tab, the properties panel, an insight's T-SQL and the Tables tab all say the same thing about a
    /// suggestion and number it the same way.
    ///
    /// One statement's suggestions are numbered as the statement lists them, best first, whichever table each is for -
    /// as its Missing Indexes tab shows them.  Several statements' are numbered within each table, as there is no one
    /// list they all belong to.  Suggestions on temp tables aren't advised on: there is no definition to compare with.
    /// </summary>
    public sealed class PlanIndexAdvice
    {
        private readonly Dictionary<PlanMissingIndex, MissingIndexAdvice> _advice = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PlanMissingIndex, PlanOperator> _readers = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PlanMissingIndex, PlanAccessMatch> _access = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PlanTableKey, TableIndexAdvice> _tables = new();

        private PlanIndexAdvice()
        {
        }

        public static PlanIndexAdvice None { get; } = new();

        /// <summary>True when at least one table's suggestions were compared with its definition.</summary>
        public bool HasDefinitions => _tables.Values.Any(t => t.HasDefinition);

        /// <summary>What was found for <paramref name="index"/>, or null - a temp table's, or one not in these statements.</summary>
        public MissingIndexAdvice? For(PlanMissingIndex index) => _advice.GetValueOrDefault(index);

        /// <summary>The operator that reads the table <paramref name="index"/> is for, where the plan says - "Read by" in its notes.</summary>
        public PlanOperator? ReaderOf(PlanMissingIndex index) => _readers.GetValueOrDefault(index);

        /// <summary>
        /// Which of its statement's access paths <paramref name="index"/> is for - the reads it would replace - or null
        /// when the plan doesn't read its table in a way that holds its columns.
        /// </summary>
        public PlanAccessMatch? AccessOf(PlanMissingIndex index) => _access.GetValueOrDefault(index);

        /// <summary>The advice on one table's suggestions, best first.</summary>
        public TableIndexAdvice ForTable(PlanTableKey table) => _tables.GetValueOrDefault(table) ?? TableIndexAdvice.None;

        /// <summary>One statement's suggestions, numbered as it lists them.</summary>
        public static PlanIndexAdvice For(PlanStatement statement, Func<PlanTable, TableDefinitionModel?> definition) =>
            For([statement], definition);

        /// <param name="definition">The definition of a table, where it is to hand, or null - compared with each other only.</param>
        public static PlanIndexAdvice For(IReadOnlyCollection<PlanStatement> statements, Func<PlanTable, TableDefinitionModel?> definition)
        {
            ArgumentNullException.ThrowIfNull(statements);
            ArgumentNullException.ThrowIfNull(definition);

            var advice = new PlanIndexAdvice();
            if (!statements.Any(s => s.MissingIndexes.Count > 0)) return advice;

            // As the statement's Missing Indexes tab and script number them: best first, ties as the plan lists them.
            Func<PlanMissingIndex, int>? number = null;
            if (statements.Count == 1)
            {
                var ordered = statements.First().MissingIndexes.OrderByDescending(i => i.Impact).ToList();
                number = index => ordered.FindIndex(i => ReferenceEquals(i, index)) + 1;
            }

            foreach (var statement in statements.Where(s => s.MissingIndexes.Count > 0))
            {
                foreach (var op in statement.Operators)
                {
                    foreach (var index in statement.MissingIndexesFor(op)) advice._readers.TryAdd(index, op);
                }

                // Each suggestion matched to the reads of its own statement - a suggestion is about one statement's plan.
                var paths = PlanAccessPaths.In(statement);
                foreach (var index in statement.MissingIndexes)
                {
                    var match = PlanAccessPaths.Match(paths, index);
                    if (match.Path is not null || match.IsAmbiguous) advice._access[index] = match;
                }
            }

            foreach (var table in PlanTables.In(statements).Where(t => t.MissingIndexes.Count > 0))
            {
                var tableAdvice = TableIndexAdvisor.Advise(table, Definition(table), number, advice.AccessOf);
                advice._tables[table.Key] = tableAdvice;
                foreach (var suggestion in tableAdvice.Suggestions) advice._advice[suggestion.Index] = suggestion;
            }

            // The same suggestion from two statements, or twice in one, is advised on once: the copies say the same.
            foreach (var index in statements.SelectMany(s => s.MissingIndexes))
            {
                if (advice._advice.ContainsKey(index)) continue;
                var same = advice._advice.Values.FirstOrDefault(a => string.Equals(a.Index.CreateStatement, index.CreateStatement, StringComparison.Ordinal));
                if (same is not null) advice._advice[index] = same;
            }

            return advice;

            TableDefinitionModel? Definition(PlanTable table)
            {
                try
                {
                    return definition(table);
                }
                catch (Exception)
                {
                    // A definition that can't be read costs the comparison with it, not the rest of the advice.
                    return null;
                }
            }
        }
    }
}
