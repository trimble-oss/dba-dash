using System;
using System.Globalization;

namespace DBADash.PerformanceInsights
{
    /// <summary>
    /// Where and when a baseline comes from.  By default it's the instance's own history, the weeks just before the period viewed.  After a
    /// migration that says nothing useful - the new server has no history, and before long only its own - so it can come from another
    /// instance, from the weeks before a date, or both.
    /// </summary>
    /// <param name="InstanceID">The instance to read the baseline from.  0: the instance viewed</param>
    /// <param name="InstanceName">Its name, for labels</param>
    /// <param name="BeforeUtc">Use the latest weeks that end by this date.  Null: the weeks just before the period viewed</param>
    public sealed record BaselineSource(int InstanceID, string InstanceName, DateTime? BeforeUtc)
    {
        /// <summary>The instance viewed, the weeks just before the period viewed</summary>
        public static readonly BaselineSource Default = new(0, null, null);

        public bool IsDefault => !IsOtherInstance && BeforeUtc == null;

        public bool IsOtherInstance => InstanceID > 0;

        /// <summary>The instance to read the baseline from, for the instance viewed</summary>
        public int InstanceFor(int viewedInstanceID) => IsOtherInstance ? InstanceID : viewedInstanceID;

        /// <summary>
        /// How many more weeks back the baseline weeks are than the ones just before the period viewed, so the latest of them ends by
        /// <see cref="BeforeUtc"/>.  Whole weeks, which keeps the day of the week and the time of day.  0 when the period's own previous
        /// weeks are before the date anyway.
        /// </summary>
        /// <param name="endUtc">The end of the period viewed</param>
        public int WeeksBack(DateTime endUtc)
        {
            if (BeforeUtc == null) return 0;
            var latestBaselineEnd = endUtc.AddDays(-7);
            return latestBaselineEnd <= BeforeUtc.Value ? 0 : (int)Math.Ceiling((latestBaselineEnd - BeforeUtc.Value).TotalDays / 7);
        }

        /// <summary>
        /// The baseline weeks as they read after "in the" or "median of the": "previous 4 weeks", "4 weeks before 20 Nov 2026 21:00", "previous
        /// 4 weeks on SQL01".
        /// </summary>
        /// <param name="endUtc">The end of the period viewed - a date its previous weeks are all before makes no difference, so isn't named.  Null: always name it</param>
        public string Describe(int weeks, TimeZoneInfo timeZone, DateTime? endUtc = null)
        {
            var count = weeks == 1 ? "week" : $"{weeks} weeks";
            var when = BeforeUtc == null || (endUtc != null && WeeksBack(endUtc.Value) == 0)
                ? $"previous {count}"
                : $"{count} before {FormatDate(BeforeUtc.Value, timeZone)}";
            return IsOtherInstance ? $"{when} on {InstanceName}" : when;
        }

        private static string FormatDate(DateTime utc, TimeZoneInfo timeZone) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone ?? TimeZoneInfo.Utc)
                .ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture);
    }
}
