using DBADash.DailyReport;
using System;
using System.Globalization;

namespace DBADash.PerformanceInsights
{
    /// <summary>
    /// Where and when a baseline comes from.  By default it's the instance's own history, the weeks just before the period viewed.  After a
    /// migration that says nothing useful - the new server has no history, and before long only its own - so it can come from another
    /// instance, from the weeks before a date, or both.  It can also be one day rather than the median of the weeks, to compare with a day that
    /// was fine.
    /// </summary>
    /// <param name="InstanceID">The instance to read the baseline from.  0: the instance viewed</param>
    /// <param name="InstanceName">Its name, for labels</param>
    /// <param name="BeforeUtc">Use the latest weeks that end by this date.  Null: the weeks just before the period viewed</param>
    /// <param name="Day">Use the same times on this day instead of the weeks - the first day of the period viewed lines up with it.  Null: the weeks</param>
    public sealed record BaselineSource(int InstanceID, string InstanceName, DateTime? BeforeUtc, DateOnly? Day = null)
    {
        /// <summary>The instance viewed, the weeks just before the period viewed</summary>
        public static readonly BaselineSource Default = new(0, null, null);

        public bool IsDefault => !IsOtherInstance && BeforeUtc == null && Day == null;

        public bool IsOtherInstance => InstanceID > 0;

        /// <summary>The instance to read the baseline from, for the instance viewed</summary>
        public int InstanceFor(int viewedInstanceID) => IsOtherInstance ? InstanceID : viewedInstanceID;

        /// <summary>
        /// How many more weeks back the baseline weeks are than the ones just before the period viewed, so the latest of them ends by
        /// <see cref="BeforeUtc"/>.  Whole weeks, which keeps the day of the week and the time of day.  0 when the period's own previous
        /// weeks are before the date anyway.
        /// </summary>
        /// <param name="timeZone">The weeks cover the same local time in this, so a clock change moves when they end</param>
        public int WeeksBack(DateTime fromUtc, DateTime toUtc, TimeZoneInfo timeZone)
        {
            if (BeforeUtc == null) return 0;
            DateTime EndOf(int week) => toUtc.AddDays(-7 * week).AddHours(PerformanceData.PeriodShift(fromUtc, week, 7 * week, timeZone ?? TimeZoneInfo.Utc));

            // A clock change moves it by an hour, so the answer is within a week of the one without
            var weeksBack = Math.Max(0, (int)Math.Ceiling((toUtc.AddDays(-7) - BeforeUtc.Value).TotalDays / 7) - 1);
            while (EndOf(weeksBack + 1) > BeforeUtc.Value) weeksBack++;
            return weeksBack;
        }

        /// <summary>How many days before the period viewed <see cref="Day"/> is, in <paramref name="timeZone"/>.  Negative for a later day</summary>
        /// <param name="fromUtc">The start of the period viewed</param>
        public int DaysBack(DateTime fromUtc, TimeZoneInfo timeZone) =>
            Day == null ? 0 : DateOnly.FromDateTime(ToLocal(fromUtc, timeZone)).DayNumber - Day.Value.DayNumber;

        /// <summary>
        /// The source for what needs weeks to say what's usual, as one day can't.  With a day picked it's the instance's previous weeks, or for
        /// another instance the weeks up to and including that day, as it may have stopped since.
        /// </summary>
        public BaselineSource ForMedian(TimeZoneInfo timeZone)
        {
            if (Day == null) return this;
            if (!IsOtherInstance) return Default;
            timeZone ??= TimeZoneInfo.Utc;
            var dayEnd = Day.Value.AddDays(1).ToDateTime(TimeOnly.MinValue);
            // Some time zones' clocks go forward at midnight
            if (timeZone.IsInvalidTime(dayEnd)) dayEnd = dayEnd.AddHours(1);
            return this with { Day = null, BeforeUtc = TimeZoneInfo.ConvertTimeToUtc(dayEnd, timeZone) };
        }

        /// <summary>What the baseline is: "median of the previous 4 weeks", or "Tue 24 Nov 2026" - see <see cref="Describe"/></summary>
        public string DescribeBaseline(int weeks, TimeZoneInfo timeZone, (DateTime FromUtc, DateTime ToUtc)? viewed = null) =>
            (Day == null ? "median of the " : string.Empty) + Describe(weeks, timeZone, viewed);

        /// <summary>
        /// The baseline weeks as they read after "in the" or "median of the": "previous 4 weeks", "4 weeks before 20 Nov 2026 21:00", "previous
        /// 4 weeks on SQL01".  Or the day: "Tue 24 Nov 2026 on SQL01".
        /// </summary>
        /// <param name="viewed">The period viewed - a date its previous weeks are all before makes no difference, so isn't named.  Null: always name it</param>
        public string Describe(int weeks, TimeZoneInfo timeZone, (DateTime FromUtc, DateTime ToUtc)? viewed = null)
        {
            var count = weeks == 1 ? "week" : $"{weeks} weeks";
            var when = Day != null ? Day.Value.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)
                : BeforeUtc == null || (viewed is { } v && WeeksBack(v.FromUtc, v.ToUtc, timeZone) == 0)
                ? $"previous {count}"
                : $"{count} before {FormatDate(BeforeUtc.Value, timeZone)}";
            return IsOtherInstance ? $"{when} on {InstanceName}" : when;
        }

        private static string FormatDate(DateTime utc, TimeZoneInfo timeZone) => ToLocal(utc, timeZone).ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture);

        private static DateTime ToLocal(DateTime utc, TimeZoneInfo timeZone) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone ?? TimeZoneInfo.Utc);
    }
}
