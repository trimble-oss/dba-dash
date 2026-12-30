using DBADash.PerformanceInsights;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>Insights on a running queries snapshot, and on one session in it</summary>
    [TestClass]
    public class RunningQueryInsightsTests
    {
        private static readonly IdleTransactionThresholds Idle = IdleTransactionThresholds.Default;

        private static DataTable Snapshot(params (int Session, int BlockedBy, int Blocking, string Command)[] sessions)
        {
            var table = new DataTable();
            foreach (var (name, type) in new (string, Type)[]
                     {
                         ("session_id", typeof(int)), ("blocking_session_id", typeof(int)), ("BlockCount", typeof(int)), ("BlockCountRecursive", typeof(int)), ("BlockWaitTimeRecursiveMs", typeof(long)), ("IsRootBlocker", typeof(bool)),
                         ("command", typeof(string)), ("status", typeof(string)), ("wait_type", typeof(string)), ("wait_time", typeof(long)), ("transaction_isolation_level", typeof(string)), ("database_name", typeof(string)),
                         ("open_transaction_count", typeof(int)), ("sleeping_session_idle_time_sec", typeof(int)), ("granted_query_memory_kb", typeof(long)), ("is_implicit_transaction", typeof(bool)),
                         ("page_type", typeof(string)), ("wait_database_id", typeof(int)), ("wait_db", typeof(string))
                     }) table.Columns.Add(name, type);
            foreach (var (session, blockedBy, blocking, command) in sessions)
            {
                var row = table.NewRow();
                row["session_id"] = session;
                row["blocking_session_id"] = blockedBy;
                row["BlockCount"] = blocking;
                row["BlockCountRecursive"] = blocking;
                row["IsRootBlocker"] = blocking > 0 && blockedBy == 0;
                row["command"] = command;
                row["status"] = blockedBy == 0 ? "running" : "suspended";
                row["transaction_isolation_level"] = "ReadCommitted";
                row["database_name"] = "Orders";
                if (blockedBy != 0) (row["wait_type"], row["wait_time"]) = ("LCK_M_S", 5000L);
                table.Rows.Add(row);
            }
            return table;
        }

        private static List<PerformanceInsightItem> ForSession(DataTable snapshot, int index, bool? rcsi = false) =>
            SessionInsights.Build(snapshot.Rows[index], SessionPeers.In(snapshot, snapshot.Rows[index]), rcsi, Idle);

        /// <summary>A link in the text that nothing is known about would do nothing</summary>
        private static void AssertLinks(IEnumerable<PerformanceInsightItem> insights)
        {
            foreach (var insight in insights)
            {
                foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(insight.Text, @"\(action:([^)]+)\)"))
                {
                    Assert.IsTrue(insight.Links.Any(l => l.Key == match.Groups[1].Value), insight.Text);
                }
            }
        }

        [TestMethod]
        public void Snapshot_BlockingLinksToTheSessionsAndFilters()
        {
            var snapshot = Snapshot((60, 0, 2, "UPDATE"), (61, 60, 0, "SELECT"), (62, 60, 0, "SELECT"));
            var insights = SnapshotInsights.Build(snapshot, Idle);

            var blocking = insights[0];
            Assert.AreEqual(InsightLevel.Critical, blocking.Level);
            Assert.AreEqual(1, snapshot.Select(blocking.Links.Single(l => l.Key == SnapshotInsights.RootBlockers).Filter).Length);
            Assert.AreEqual(2, snapshot.Select(blocking.Links.Single(l => l.Key == SnapshotInsights.BlockedQueries).Filter).Length);
            Assert.IsTrue(blocking.Links.Any(l => l.SessionID == 60));
            Assert.IsTrue(insights[^1].IsSummary);
            StringAssert.Contains(insights[^1].Text, "3 sessions captured");
            AssertLinks(insights);
        }

        [TestMethod]
        public void Snapshot_WithNothingWrongOrNothingInIt()
        {
            var fine = SnapshotInsights.Build(Snapshot((60, 0, 0, "SELECT")), Idle);
            Assert.IsTrue(fine.Single().IsSummary);
            Assert.IsTrue(SnapshotInsights.Build(Snapshot((60, 0, 0, "SELECT")), Idle, includeSummary: false).Single().IsSummary);
            StringAssert.Contains(SnapshotInsights.Build(Snapshot(), Idle).Single().Text, "No queries");
        }

        [TestMethod]
        [DataRow(0, InsightLevel.Info)]
        [DataRow(5, InsightLevel.Warning)]
        [DataRow(600, InsightLevel.Critical)]
        public void IdleTransactions_UseTheThresholds(int seconds, InsightLevel expected)
        {
            var snapshot = Snapshot((60, 0, 0, "AWAITING COMMAND"));
            var row = snapshot.Rows[0];
            (row["status"], row["open_transaction_count"], row["sleeping_session_idle_time_sec"]) = ("sleeping", 1, seconds);

            // On its own it is worth a warning whatever the time
            Assert.AreEqual(expected == InsightLevel.Info ? InsightLevel.Warning : expected, ForSession(snapshot, 0)[0].Level);
            Assert.AreEqual(expected, SnapshotInsights.Build(snapshot, Idle)[0].Level);
            Assert.AreEqual(InsightLevel.Info, SnapshotInsights.Build(snapshot, new IdleTransactionThresholds(1000, 2000))[0].Level);
        }

        [TestMethod]
        public void Session_BlockedReaderIsToldAboutRowVersioning()
        {
            var snapshot = Snapshot((60, 0, 1, "UPDATE"), (61, 60, 0, "SELECT"));
            var blocked = ForSession(snapshot, 1);

            Assert.AreEqual(60, blocked[0].Links.Single().SessionID);
            Assert.IsNotNull(blocked[1].Links.Single().Tooltip, "The footnote");
            AssertLinks(blocked);
            Assert.IsTrue(ForSession(snapshot, 0).Any(i => i.Links.Any(l => l.Tooltip != null)), "The blocker is told too");
            Assert.IsFalse(ForSession(snapshot, 1, rcsi: true).Any(i => i.Links.Any(l => l.Tooltip != null)), "It has it already");

            snapshot.Rows[1]["command"] = "UPDATE";
            Assert.IsFalse(ForSession(snapshot, 1).Any(i => i.Links.Any(l => l.Tooltip != null)), "A writer blocked by a writer");
            snapshot.Rows[0]["command"] = "SELECT";
            Assert.IsTrue(ForSession(snapshot, 1).Any(i => i.Links.Any(l => l.Tooltip != null)), "A writer blocked by a reader");
        }

        [TestMethod]
        public void Session_LargeGrantIsWorseWhenOthersWait()
        {
            var snapshot = Snapshot((60, 0, 0, "SELECT"), (61, 0, 0, "SELECT"));
            snapshot.Rows[0]["granted_query_memory_kb"] = QueryInsights.LargeMemoryGrantKB;
            Assert.AreEqual(InsightLevel.Warning, ForSession(snapshot, 0).Single().Level);

            snapshot.Rows[1]["wait_type"] = "RESOURCE_SEMAPHORE";
            Assert.AreEqual(InsightLevel.Critical, ForSession(snapshot, 0).Single().Level);
        }

        [TestMethod]
        public void Session_WithNothingWrongSaysHowItIs() => Assert.AreEqual(InsightLevel.Info, ForSession(Snapshot((60, 0, 0, "SELECT")), 0).Single().Level);
    }
}
