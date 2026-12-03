using DBADash.DailyReport;
using DBADash.PerformanceInsights;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class BaselineSourceTests
    {
        /// <summary>Monday 09:00 UTC</summary>
        private static readonly DateTime End = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Start = End.AddHours(-2);

        private static BaselineSource Before(DateTime? before, int instanceId = 0) => new(instanceId, instanceId > 0 ? "OLDSQL" : null, before);

        [TestMethod]
        public void WeeksBack_LatestBaselineWeekEndsByTheDate()
        {
            Assert.AreEqual(0, BaselineSource.Default.WeeksBack(Start, End, TimeZoneInfo.Utc));
            Assert.AreEqual(0, Before(End).WeeksBack(Start, End, TimeZoneInfo.Utc), "The previous weeks are all before it");
            Assert.AreEqual(0, Before(End.AddDays(-7)).WeeksBack(Start, End, TimeZoneInfo.Utc), "The week before ends exactly then");
            Assert.AreEqual(1, Before(End.AddDays(-7).AddMinutes(-1)).WeeksBack(Start, End, TimeZoneInfo.Utc));
            Assert.AreEqual(1, Before(End.AddDays(-14)).WeeksBack(Start, End, TimeZoneInfo.Utc));
            Assert.AreEqual(2, Before(End.AddDays(-15)).WeeksBack(Start, End, TimeZoneInfo.Utc));
            foreach (var days in Enumerable.Range(0, 60))
            {
                var source = Before(End.AddDays(-days).AddHours(-5));
                var latest = End.AddDays(-7 * (1 + source.WeeksBack(Start, End, TimeZoneInfo.Utc)));
                Assert.IsTrue(latest <= source.BeforeUtc, $"{days} days: {latest}");
                Assert.IsTrue(source.WeeksBack(Start, End, TimeZoneInfo.Utc) == 0 || latest.AddDays(7) > source.BeforeUtc, $"{days} days: no further back than it needs to be");
            }
        }

        [TestMethod]
        public void WeeksBack_AClockChangeMovesWhenTheWeekEnds()
        {
            // 08:00-10:00 in the UK the day after the clocks went forward.  The week before, that ended at 10:00 UTC rather than 09:00
            var end = new DateTime(2026, 3, 30, 9, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(1, Before(end.AddDays(-7)).WeeksBack(end.AddHours(-2), end, UK));
            Assert.AreEqual(0, Before(end.AddDays(-7).AddHours(1)).WeeksBack(end.AddHours(-2), end, UK));
            // And an hour earlier when they go back: 09:00 local was 08:00 UTC
            end = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(0, Before(end.AddDays(-7).AddHours(-1)).WeeksBack(end.AddHours(-2), end, UK));
        }

        [TestMethod]
        public void Describe_SaysWhereAndWhen()
        {
            var cutover = new DateTime(2026, 11, 14, 21, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual("previous 4 weeks", BaselineSource.Default.Describe(4, TimeZoneInfo.Utc));
            Assert.AreEqual("4 weeks before 14 Nov 2026 21:00", Before(cutover).Describe(4, TimeZoneInfo.Utc, (Start, End)));
            Assert.AreEqual("previous 4 weeks on OLDSQL", Before(null, 2).Describe(4, TimeZoneInfo.Utc, (Start, End)));
            Assert.AreEqual("4 weeks before 14 Nov 2026 21:00 on OLDSQL", Before(cutover, 2).Describe(4, TimeZoneInfo.Utc, (Start, End)));
            // The period viewed is before the date, so it's compared with its own previous weeks
            Assert.AreEqual("previous 4 weeks on OLDSQL", Before(cutover, 2).Describe(4, TimeZoneInfo.Utc, (cutover.AddDays(-2), cutover.AddDays(-1))));
        }

        [TestMethod]
        public void PeriodShifts_WeeksBack_KeepsTheLocalTime()
        {
            var uk = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "GMT Standard Time" : "Europe/London");
            Assert.AreEqual(-336, PerformanceData.PeriodShifts(End, 2, 4, TimeZoneInfo.Utc, 2)[4], "Without clock changes, two weeks");
            // 8 weeks before 30 Nov is 5 Oct, in BST: 07:00 local is 06:00 UTC, so an hour more than 4 weeks back from the usual 4th week
            var shifts = PerformanceData.PeriodShifts(End, 2, 4, uk, 4);
            Assert.AreEqual(-4 * 168 - 1, shifts[4]);
            // 5 weeks before is 26 Oct, the day after the clocks went back
            Assert.AreEqual(-4 * 168, shifts[1]);
        }

        private static BaselineSource OnDay(int month, int day, int instanceId = 0) => new(instanceId, instanceId > 0 ? "OLDSQL" : null, null, new DateOnly(2026, month, day));

        private static TimeZoneInfo UK => TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "GMT Standard Time" : "Europe/London");

        [TestMethod]
        public void Day_LinesUpWithTheFirstLocalDayOfThePeriod()
        {
            Assert.AreEqual(0, BaselineSource.Default.DaysBack(End, TimeZoneInfo.Utc));
            Assert.AreEqual(6, OnDay(11, 24).DaysBack(End, TimeZoneInfo.Utc));
            Assert.AreEqual(-1, OnDay(12, 1).DaysBack(End, TimeZoneInfo.Utc), "A later day");
            // 23:30 UTC on 30 June is already 1 July in the UK
            Assert.AreEqual(1, OnDay(6, 30).DaysBack(new DateTime(2026, 6, 30, 23, 30, 0, DateTimeKind.Utc), UK));
        }

        [TestMethod]
        public void DayShift_ReadsTheSameLocalHoursOnTheDay()
        {
            // Period 1 is a week before the window, moved by the shift
            DateTime Start(int daysBack, TimeZoneInfo tz) => End.AddHours(-2).AddDays(-7).AddHours(PerformanceData.DayShift(End, 2, daysBack, tz).GetValueOrDefault(1));

            Assert.AreEqual(0, PerformanceData.DayShift(End, 2, 7, UK).Count);
            Assert.AreEqual(new DateTime(2026, 11, 29, 7, 0, 0), Start(1, UK));
            Assert.AreEqual(new DateTime(2026, 11, 30, 7, 0, 0), Start(0, UK), "The same day - on another server");
            Assert.AreEqual(new DateTime(2026, 10, 20, 6, 0, 0), Start(41, UK), "07:00 local is 06:00 UTC before the clocks went back");
        }

        [TestMethod]
        public void Day_IsDescribedAsTheDayAndNotAMedian()
        {
            Assert.IsFalse(OnDay(11, 24).IsDefault);
            Assert.AreEqual("Tue 24 Nov 2026", OnDay(11, 24).DescribeBaseline(4, TimeZoneInfo.Utc, (Start, End)));
            Assert.AreEqual("Tue 24 Nov 2026 on OLDSQL", OnDay(11, 24, 2).DescribeBaseline(4, TimeZoneInfo.Utc, (Start, End)));
            Assert.AreEqual("median of the previous 4 weeks", BaselineSource.Default.DescribeBaseline(4, TimeZoneInfo.Utc, (Start, End)));
        }

        [TestMethod]
        public void ForMedian_OneDay_UsesTheWeeksInstead()
        {
            var before = Before(End, 2);
            Assert.AreSame(before, before.ForMedian(UK));
            Assert.AreEqual(BaselineSource.Default, OnDay(11, 24).ForMedian(UK));
            // Up to the end of the day, in local time
            Assert.AreEqual(new BaselineSource(2, "OLDSQL", new DateTime(2026, 6, 30, 23, 0, 0)), OnDay(6, 30, 2).ForMedian(UK));
        }
    }
}
