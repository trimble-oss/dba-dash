using DBADash.PerformanceInsights;
using System;
using System.Collections.Generic;

namespace DBADashGUI.Charts
{
    /// <summary>
    /// The Baseline choices shared by the Metrics and Object Execution charts - see <see cref="BaselinePeriods"/> - in the app's time zone.
    /// A choice is stored as its key, so a saved view keeps working.
    /// </summary>
    public static class ComparePeriods
    {
        public const string None = BaselinePeriods.None;
        public const string Previous = BaselinePeriods.Previous;
        public const string Baseline = BaselinePeriods.Baseline;
        public const string Custom = "Custom";

        /// <summary>The weeks the median baseline is taken from</summary>
        public const int BaselineWeeks = BaselinePeriods.BaselineWeeks;

        /// <summary>The menu items, in order, as (menu text, key).  Custom is not here as it needs a date picker, which only Object Execution offers.</summary>
        public static (string Text, string Key)[] Options => BaselinePeriods.Options;

        /// <inheritdoc cref="BaselinePeriods.Windows"/>
        public static List<(DateTime From, DateTime To)> Windows(string key, DateTime from, DateTime to, BaselineSource source = null) =>
            BaselinePeriods.Windows(key, from, to, DateHelper.AppTimeZone, source);

        /// <summary>
        /// The UTC offset for a period's time of day and day of week filters.  The baseline's includes the time between the two periods, so it keeps
        /// the hours that line up with the ones the filters keep in the period viewed - whatever day it's on, and across a clock change.
        /// </summary>
        /// <param name="key">What the period viewed is compared to</param>
        /// <param name="from">The start of the period viewed</param>
        /// <param name="compareFrom">The start of the period compared to</param>
        public static int FilterUtcOffset(string key, DateTime from, DateTime compareFrom) =>
            DateHelper.UtcOffset + (key == Baseline ? (int)Math.Round((from - compareFrom).TotalMinutes) : 0);

        /// <inheritdoc cref="BaselinePeriods.Median"/>
        public static double Median(List<double> values) => BaselinePeriods.Median(values);
    }
}
