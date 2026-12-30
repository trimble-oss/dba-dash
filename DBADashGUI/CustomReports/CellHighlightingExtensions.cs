using DBADashGUI.Theme;
using System;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>Applies the shared highlighting rules to a grid.</summary>
    public static class CellHighlightingExtensions
    {
        /// <summary>
        /// The fonts made for a rule, so repeated calls (e.g. once per row on every RowsAdded/sort) don't each allocate a new
        /// Font/GDI handle.
        /// </summary>
        private sealed class RuleFonts
        {
            /// <summary>What <see cref="Font"/> was made from</summary>
            public string Description;

            public Font Font;

            /// <summary>The cell font and style <see cref="Relative"/> was made from</summary>
            public Font RelativeTo;

            public ReportFontStyle RelativeStyle;
            public Font Relative;
        }

        private static readonly ConditionalWeakTable<CellHighlightingRule, RuleFonts> Fonts = new();

        /// <summary>The rule's font, or null for none.</summary>
        public static Font GetFont(this CellHighlightingRule rule)
        {
            if (string.IsNullOrEmpty(rule.Font)) return null;
            var fonts = Fonts.GetOrCreateValue(rule);
            if (fonts.Description == rule.Font) return fonts.Font;
            fonts.Font = ParseFont(rule.Font);
            fonts.Description = rule.Font;
            return fonts.Font;
        }

        public static void SetFont(this CellHighlightingRule rule, Font font) => rule.Font = DescribeFont(font);

        /// <summary>A font as a rule keeps it, or null for none.</summary>
        public static string DescribeFont(Font font) =>
            font == null ? null : TypeDescriptor.GetConverter(typeof(Font)).ConvertToInvariantString(font);

        /// <summary>The font a rule's description is of.  Null if it isn't one, which leaves the cell with its own font.</summary>
        public static Font ParseFont(string description)
        {
            if (string.IsNullOrEmpty(description)) return null;
            try
            {
                return (Font)TypeDescriptor.GetConverter(typeof(Font)).ConvertFromInvariantString(description);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Highlighting rule font '{description}' ignored: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Call to apply formatting to a cell if the condition is met.
        /// </summary>
        /// <param name="rule">The rule to check</param>
        /// <param name="formattedCell">The cell to apply formatting to</param>
        /// <param name="value">The value to check against the rule.  Usually the value of the formatted cell but it could also be from a different column</param>
        /// <param name="isDarkMode"></param>
        /// <returns></returns>
        public static bool ApplyFormatting(this CellHighlightingRule rule, DataGridViewCell formattedCell, object value, bool isDarkMode)
        {
            if (!rule.IsMet(value)) return false;
            ApplyFormatting(rule, formattedCell, isDarkMode);
            return true;
        }

        /// <summary>
        /// Applies formatting to a cell when the condition is met.
        /// </summary>
        private static void ApplyFormatting(CellHighlightingRule rule, DataGridViewCell formattedCell, bool isDarkMode)
        {
            if (rule.Status != null)
            {
                formattedCell.SetStatusColor(rule.Status.Value);
                ApplyFont(rule, formattedCell);
                return;
            }
            var b = isDarkMode && rule.BackColorDark != Color.Empty ? rule.BackColorDark : rule.BackColor;
            var f = isDarkMode && rule.ForeColorDark != Color.Empty ? rule.ForeColorDark : rule.ForeColor;
            if (b != Color.Empty) formattedCell.Style.BackColor = b;
            if (f != Color.Empty) formattedCell.Style.ForeColor = f;
            ApplyFont(rule, formattedCell);

            if (f != Color.Empty && formattedCell is DataGridViewLinkCell linkCell)
            {
                linkCell.LinkColor = f;
                linkCell.ActiveLinkColor = f;
                linkCell.VisitedLinkColor = f;
            }
            if (b != Color.Empty) formattedCell.Style.SelectionBackColor = b.AdjustBasedOnLuminance();
        }

        private static void ApplyFont(CellHighlightingRule rule, DataGridViewCell formattedCell)
        {
            if (rule.GetFont() is { } font)
            {
                formattedCell.Style.Font = font;
                return;
            }
            if (rule.RelativeFontStyle is not { } style) return;
            var baseFont = formattedCell.InheritedStyle.Font;
            var fonts = Fonts.GetOrCreateValue(rule);
            if (fonts.Relative == null || fonts.RelativeTo != baseFont || fonts.RelativeStyle != style)
            {
                fonts.Relative = new Font(baseFont, (FontStyle)style);
                fonts.RelativeTo = baseFont;
                fonts.RelativeStyle = style;
            }
            formattedCell.Style.Font = fonts.Relative;
        }

        /// <summary>
        /// Evaluate all rules against the given value and apply formatting associated with the first rule that matches
        /// </summary>
        /// <param name="formattedCell">Cell to format</param>
        /// <param name="value">Value to check against the rules</param>
        /// <param name="isDarkMode">Option for dark mode formatting if available</param>
        /// <param name="defaultStyle">Default cell style if no rules match</param>
        /// <returns></returns>
        public static bool ApplyFormatting(this CellHighlightingRuleSet ruleSet, DataGridViewCell formattedCell, object value, bool isDarkMode, DataGridViewCellStyle defaultStyle)
        {
            if (ruleSet.IsStatusColumn)
            {
                if (int.TryParse((value.DBNullToNull() ?? string.Empty).ToString(), out var intValue))
                {
                    var status = DBADashStatus.ConvertToDBADashStatusEnum(intValue);
                    formattedCell.SetStatusColor(status ?? DBADashStatus.DBADashStatusEnum.NA);
                }
                else
                {
                    formattedCell.SetStatusColor(DBADashStatus.DBADashStatusEnum.NA);
                }

                return true;
            }
            foreach (var rule in ruleSet.Rules)
            {
                if (rule.ApplyFormatting(formattedCell, value, isDarkMode))
                {
                    return true;
                }
            }
            formattedCell.Style = defaultStyle;
            return false;
        }

        /// <summary>
        /// Call this method when a row is added to the DataGridView to apply formatting to the new row
        /// </summary>
        /// <param name="dgv">DataGridView control</param>
        /// <param name="e">DataGridViewRowsAddedEventArgs associated with the RowsAdded event</param>
        public static void FormatRowsAdded(this CellHighlightingRuleSetCollection ruleSets, DataGridView dgv, DataGridViewRowsAddedEventArgs e)
        {
            if (dgv == null) return;
            var isDark = DBADashUser.SelectedTheme.ThemeIdentifier == ThemeType.Dark;

            if (ruleSets.Count == 0) return;
            for (var idx = e.RowIndex; idx < e.RowIndex + e.RowCount; idx += 1)
            {
                foreach (var rules in ruleSets)
                {
                    object value;
                    if (!dgv.Columns.Contains(rules.Key)) continue; // Skip if column is not in the grid - the rules for the columns after it still apply

                    if (rules.Value.EvaluateConditionAgainstDataSource)
                    {
                        var row = dgv.Rows[idx].DataBoundItem as DataRowView;

                        if (row?.DataView?.Table == null || !row.DataView.Table.Columns.Contains(rules.Value.TargetColumn)) continue;

                        value = row[rules.Value.TargetColumn];
                    }
                    else
                    {
                        if (!dgv.Columns.Contains(rules.Value.TargetColumn)) continue; // Skip if column is not in the grid
                        var targetCell = dgv.Rows[idx].Cells[rules.Value.TargetColumn];
                        value = targetCell.Value;
                    }
                    var formattedCell = dgv.Rows[idx].Cells[rules.Key];

                    rules.Value.ApplyFormatting(formattedCell, value, isDark, dgv.DefaultCellStyle);
                }
            }
        }
    }
}
