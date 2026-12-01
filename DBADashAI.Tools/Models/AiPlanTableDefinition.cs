namespace DBADashAI.Models
{
    /// <summary>
    /// A table, view or function the plan reads or writes, as the viewer's Tables tab scripted it - its columns, indexes,
    /// constraints, triggers and statistics.  The plan names the indexes it used; this is what says which others exist.
    /// </summary>
    public class AiPlanTableDefinition
    {
        public string? Database { get; set; }

        /// <summary>Schema-qualified, e.g. "dbo.Orders".</summary>
        public string Name { get; set; } = string.Empty;

        public string? ObjectType { get; set; }

        /// <summary>
        /// Where the definition came from and how current it is - a schema snapshot, which can be days old, or the instance
        /// as it was when the reader asked.
        /// </summary>
        public string? Source { get; set; }

        /// <summary>The definition.  Empty when there wasn't one to be had, and <see cref="Note"/> says why.</summary>
        public string? Ddl { get; set; }

        /// <summary>True when the caller cut the definition short to keep the request a sensible size.</summary>
        public bool Truncated { get; set; }

        public string? Note { get; set; }

        /// <summary>
        /// What the viewer worked out about the plan's missing index suggestions for the table, against the indexes in
        /// <see cref="Ddl"/>: one already there, one to widen instead, suggestions that can be one index, wide or
        /// large-object included columns, a rough size, and how much of the table the predicate keeps.  One line per
        /// suggestion, its findings after it.
        /// </summary>
        public List<string>? IndexAdvice { get; set; }
    }
}
