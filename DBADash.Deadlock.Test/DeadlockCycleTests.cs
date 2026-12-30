using System.Linq;
using System.Text;
using DBADash.Deadlock.Analysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.Deadlock.Test
{
    [TestClass]
    public class DeadlockCycleTests
    {
        /// <param name="waits">Which process waits for something that another has</param>
        private static string Graph(int processes, params (int Waiter, int Owner)[] waits)
        {
            var xml = new StringBuilder("<deadlock><victim-list><victimProcess id=\"p0\"/></victim-list><process-list>");
            for (var i = 0; i < processes; i++) xml.Append($"<process id=\"p{i}\" spid=\"{i + 51}\"/>");
            xml.Append("</process-list><resource-list>");
            foreach (var (waiter, owner) in waits)
            {
                xml.Append($"<keylock objectname=\"t\" id=\"l{waiter}_{owner}\"><owner-list><owner id=\"p{owner}\" mode=\"X\"/></owner-list><waiter-list><waiter id=\"p{waiter}\" mode=\"X\"/></waiter-list></keylock>");
            }
            return xml.Append("</resource-list></deadlock>").ToString();
        }

        /// <summary>Those who own what the start waits for, and lead back to it only by a longer way</summary>
        [TestMethod]
        public void Cycle_IsFoundPastDeadEnds()
        {
            var graph = DeadlockParser.Parse(Graph(5, (0, 1), (1, 2), (2, 1), (1, 3), (3, 4), (4, 0))).Single();

            CollectionAssert.AreEqual(new[] { "p0", "p1", "p3", "p4" }, DeadlockCycle.Find(graph).Select(s => s.Waiter.Id).ToList());
        }

        /// <summary>With every way through it tried, this would take longer than anyone has</summary>
        [TestMethod]
        [Timeout(30_000, CooperativeCancellation = false)]
        public void GraphWithoutACycleThroughTheVictim_DoesNotTakeForever()
        {
            const int processes = 30;
            // The victim isn't waited for, and the rest all wait for each other
            var waits = Enumerable.Range(0, processes).SelectMany(w => Enumerable.Range(1, processes - 1).Where(o => o != w).Select(o => (w, o))).ToArray();
            var graph = DeadlockParser.Parse(Graph(processes, waits)).Single();

            Assert.IsTrue(DeadlockCycle.Find(graph).Count > 1);
        }

        [TestMethod]
        public void LongCycle_IsFound()
        {
            const int processes = 5000;
            var graph = DeadlockParser.Parse(Graph(processes, Enumerable.Range(0, processes).Select(i => (i, (i + 1) % processes)).ToArray())).Single();

            Assert.HasCount(processes, DeadlockCycle.Find(graph));
        }
    }
}
