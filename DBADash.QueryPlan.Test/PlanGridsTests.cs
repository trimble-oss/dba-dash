using DBADash.QueryPlan.Layout;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;

namespace DBADash.QueryPlan.Test
{
    /// <summary>The lists that the Windows app and the web app both show</summary>
    [TestClass]
    public class PlanGridsTests
    {
        [TestMethod]
        public void OperatorRowsHaveAValueForEachColumn()
        {
            var statement = TestPlans.Load("AccessHashJoin").PrimaryStatement!;
            var table = PlanOperatorGrid.NewTable();

            foreach (var (nodeId, values) in PlanOperatorGrid.Rows(statement, OperatorTimeMode.Own))
            {
                Assert.AreEqual(table.Columns.Count, values.Length);
                Assert.AreEqual(nodeId, table.Rows.Add(values)[PlanOperatorGrid.NodeId]);
            }

            Assert.AreEqual(statement.Operators.Count(), table.Rows.Count);
            CollectionAssert.IsSubsetOf(PlanOperatorGrid.EmptyColumns(statement, OperatorTimeMode.Own).ToList(), PlanOperatorGrid.Columns.Select(c => c.Name).ToList());
        }

        [TestMethod]
        public void StatementListHasARowForEachStatement()
        {
            var summaries = PlanStatementSummary.For(TestPlans.Load("Batch"));

            var table = PlanStatementGrid.Build(summaries);

            Assert.IsTrue(summaries.Count > 1);
            CollectionAssert.AreEqual(summaries.Select(s => s.Ordinal).ToList(), table.Rows.Cast<System.Data.DataRow>().Select(r => (int)r[PlanStatementGrid.Ordinal]).ToList());
            CollectionAssert.IsSubsetOf(PlanStatementGrid.Columns.Select(c => c.Name).ToList(), table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName).ToList());
        }

        [TestMethod]
        public void InsightsAndSummaryAreOfTheStatement()
        {
            var statement = TestPlans.Load("ParallelSpill").PrimaryStatement!;

            var insights = PlanGrids.Insights(statement);

            Assert.IsTrue(insights.Any(i => i.Severity == PlanWarningSeverity.Critical && i.Title?.Contains("spilled") == true));
            Assert.IsTrue(insights.Where(i => i.NodeId != null).All(i => statement.Operators.Any(o => o.NodeId == i.NodeId)));
            StringAssert.StartsWith(PlanGrids.Summarise(statement, 5), "5 operators");
        }
    }
}
