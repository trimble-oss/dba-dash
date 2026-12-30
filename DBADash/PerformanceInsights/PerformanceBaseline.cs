using DBADash.DailyReport;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashSharedGUI;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;

namespace DBADash.PerformanceInsights
{
    /// <summary>What a chart's baseline line is of</summary>
    /// <param name="Value">The figure for an hour, in the chart's units.  Null if there isn't one</param>
    /// <param name="Color">Null for grey</param>
    public sealed record BaselineMeasure(Func<PerformanceHour, double?> Value, Color? Color = null)
    {
        public static readonly BaselineMeasure CPU = new(h => h.CPUSamples > 0 ? h.AvgCPU : null);
        public static readonly BaselineMeasure Waits = Of("Waits");
        public static readonly BaselineMeasure LockWaits = Of("LockWaits");
        /// <summary>A lighter shade of the MB/sec line, the first of the IO chart, so the two read as a pair</summary>
        public static readonly BaselineMeasure MBsec = Of("MBsec") with { Color = Lighter(ChartSeriesPalette.ColourAt(0), 0.45) };

        private static BaselineMeasure Of(string metric) => new(h => PerformanceAnalyzer.HourlyValue(metric, h, 0));

        private static Color Lighter(Color color, double amount)
        {
            int Channel(int value) => (int)Math.Round(value + (255 - value) * amount);
            return System.Drawing.Color.FromArgb(Channel(color.R), Channel(color.G), Channel(color.B));
        }
    }

    /// <summary>The dashed baseline lines on the charts of the Performance tab</summary>
    public static class PerformanceBaseline
    {
        /// <summary>
        /// A dashed "baseline" line for a chart: for each hour of the date range, the median of the measure for that hour in the
        /// baseline weeks, or its value on the day picked.  Drawn flat across each hour, as the figure is for the hour.  Null when there's no baseline to draw.
        /// </summary>
        /// <param name="data">The hours of the window and its baseline</param>
        public static ChartOverlayData GetOverlay(PerformanceData data, int instanceID, InsightWindow window, BaselineSource source, TimeZoneInfo zone, BaselineMeasure measure)
        {
            var instance = data?.Instances.FirstOrDefault(i => i.InstanceID == instanceID);
            if (instance == null || data.BaselineWeeks == 0) return null;
            var counted = instance.Hours.Where(h => data.IsIncluded(h.Period, h.HourOffset)).ToList();
            // Too little history to call anything a baseline - as the insight cards
            if (source.Day == null && counted.Where(h => h.Period > 0).Select(h => h.Period).Distinct().Count() < PerformanceInsightBuilder.MinBaselineWeeks) return null;
            var baseline = PerformanceAnalyzer.BaselineByHour(counted, data.BaselineWeeks, measure.Value);
            if (baseline.Count == 0) return null;

            var table = new DataTable();
            table.Columns.Add("Time", typeof(DateTime));
            table.Columns.Add("Baseline", typeof(double));
            foreach (var (hour, v) in baseline)
            {
                if (!data.IsIncluded(0, hour)) continue;
                var start = data.WindowStartUtc.AddHours(hour);
                var end = start.AddHours(1);
                // Only the part of the hour the chart shows
                if (start < window.FromUtc) start = window.FromUtc;
                if (end > window.ToUtc) end = window.ToUtc;
                if (end <= start) continue;
                table.Rows.Add(Local(start), v);
                table.Rows.Add(Local(end), v);
            }
            if (table.Rows.Count == 0) return null;

            return new ChartOverlayData(new ChartOverlay
            {
                XColumn = "Time",
                MetricColumns = new[] { "Baseline" },
                ChartType = ChartTypes.Line,
                LineSmoothness = 0,
                GeometrySize = 0,
                IsSteps = true,
                SeriesNames = new Dictionary<string, string> { { "Baseline", $"Baseline ({source.DescribeBaseline(data.BaselineWeeks, zone, (window.StartUtc, window.EndUtc))})" } },
                SeriesStyles = new Dictionary<string, ChartSeriesStyle>
                {
                    { "Baseline", ChartSeriesStyle.FromColor(measure.Color ?? DashColors.Gray4) with { StrokeThickness = 2, Dashed = true } }
                }
            }, table);

            DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        }

        /// <summary>The charts, with a baseline line on those that have something to compare and data to compare it to</summary>
        public static IReadOnlyList<ReportChart> AddTo(IReadOnlyList<ReportChart> charts, PerformanceData data, int instanceID, InsightWindow window, BaselineSource source, TimeZoneInfo zone) =>
            charts.Select(chart => chart.Baseline != null && chart.HasData && GetOverlay(data, instanceID, window, source, zone, chart.Baseline) is { } line
                ? chart with { Overlays = [.. chart.Overlays ?? [], line] }
                : chart).ToList();
    }
}
