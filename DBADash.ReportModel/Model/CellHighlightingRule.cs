using DBADash.Reports;
using System;
using System.Drawing;

namespace DBADashGUI.CustomReports
{
    /// <summary>The styles of a font.  The names and values are System.Drawing.FontStyle's, which rules were saved with.</summary>
    [Flags]
    public enum ReportFontStyle
    {
        Regular = 0,
        Bold = 1,
        Italic = 2,
        Underline = 4,
        Strikeout = 8
    }

    /// <summary>
    /// A single rule and associated formatting that should be applied if the rule is met.
    /// </summary>
    [Serializable]
    public class CellHighlightingRule : HighlightingCondition
    {
        public Color BackColor { get; set; }
        public Color ForeColor { get; set; }

        public Color BackColorDark { get; set; }
        public Color ForeColorDark { get; set; }

        /// <summary>
        /// A font for the cell, as its invariant description - "Segoe UI, 9pt, style=Bold".  Text rather than a Font, which is a GDI+
        /// handle, so a rule can be used where there is no GDI+.  It is what the font has always been saved as.
        /// </summary>
        public string Font { get; set; }

        /// <summary>
        /// Font style (e.g. Bold) to apply relative to the cell's own current font, instead of a fixed <see cref="Font"/>.
        /// Preferred over <see cref="Font"/> for a style-only change (no family/size change), since it stays
        /// consistent with the grid's actual theme/DPI-scaled font rather than a hard-coded one. Ignored if
        /// <see cref="Font"/> is also set.
        /// </summary>
        public ReportFontStyle? RelativeFontStyle { get; set; }

        public DBADashStatus.DBADashStatusEnum? Status { get; set; }
    }
}
