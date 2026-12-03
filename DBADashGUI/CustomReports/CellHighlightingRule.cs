using DBADash.Reports;
using System;
using System.Drawing;
using System.Windows.Forms;
using Newtonsoft.Json;

namespace DBADashGUI.CustomReports
{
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

        public Font Font { get; set; }

        /// <summary>
        /// Font style (e.g. Bold) to apply relative to the cell's own current font, instead of a fixed <see cref="Font"/>.
        /// Preferred over <see cref="Font"/> for a style-only change (no family/size change), since it stays
        /// consistent with the grid's actual theme/DPI-scaled font rather than a hard-coded one. Ignored if
        /// <see cref="Font"/> is also set.
        /// </summary>
        public FontStyle? RelativeFontStyle { get; set; }

        public DBADashStatus.DBADashStatusEnum? Status { get; set; }

        /// <summary>
        /// Call to apply formatting to a cell if the condition is met.
        /// </summary>
        /// <param name="formattedCell">The cell to apply formatting to</param>
        /// <param name="value">The value to check against the rule.  Usually the value of the formatted cell but it could also be from a different column</param>
        /// <param name="isDarkMode"></param>
        /// <returns></returns>
        public bool ApplyFormatting(DataGridViewCell formattedCell, object value, bool isDarkMode)
        {
            if (!IsMet(value)) return false;
            ApplyFormatting(formattedCell, isDarkMode);
            return true;
        }

        /// <summary>
        /// Applies formatting to a cell when the condition is met.
        /// </summary>
        /// <param name="formattedCell">The cell to apply formatting to</param>
        /// <param name="isDarkMode">Option to use dark mode formatting if specified</param>
        private void ApplyFormatting(DataGridViewCell formattedCell, bool isDarkMode)
        {
            if (Status != null)
            {
                formattedCell.SetStatusColor((DBADashStatus.DBADashStatusEnum)(Status));
                ApplyFont(formattedCell);
                return;
            }
            var b = isDarkMode && BackColorDark != Color.Empty ? BackColorDark : BackColor;
            var f = isDarkMode && ForeColorDark != Color.Empty ? ForeColorDark : ForeColor;
            if (b != Color.Empty) formattedCell.Style.BackColor = b;
            if (f != Color.Empty) formattedCell.Style.ForeColor = f;
            ApplyFont(formattedCell);

            if (f != Color.Empty && formattedCell is DataGridViewLinkCell linkCell)
            {
                linkCell.LinkColor = f;
                linkCell.ActiveLinkColor = f;
                linkCell.VisitedLinkColor = f;
            }
            if (b != Color.Empty) formattedCell.Style.SelectionBackColor = b.AdjustBasedOnLuminance();
        }

        // Cache of the derived RelativeFontStyle font, keyed by the base font it was derived from, so repeated
        // calls (e.g. once per row on every RowsAdded/sort) don't each allocate a new Font/GDI handle.
        private Font relativeFontCacheBase;
        private Font relativeFontCache;

        private void ApplyFont(DataGridViewCell formattedCell)
        {
            if (Font != null)
            {
                formattedCell.Style.Font = Font;
                return;
            }
            if (RelativeFontStyle == null) return;
            var baseFont = formattedCell.InheritedStyle.Font;
            if (relativeFontCacheBase != baseFont)
            {
                relativeFontCache = new Font(baseFont, RelativeFontStyle.Value);
                relativeFontCacheBase = baseFont;
            }
            formattedCell.Style.Font = relativeFontCache;
        }
    }
}