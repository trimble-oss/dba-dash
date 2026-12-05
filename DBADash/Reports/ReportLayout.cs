using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>
    /// How the app shows a report's results: names, columns, formats, highlighting and data bars.  The reports are defined in the GUI, so it
    /// saves this with a scheduled report (dbo.DailyReport.ReportLayout) for the service to lay out the email the same way.  Parts of a result
    /// that aren't in it - a column added to the procedure since - are shown with their defaults.
    /// </summary>
    public class ReportLayout
    {
        public string Description { get; set; }

        /// <summary>The instances the report applies to - see <see cref="ReportVisibilityRules"/></summary>
        public int AppliesTo { get; set; } = AllInstanceTypes;
        public List<ReportTag> VisibleTags { get; set; } = new();
        public List<string> IncludeConnectionIDs { get; set; } = new();
        public List<string> ExcludeConnectionIDs { get; set; } = new();

        /// <summary>By the result set's position</summary>
        public Dictionary<int, ReportResultLayout> Results { get; set; } = new();

        public List<ReportChartLayout> Charts { get; set; } = new();
        /// <summary>How the charts are laid out.  0 = automatic</summary>
        public int ChartColumns { get; set; }
        public int ChartRows { get; set; }
        /// <summary>False for a report that only shows its charts</summary>
        public bool ShowTables { get; set; } = true;
        /// <summary>Result sets of just InsightSeverity and Insight are shown as notes rather than tables, as the app shows them as cards</summary>
        public bool ShowInsights { get; set; }

        public const int AllInstanceTypes = 7;

        /// <summary>The layout with the columns and tables as they were on screen when the report was scheduled</summary>
        public ReportLayout ApplyView(ReportView view)
        {
            if (view == null) return this;
            if (view.ShowTables.HasValue) ShowTables = view.ShowTables.Value;
            foreach (var (resultID, columns) in view.Columns ?? new Dictionary<int, List<ReportColumnView>>())
            {
                if (!Results.TryGetValue(resultID, out var result)) Results[resultID] = result = new ReportResultLayout();
                result.Columns ??= new Dictionary<string, ReportColumnLayout>();
                foreach (var column in columns)
                {
                    if (!result.Columns.TryGetValue(column.Name, out var layout)) result.Columns[column.Name] = layout = new ReportColumnLayout();
                    layout.Visible = column.Visible;
                    layout.DisplayIndex = column.DisplayIndex;
                }
            }
            return this;
        }

        [JsonIgnore]
        public bool HasVisibilityRules => (AppliesTo & AllInstanceTypes) != AllInstanceTypes || VisibleTags?.Count > 0 || IncludeConnectionIDs?.Count > 0 || ExcludeConnectionIDs?.Count > 0;

        public string ToJson() => JsonConvert.SerializeObject(this, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

        /// <summary>The layout in the JSON, or the defaults when there isn't one</summary>
        public static ReportLayout FromJson(string json) =>
            string.IsNullOrWhiteSpace(json) ? new ReportLayout() : JsonConvert.DeserializeObject<ReportLayout>(json) ?? new ReportLayout();
    }

    /// <summary>A chart of one of the report's results</summary>
    public class ReportChartLayout
    {
        public string Title { get; set; }
        public int TableIndex { get; set; }
        /// <summary>Either this or <see cref="Pie"/></summary>
        public ChartConfiguration Cartesian { get; set; }
        public PieChartConfiguration Pie { get; set; }
        public List<ReportChartOverlayLayout> Overlays { get; set; }
        /// <summary>Draw the chart over the report's period rather than the range of its data</summary>
        public bool BindXAxisToDateRange { get; set; }
        /// <summary>Leave the chart out when the report runs with this parameter set</summary>
        public string HideWhenParameterSet { get; set; }
    }

    public class ReportChartOverlayLayout
    {
        public int TableIndex { get; set; }
        public ChartOverlay Overlay { get; set; }
    }

    /// <summary>
    /// How a report looked on screen when it was scheduled, which may not have been saved with the report.  Kept with the schedule rather than in its
    /// <see cref="ReportLayout"/>, which is replaced when the report changes.
    /// </summary>
    public class ReportView
    {
        public bool? ShowTables { get; set; }
        /// <summary>By the result set's position</summary>
        public Dictionary<int, List<ReportColumnView>> Columns { get; set; } = new();
    }

    public record ReportColumnView(string Name, bool Visible, int DisplayIndex);

    public class ReportResultLayout
    {
        public string Name { get; set; }
        /// <summary>False for a result set that's only there to feed a chart</summary>
        public bool ShowWithAllResults { get; set; } = true;
        public Dictionary<string, ReportColumnLayout> Columns { get; set; } = new();
    }

    public class ReportColumnLayout
    {
        public string Alias { get; set; }
        public string FormatString { get; set; }
        public string NullValue { get; set; }
        public string BooleanTrueValue { get; set; }
        public string BooleanFalseValue { get; set; }
        public bool? ConvertToLocalTimeZone { get; set; }
        public bool Visible { get; set; } = true;
        public int DisplayIndex { get; set; } = -1;
        /// <summary>The app makes the cells links</summary>
        public bool IsLink { get; set; }
        public DataBarSettings DataBar { get; set; }
        public ReportHighlighting Highlighting { get; set; }
    }

    /// <summary>A column's highlighting rules - the first one that's met applies</summary>
    public class ReportHighlighting
    {
        /// <summary>The column the rules are checked against</summary>
        public string TargetColumn { get; set; }
        /// <summary>The target column is a status (<see cref="ReportStatusColors"/>) and there are no rules</summary>
        public bool IsStatusColumn { get; set; }
        public List<ReportHighlightingRule> Rules { get; set; } = new();

        /// <summary>The style for a cell, or null for the default</summary>
        public ReportCellStyle GetStyle(object value)
        {
            if (IsStatusColumn)
            {
                return ReportStatusColors.Get(int.TryParse(Convert.ToString(value), out var status) ? status : ReportStatusColors.NotApplicable);
            }
            return Rules?.FirstOrDefault(r => r.IsMet(value))?.GetStyle();
        }
    }

    public class ReportHighlightingRule : HighlightingCondition
    {
        public Color BackColor { get; set; }
        public Color ForeColor { get; set; }
        public bool Bold { get; set; }
        public int? Status { get; set; }

        private string culture;

        /// <summary>The culture of the app the rule was saved from: a number or date in its values is read as the app reads it, whatever the service's culture</summary>
        public string Culture
        {
            get => culture;
            set
            {
                culture = value;
                ResetParsedValues();
            }
        }

        protected override CultureInfo ValueCulture
        {
            get
            {
                if (string.IsNullOrEmpty(culture)) return CultureInfo.CurrentCulture;
                try
                {
                    return CultureInfo.GetCultureInfo(culture);
                }
                catch (CultureNotFoundException)
                {
                    return CultureInfo.CurrentCulture;
                }
            }
        }

        public ReportCellStyle GetStyle()
        {
            var style = Status.HasValue ? ReportStatusColors.Get(Status.Value) : new ReportCellStyle(BackColor, ForeColor, false);
            return style with { Bold = Bold };
        }
    }

    public record ReportCellStyle(Color BackColor, Color ForeColor, bool Bold);

    /// <summary>The colours of the GUI's DBADashStatusEnum in its default theme.  Emails are always light, whatever theme the sender uses</summary>
    public static class ReportStatusColors
    {
        public const int NotApplicable = 3;

        public static ReportCellStyle Get(int status) => status switch
        {
            1 => Style(DashColors.Fail),
            2 => Style(DashColors.Warning),
            4 => Style(DashColors.Success),
            5 => Style(DashColors.BlueLight),
            6 => Style(DashColors.YellowPale),
            7 => Style(DashColors.Information),
            8 => Style(DashColors.Gray3),
            _ => new ReportCellStyle(DashColors.NotApplicable, DashColors.TrimbleBlueDark, false)
        };

        private static ReportCellStyle Style(Color backColor) => new(backColor, backColor.ContrastColor(), false);
    }
}
