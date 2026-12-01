using System;

namespace DBADash.QueryPlan.Model
{
    /// <summary>What an operator does with a column it names - see <see cref="PlanColumnUse"/>.</summary>
    public enum PlanColumnRole
    {
        /// <summary>A key column of the index a seek seeks on: RangeColumns.</summary>
        SeekKey,

        /// <summary>What a seek seeks for: RangeExpressions - a value, a parameter, or another operator's column.</summary>
        SeekValue,

        /// <summary>A seek's or scan's own predicate, applied to every row it reads.</summary>
        Residual,

        /// <summary>The column a residual predicate probes a hash join's bitmap with.</summary>
        Probe,

        /// <summary>What a join joins on: hash keys, merge columns, a join's predicate or residual.</summary>
        Join,

        /// <summary>A nested loops join's outer reference - a value handed to its inner side.</summary>
        OuterReference,

        /// <summary>A Filter's predicate, or another operator's that isn't a read's or a join's.</summary>
        Filter,

        /// <summary>A column the operator itself defines - a read's output, or a Compute Scalar's expression.</summary>
        Defined,

        /// <summary>Anything else: sort and group keys, expressions, the values of an update.</summary>
        Other
    }

    /// <summary>
    /// A column an operator names and what it does with it, read from the plan's structure rather than its text - which
    /// names columns the same whichever table or alias they belong to.  What lets the reads of one table be told from
    /// another's, and from the same table's under another alias.
    /// </summary>
    public sealed class PlanColumnUse
    {
        internal PlanColumnUse(PlanColumnReference column, PlanColumnRole role, string? wrappedIn, string? comparison = null)
        {
            Column = column;
            Role = role;
            WrappedIn = wrappedIn;
            Comparison = comparison;
        }

        public PlanColumnReference Column { get; }

        public PlanColumnRole Role { get; }

        /// <summary>
        /// What the column is wrapped in where the operator uses it - "CONVERT_IMPLICIT(nvarchar)", "CONVERT", a function's
        /// name - or null when it's used as it is.  The outermost, as that's what a comparison sees.
        /// </summary>
        public string? WrappedIn { get; }

        /// <summary>True when it is wrapped in an implicit conversion - a value of another type compared with it.</summary>
        public bool IsImplicitlyConverted => WrappedIn?.StartsWith("CONVERT_IMPLICIT", StringComparison.Ordinal) == true;

        /// <summary>
        /// The comparison the column is an operand of, as if it were on the left: "EQ", "GE", "LT", "IS", "IS NOT",
        /// "LIKE" - a seek's range from its ScanType - or null when it isn't compared (an output, a join's hash key, a
        /// value inside ISNULL or CASE), or the comparison is under an OR, a NOT or a CASE, where it doesn't decide on its own
        /// whether a row is kept.  "@from &lt;= col" is GE for col and LE for @from.
        /// </summary>
        public string? Comparison { get; }

        /// <summary>True when it is compared as a lower bound: col &gt;= x, col &gt; x, a seek's start.</summary>
        public bool IsLowerBound => Comparison is "GE" or "GT";

        /// <summary>True when it is compared as an upper bound: col &lt;= x, col &lt; x, a seek's end.</summary>
        public bool IsUpperBound => Comparison is "LE" or "LT";

        /// <summary>
        /// True when a NULL here would make the comparison match nothing - an =, &lt;, &gt;=, &lt;&gt;, LIKE - unlike
        /// IS NULL, which is how NULL is meant to be tested.
        /// </summary>
        public bool NullMatchesNothing => Comparison is not null and not "IS" and not "IS NOT";

        public override string ToString() => Role + " " + Column + (WrappedIn is null ? string.Empty : " in " + WrappedIn) +
                                             (Comparison is null ? string.Empty : " " + Comparison);
    }
}
