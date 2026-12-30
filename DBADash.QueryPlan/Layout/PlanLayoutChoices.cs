namespace DBADash.QueryPlan.Layout
{
    /// <summary>How the plan viewers offer the layout settings that are a scale: the choices in order, with what to call each.</summary>
    public static class PlanLayoutChoices
    {
        /// <summary>
        /// The operator widths on offer, narrowest first, as the menu's wording and the short name the
        /// slider shows.  One list so the menu and the slider cannot drift apart, and in the order the
        /// slider runs.
        /// </summary>
        public static readonly (PlanNodeWidth Width, string Text, string Short, string Tip)[] OperatorWidths =
        [
            (PlanNodeWidth.Stacked, "Stacked (Icon Above Text)", "Stacked",
                "The narrowest: the icon above the operator's name, as SSMS draws it, with long names and figures wrapping onto more lines.  Operators are taller but take far less width."),
            (PlanNodeWidth.SuperCompact, "Super Compact", "Super Compact",
                "As narrow as an operator can usefully be: its icon and the start of its name.  For seeing the shape of a very deep plan; hover an operator for the rest."),
            (PlanNodeWidth.Compact, "Compact", "Compact",
                "Narrow operators, so a deep plan fits the window.  Long names are cut short sooner."),
            (PlanNodeWidth.Normal, "Normal", "Normal",
                "Wide enough for most operator and object names."),
            (PlanNodeWidth.Wide, "Wide", "Wide",
                "Room for longer object and index names."),
            (PlanNodeWidth.Widest, "Widest", "Widest",
                "Wide enough that names are rarely cut short, at the cost of a much wider plan.")
        ];

        /// <summary>The column spacings on offer, tightest first - see <see cref="OperatorWidths"/>.</summary>
        public static readonly (PlanColumnSpacing Spacing, string Text, string Tip)[] ColumnSpacings =
        [
            (PlanColumnSpacing.Tight, "Tight",
                "Just room for the arrows, so a deep plan fits.  Row counts may crowd the arrows' corners."),
            (PlanColumnSpacing.Normal, "Normal",
                "Room for a row count and the corner of a thick arrow."),
            (PlanColumnSpacing.Wide, "Wide",
                "More room, so the arrows and their row counts stand apart."),
            (PlanColumnSpacing.Widest, "Widest",
                "Plenty of room between columns, for reading the arrows rather than fitting the plan.")
        ];
    }
}
