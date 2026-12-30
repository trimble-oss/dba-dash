using DBADash.PerformanceInsights;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class SessionDetailsTests
    {
        private static DataTable Sessions(params (int Session, int BlockedBy, string Hierarchy)[] sessions)
        {
            var table = new DataTable();
            foreach (var name in new[] { "session_id", "blocking_session_id", "InstanceID", "has_plan" }) table.Columns.Add(name, typeof(int));
            foreach (var name in new[] { "BlockingHierarchy", "wait_type", "wait_db", "something_new", "Kill" }) table.Columns.Add(name, typeof(string));
            table.Columns.Add("start_time_utc", typeof(DateTime));
            foreach (var (session, blockedBy, hierarchy) in sessions) table.Rows.Add(session, blockedBy, 1, 1, hierarchy, "LCK_M_S", null, "new", "Kill", new DateTime(2026, 1, 2));
            return table;
        }

        [TestMethod]
        public void Sections_HaveEveryColumnWithAValue()
        {
            var sections = SessionDetails.GetSections(Sessions((60, 53, "53")).Rows[0], ["Kill"]);
            CollectionAssert.AreEqual(new[] { "Blocking", "Waits", "Session / Client", "Other" }, sections.Select(s => s.Title).ToArray());
            CollectionAssert.AreEqual(new[] { "wait_type" }, sections[1].Details.Select(d => d.Column).ToArray(), "wait_db is empty");
            CollectionAssert.AreEqual(new[] { "Session Id", "Start Time" }, sections[2].Details.Select(d => d.Name).ToArray(), "By either app's name for a date");
            CollectionAssert.AreEqual(new[] { "something_new" }, sections[3].Details.Select(d => d.Column).ToArray(), "What isn't known about is still shown");
        }

        [TestMethod]
        public void Filters_FindTheSessionsOnEitherSide()
        {
            // 5 blocks 53, which blocks 60, which blocks 72.  153 blocks 160
            var table = Sessions((5, 0, ""), (53, 5, "5"), (60, 53, "5 \\ 53"), (72, 60, "5 \\ 53 \\ 60"), (153, 0, ""), (160, 153, "153"));
            int[] Find(string filter) => table.Select(filter).Select(r => (int)r["session_id"]).ToArray();
            CollectionAssert.AreEqual(new[] { 60, 72 }, Find(SessionDetails.BlockedByFilter(53)));
            CollectionAssert.AreEqual(new[] { 53, 60, 72 }, Find(SessionDetails.BlockedByFilter(5)));
            CollectionAssert.AreEqual(new[] { 5, 53, 60 }, Find(SessionDetails.BlockingChainFilter(60, "5 \\ 53")));
            CollectionAssert.AreEqual(new[] { 5 }, Find(SessionDetails.BlockingChainFilter(5, null)));
        }

        [TestMethod]
        public void DecipherScript_HasTheWaitResource()
        {
            var script = SqlStrings.GetDecipherWaitResource("KEY: 5:1 (it's)", "A*/B");
            StringAssert.Contains(script, "@WaitResource='KEY: 5:1 (it''s)'");
            StringAssert.Contains(script, "(A+/B)");
        }
    }
}
