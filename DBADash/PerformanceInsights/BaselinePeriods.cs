using DBADash.DailyReport;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.PerformanceInsights
{
    /// <summary>
    /// The choices of what to compare a period to, and the arithmetic they need.  A choice is its key: "None", "Previous", "Baseline", or an
    /// offset in minutes.
    /// </summary>
    public static class BaselinePeriods
    {
        public const string None = "None";
        public const string Previous = "Previous";
        public const string Baseline = "Baseline";

        /// <summary>The weeks the median baseline is taken from</summary>
        public const int BaselineWeeks = 4;

        /// <summary>The choices, in order, as (text, key)</summary>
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
        /// <param name="timeZone">The time zone of the person looking at it</param>
        /// <param name="source">For the median baseline, where it comes from - the weeks are before its date, if it has one, or it's a day instead of the
        /// weeks.  The caller reads them from its instance</param>
        public static List<(DateTime From, DateTime To)> Windows(string key, DateTime from, DateTime to, TimeZoneInfo timeZone, BaselineSource source = null)
        {
            var windows = new List<(DateTime From, DateTime To)>();
            switch (key)
            {
                case Previous:
                    windows.Add((from - (to - from), from));
                    break;
                case Baseline:
                    // An hour's move for a clock change only lines up where the chart groups by an hour or less, as it does for up to a week
                    var shiftZone = to - from <= TimeSpan.FromDays(7) ? timeZone : TimeZoneInfo.Utc;
                    source ??= BaselineSource.Default;
                    var weeks = source.Day == null ? BaselineWeeks : 1;
                    var shifts = source.Day == null
                        ? PerformanceData.PeriodShifts(from, 0, BaselineWeeks, shiftZone, source.WeeksBack(from, to, shiftZone))
                        : PerformanceData.DayShift(from, 0, source.DaysBack(from, timeZone), shiftZone);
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

        /// <summary>The median of the values.  Used for the baseline, where it is less affected by a single unusual week than the average.</summary>
        public static double Median(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            var mid = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        }
    }
}
