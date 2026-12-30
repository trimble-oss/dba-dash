using DBADash.Reports;
using DBADashGUI.Charts;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// How a report's definition lays out its results, without the parts only the definition's own classes know - what the service emails, and
    /// what the web app shows.  A new object each time, so using it changes nothing in a report that's shared.
    /// </summary>
    public static class ReportLayouts
    {
        public static ReportLayout GetLayout(CustomReport report) => new()
        {
            Description = report.Description,
            AppliesTo = (int)report.AppliesTo,
            VisibleTags = report.VisibleTags ?? new List<ReportTag>(),
            IncludeConnectionIDs = report.IncludeConnectionIDs ?? new List<string>(),
            ExcludeConnectionIDs = report.ExcludeConnectionIDs ?? new List<string>(),
            ChartColumns = report.ChartLayoutColumns,
            ChartRows = report.ChartLayoutRows,
            ShowTables = report.TableVisible,
            ShowInsights = report.ShowInsights,
            Charts = report.Charts?.Where(c => c.Config != null).Select(GetLayout).ToList() ?? new List<ReportChartLayout>(),
            Results = report.CustomReportResults?.ToDictionary(r => r.Key, r => new ReportResultLayout
            {
                Name = r.Value.ResultName,
                ShowWithAllResults = r.Value.ShowWithAllResults,
                Columns = r.Value.Columns.ToDictionary(c => c.Key, c => GetLayout(c.Value))
            }) ?? new Dictionary<int, ReportResultLayout>()
        };

        private static ReportChartLayout GetLayout(CustomReportChart chart) => new()
        {
            Title = chart.Config.ChartTitle ?? chart.Title,
            TableIndex = chart.TableIndex,
            Cartesian = chart.Config as ChartConfiguration,
            Pie = chart.Config as PieChartConfiguration,
            Overlays = chart.Overlays?.Select(o => new ReportChartOverlayLayout { TableIndex = o.TableIndex, Overlay = o.Overlay }).ToList(),
            BindXAxisToDateRange = chart.BindXAxisToDateRange,
            HideWhenParameterSet = chart.HideWhenParameterSet
        };

        private static ReportColumnLayout GetLayout(ColumnMetadata column) => new()
        {
            Alias = column.Alias,
            FormatString = column.FormatString,
            NullValue = column.NullValue,
            BooleanTrueValue = column.BooleanTrueValue,
            BooleanFalseValue = column.BooleanFalseValue,
            ConvertToLocalTimeZone = column.ConvertToLocalTimeZone,
            Visible = column.Visible,
            DisplayIndex = column.DisplayIndex,
            IsLink = column.Link != null,
            DataBar = column.DataBar?.Clone(),
            Highlighting = column.Highlighting is not { HasRules: true } highlighting ? null : new ReportHighlighting
            {
                TargetColumn = highlighting.TargetColumn,
                IsStatusColumn = highlighting.IsStatusColumn,
                Rules = highlighting.Rules.Select(GetRule).ToList()
            }
        };

        private static ReportHighlightingRule GetRule(CellHighlightingRule rule) => new()
        {
            ConditionType = rule.ConditionType,
            Value1 = rule.Value1,
            Value2 = rule.Value2,
            CaseSensitive = rule.CaseSensitive,
            BackColor = rule.BackColor,
            ForeColor = rule.ForeColor,
            Bold = IsBold(rule.Font) ?? rule.RelativeFontStyle?.HasFlag(ReportFontStyle.Bold) ?? false,
            Status = (int?)rule.Status,
            Culture = System.Globalization.CultureInfo.CurrentCulture.Name
        };

        /// <summary>If a font's description - "Segoe UI, 9pt, style=Bold" - is of a bold font.  Null if there isn't one</summary>
        private static bool? IsBold(string font)
        {
            if (string.IsNullOrWhiteSpace(font)) return null;
            var style = font.IndexOf("style=", StringComparison.OrdinalIgnoreCase);
            return style >= 0 && font[style..].Contains(nameof(ReportFontStyle.Bold), StringComparison.OrdinalIgnoreCase);
        }
    }
}
