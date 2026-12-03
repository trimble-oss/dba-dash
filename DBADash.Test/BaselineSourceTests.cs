using DBADash.DailyReport;
using DBADash.PerformanceInsights;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class BaselineSourceTests
    {
        /// <summary>Monday 09:00 UTC</summary>
        private static readonly DateTime End = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);

        private static BaselineSource Before(DateTime? before, int instanceId = 0) => new(instanceId, instanceId > 0 ? "OLDSQL" : null, before);

        [TestMethod]
        public void WeeksBack_LatestBaselineWeekEndsByTheDate()
        {
            Assert.AreEqual(0, BaselineSource.Default.WeeksBack(End));
            Assert.AreEqual(0, Before(End).WeeksBack(End), "The previous weeks are all before it");
            Assert.AreEqual(0, Before(End.AddDays(-7)).WeeksBack(End), "The week before ends exactly then");
            Assert.AreEqual(1, Before(End.AddDays(-7).AddMinutes(-1)).WeeksBack(End));
            Assert.AreEqual(1, Before(End.AddDays(-14)).WeeksBack(End));
            Assert.AreEqual(2, Before(End.AddDays(-15)).WeeksBack(End));
            foreach (var days in Enumerable.Range(0, 60))
            {
                var source = Before(End.AddDays(-days).AddHours(-5));
                var latest = End.AddDays(-7 * (1 + source.WeeksBack(End)));
                Assert.IsTrue(latest <= source.BeforeUtc, $"{days} days: {latest}");
                Assert.IsTrue(source.WeeksBack(End) == 0 || latest.AddDays(7) > source.BeforeUtc, $"{days} days: no further back than it needs to be");
            }
        }

        [TestMethod]
        public void Describe_SaysWhereAndWhen()
        {
            var cutover = new DateTime(2026, 11, 14, 21, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual("previous 4 weeks", BaselineSource.Default.Describe(4, TimeZoneInfo.Utc));
            Assert.AreEqual("4 weeks before 14 Nov 2026 21:00", Before(cutover).Describe(4, TimeZoneInfo.Utc, End));
            Assert.AreEqual("previous 4 weeks on OLDSQL", Before(null, 2).Describe(4, TimeZoneInfo.Utc, End));
            Assert.AreEqual("4 weeks before 14 Nov 2026 21:00 on OLDSQL", Before(cutover, 2).Describe(4, TimeZoneInfo.Utc, End));
            // The period viewed is before the date, so it's compared with its own previous weeks
            Assert.AreEqual("previous 4 weeks on OLDSQL", Before(cutover, 2).Describe(4, TimeZoneInfo.Utc, cutover.AddDays(-1)));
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
    }
}
