using DBADash.DailyReport;
using DBADash.PerformanceInsights;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADashGUI.Charts
{
    /// <summary>
    /// The Baseline choices shared by the Metrics and Object Execution charts, and the arithmetic they both need.
    /// A choice is stored as its key, so a saved view keeps working: "None", "Previous", "Baseline", or an offset in minutes.
    /// </summary>
    public static class ComparePeriods
    {
        public const string None = "None";
        public const string Previous = "Previous";
        public const string Baseline = "Baseline";
        public const string Custom = "Custom";

        /// <summary>The weeks the median baseline is taken from</summary>
        public const int BaselineWeeks = 4;

        /// <summary>The menu items, in order, as (menu text, key).  Custom is not here as it needs a date picker, which only Object Execution offers.</summary>
        public static readonly (string Text, string Key)[] Options =
        {
            ("None", None),
            ("Previous period", Previous),
            ("24 hours earlier", "1440"),
            ("7 days earlier", "10080"),
            ("4 weeks earlier", "40320"),
            ("Median of last 4 weeks (same time)", Baseline),
        };

        /// <summary>
        /// The periods compared to, as (from, to) in UTC, for the period from <paramref name="from"/> to <paramref name="to"/>.
        /// Empty for None, or for an unrecognised key.  The median baseline is one period per week, at the same local time.
        /// </summary>
        /// <param name="source">For the median baseline, where it comes from - the weeks are before its date, if it has one, or it's a day instead of the
        /// weeks.  The caller reads them from its instance</param>
        public static List<(DateTime From, DateTime To)> Windows(string key, DateTime from, DateTime to, BaselineSource source = null)
        {
            var windows = new List<(DateTime From, DateTime To)>();
            switch (key)
            {
                case Previous:
                    windows.Add((from - (to - from), from));
                    break;
                case Baseline:
                    // An hour's move for a clock change only lines up where the chart groups by an hour or less, as it does for up to a week
                    var timeZone = to - from <= TimeSpan.FromDays(7) ? DateHelper.AppTimeZone : TimeZoneInfo.Utc;
                    source ??= BaselineSource.Default;
                    var weeks = source.Day == null ? BaselineWeeks : 1;
                    var shifts = source.Day == null
                        ? PerformanceData.PeriodShifts(from, 0, BaselineWeeks, timeZone, source.WeeksBack(from, to, timeZone))
                        : PerformanceData.DayShift(from, 0, source.DaysBack(from, DateHelper.AppTimeZone), timeZone);
                    for (var week = 1; week <= weeks; week++)
                    {
                        var start = from.AddDays(-7 * week).AddHours(shifts.GetValueOrDefault(week));
                        windows.Add((start, start + (to - from)));
                    }
                    break;
                default:
                    if (int.TryParse(key, out var offsetMins) && offsetMins > 0)
                    {
                        windows.Add((from.AddMinutes(-offsetMins), to.AddMinutes(-offsetMins)));
                    }
                    break;
            }
            return windows;
        }

        /// <summary>
        /// The UTC offset for a period's time of day and day of week filters.  The baseline's includes the time between the two periods, so it keeps
        /// the hours that line up with the ones the filters keep in the period viewed - whatever day it's on, and across a clock change.
        /// </summary>
        /// <param name="key">What the period viewed is compared to</param>
        /// <param name="from">The start of the period viewed</param>
        /// <param name="compareFrom">The start of the period compared to</param>
        public static int FilterUtcOffset(string key, DateTime from, DateTime compareFrom) =>
            DateHelper.UtcOffset + (key == Baseline ? (int)Math.Round((from - compareFrom).TotalMinutes) : 0);

        /// <summary>The median of the values.  Used for the baseline, where it is less affected by a single unusual week than the average.</summary>
        public static double Median(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            var mid = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        }
    }
}
