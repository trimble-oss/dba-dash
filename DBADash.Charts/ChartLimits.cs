using System;

namespace DBADashGUI.Charts
{
    /// <summary>
    /// What's reasonable to draw, for charts of tables that could be any size - a result set from a query, or a log file.  A
    /// report's charts are of a query written for them, so they aren't checked.
    /// </summary>
    public static class ChartLimits
    {
        /// <summary>Beyond this a chart is slow to draw, and too dense to read</summary>
        public const int MaxPoints = 20_000;

        /// <summary>For <see cref="ChartConfiguration.MaxSeries"/>: beyond this the smallest are grouped as one</summary>
        public const int MaxSeries = 100;

        /// <summary>
        /// Why a chart of this many rows would be too much to draw, or null if it's fine.  Pie charts aren't limited, as rows are
        /// grouped into slices, and the small slices into one.
        /// </summary>
        public static string Problem(int rows, ChartConfigurationBase config)
        {
            if (config is not ChartConfiguration chart) return null;
            var points = (long)rows * Math.Max(1, chart.MetricColumns?.Length ?? 1);
            return points > MaxPoints
                ? $"There are too many points to chart ({points:N0}).  The limit is {MaxPoints:N0} - filter the rows, or choose fewer metrics."
                : null;
        }
    }
}
