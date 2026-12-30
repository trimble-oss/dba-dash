using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Linq;

namespace DBADash.Deadlock.Test
{
    /// <summary>The lists that the Windows app and the web app both show</summary>
    [TestClass]
    public class DeadlockGridsTests
    {
        [TestMethod]
        public void EachRowCanBeFoundInTheGraph()
        {
            var graph = DeadlockParser.Parse(TestGraphs.Load("SharedLockDeadlock"))[0];

            var processes = DeadlockGrids.Processes(graph);
            var resources = DeadlockGrids.Resources(graph);

            Assert.AreEqual(graph.Processes.Count, processes.Rows.Count);
            foreach (DataRow row in processes.Rows)
            {
                var process = graph.Processes[(int)row[DeadlockGrids.ProcessIndexColumn]];
                Assert.AreEqual(process.Spid, row["SPID"]);
                Assert.AreEqual(process.IsVictim, row["Victim"]);
            }
            Assert.AreEqual(graph.Resources.Count, resources.Rows.Count);
            CollectionAssert.AreEquivalent(Enumerable.Range(0, graph.Resources.Count).ToList(), resources.Rows.Cast<DataRow>().Select(r => (int)r[DeadlockGrids.ResourceIndexColumn]).ToList());
        }
    }
}
