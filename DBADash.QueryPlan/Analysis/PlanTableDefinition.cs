using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DBADash.QueryPlan.Analysis
{
    /// <summary>
    /// The definition of a table, view or function a plan reads or writes - its columns, indexes, constraints, triggers
    /// and statistics - as the plan viewer's Tables tab scripted it.
    ///
    /// A plan names the indexes it used, not the ones it could have.  Without the definition a model asked about a scan
    /// suggests an index that already exists, or one that duplicates three others; with it, it can say which existing
    /// index is nearly right and what widening it would cost.
    /// </summary>
    public sealed record PlanTableDefinition
    {
        /// <summary>
        /// A definition long enough to be worth cutting.  A wide table with thirty indexes and its statistics runs past
        /// this; the columns, keys and indexes come first in the script and the statistics last, so the cut takes the
        /// least useful part.
        /// </summary>
        public const int MaxDdlLength = 16 * 1024;

        /// <summary>
        /// All the definitions together.  Past this the rest are left out whole and named, rather than each cut to a
        /// sliver: the tables go in order of their share of the statement's cost, so what is left out is what matters least.
        /// </summary>
        public const int MaxTotalLength = 64 * 1024;

        public string Database { get; init; } = string.Empty;

        /// <summary>Schema-qualified, e.g. "dbo.Orders".</summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>Table, View and the like, where the source said.</summary>
        public string? ObjectType { get; init; }

        /// <summary>
        /// Where it came from and how current it is - "schema snapshot taken ..." or "scripted from ... at ...".  A snapshot
        /// can be days old, and an index added since is exactly what a model would otherwise go on to suggest.
        /// </summary>
        public string Source { get; init; } = string.Empty;

        /// <summary>The definition, or empty when there wasn't one to be had - <see cref="Note"/> says why.</summary>
        public string Ddl { get; init; } = string.Empty;

        /// <summary>True when <see cref="Ddl"/> was cut to <see cref="MaxDdlLength"/>.</summary>
        public bool Truncated { get; init; }

        /// <summary>Why there is no definition, when there isn't.</summary>
        public string? Note { get; init; }

        /// <summary>
        /// What the viewer worked out about the plan's missing index suggestions for the table against the indexes in
        /// <see cref="Ddl"/> - see <see cref="Indexes.TableIndexAdvice.Describe"/>.  Names, types and figures only, never a
        /// literal, so masking has nothing in it to mask.  Empty when the plan suggested no index for the table.
        /// </summary>
        public IReadOnlyList<string> IndexAdvice { get; init; } = Array.Empty<string>();

        public bool HasDdl => Ddl.Length > 0;

        /// <summary>How much of the request it takes - the definition and the advice.</summary>
        public int Length => Ddl.Length + IndexAdvice.Sum(line => line.Length + 1);

        public string QualifiedName => Database + "." + Name;

        /// <summary>A definition cut to <see cref="MaxDdlLength"/> at a line break, saying so when it was.</summary>
        public static PlanTableDefinition Create(string database, string name, string? objectType, string source, string? ddl, string? note = null,
            IReadOnlyList<string>? indexAdvice = null)
        {
            ddl ??= string.Empty;
            var truncated = ddl.Length > MaxDdlLength;
            if (truncated)
            {
                var cut = ddl.LastIndexOf('\n', MaxDdlLength - 1);
                ddl = ddl[..(cut > MaxDdlLength / 2 ? cut : MaxDdlLength)].TrimEnd('\r') + Environment.NewLine + "-- [truncated]";
            }

            return new PlanTableDefinition
            {
                Database = database,
                Name = name,
                ObjectType = objectType,
                Source = source,
                Ddl = ddl,
                Truncated = truncated,
                Note = ddl.Length == 0 ? note ?? "No definition was found." : note,
                IndexAdvice = indexAdvice ?? Array.Empty<string>()
            };
        }

        /// <summary>
        /// The definitions that fit in <see cref="MaxTotalLength"/>, in the order given, and the names of those that
        /// didn't.  The first always goes - it is cut to <see cref="MaxDdlLength"/> already, well under the total.
        /// </summary>
        public static (IReadOnlyList<PlanTableDefinition> Sent, IReadOnlyList<string> LeftOut) Fit(IEnumerable<PlanTableDefinition> definitions)
        {
            var sent = new List<PlanTableDefinition>();
            var leftOut = new List<string>();
            var total = 0;

            foreach (var definition in definitions)
            {
                if (total + definition.Length > MaxTotalLength)
                {
                    leftOut.Add(definition.QualifiedName);
                    continue;
                }

                total += definition.Length;
                sent.Add(definition);
            }

            return (sent, leftOut);
        }

        /// <summary>The one line heading a definition in the preview and the prompt.</summary>
        public string Heading()
        {
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(ObjectType)) details.Add(ObjectType!);
            if (!string.IsNullOrWhiteSpace(Source)) details.Add(Source);
            if (Truncated) details.Add(string.Format(CultureInfo.InvariantCulture, "cut to {0:N0} KB", MaxDdlLength / 1024));

            return details.Count == 0 ? QualifiedName : $"{QualifiedName} ({string.Join(", ", details)})";
        }

        public override string ToString() => Heading();

        internal static IReadOnlyList<PlanTableDefinition> None { get; } = Array.Empty<PlanTableDefinition>();

        internal static bool AnyWithDdl(IEnumerable<PlanTableDefinition> definitions) => definitions.Any(d => d.HasDdl);
    }
}
