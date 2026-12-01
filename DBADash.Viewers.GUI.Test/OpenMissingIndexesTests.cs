using DBADash.QueryPlan;
using DBADashGUI.QueryPlans;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>A plan opened from a link that is about its missing index opens on the Missing Indexes tab, not the plan.</summary>
    [TestClass]
    public class OpenMissingIndexesTests
    {
        private static string Statement(int id, double cost, string missingIndexes = "") => $"""
            <StmtSimple StatementId="{id}" StatementText="SELECT {id}" StatementType="SELECT" StatementSubTreeCost="{cost}">
              <QueryPlan CompileCPU="1">
                {missingIndexes}
                <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="10" AvgRowSize="10" EstimatedTotalSubtreeCost="{cost}">
                  <OutputList /><IndexScan Ordered="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" IndexKind="Clustered" /></IndexScan>
                </RelOp>
              </QueryPlan>
            </StmtSimple>
            """;

        private static string MissingIndex(int impact) => $"""
            <MissingIndexes><MissingIndexGroup Impact="{impact}"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
              <ColumnGroup Usage="EQUALITY"><Column Name="[CustomerID]" ColumnId="2" /></ColumnGroup>
            </MissingIndex></MissingIndexGroup></MissingIndexes>
            """;

        private static string Plan(params string[] statements) =>
            """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2"><BatchSequence><Batch><Statements>""" +
            string.Concat(statements) + "</Statements></Batch></BatchSequence></ShowPlanXML>";

        /// <summary>The plan shown in a window off screen, with <paramref name="before"/> called before it is and then <paramref name="after"/>.</summary>
        private static (string Tab, string Statement) Open(string xml, bool before = false, bool after = false)
        {
            using var form = new Form { Width = 1000, Height = 600, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -3000 };
            var viewer = new QueryPlanViewerControl(PlanParser.Parse(xml), xml) { Dock = DockStyle.Fill };
            if (before) viewer.OpenMissingIndexes();
            form.Controls.Add(viewer);
            form.Show();
            Pump();

            if (after)
            {
                viewer.OpenMissingIndexes();
                Pump();
            }

            var tabs = (TabControl)viewer.GetType().GetField("_tabs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(viewer)!;
            return (tabs.SelectedTab!.Text, viewer.CurrentStatement.StatementText!);
        }

        private static void Pump()
        {
            for (var i = 0; i < 20; i++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        [STATestMethod]
        public void OpensOnTheTab_AskedForBeforeItIsShown_OrOnceItIsOpen()
        {
            var xml = Plan(Statement(1, 5, MissingIndex(80)));

            Assert.AreEqual("Plan", Open(xml).Tab, "Only where it's asked for");
            StringAssert.StartsWith(Open(xml, before: true).Tab, "Missing Indexes");
            StringAssert.StartsWith(Open(xml, after: true).Tab, "Missing Indexes", "A plan already open, its tab reused");
        }

        [STATestMethod]
        public void OpensOnTheStatementWithTheHighestImpact()
        {
            // The plan opens on its most expensive statement, which wanted no index.
            var xml = Plan(Statement(1, 50), Statement(2, 1, MissingIndex(40)), Statement(3, 1, MissingIndex(90)));

            Assert.AreEqual("SELECT 1", Open(xml).Statement);
            var (tab, statement) = Open(xml, before: true);
            StringAssert.StartsWith(tab, "Missing Indexes");
            Assert.AreEqual("SELECT 3", statement);
        }

        [STATestMethod]
        public void APlanWithNoSuggestionsStaysOnThePlan() => Assert.AreEqual("Plan", Open(Plan(Statement(1, 5)), before: true).Tab);
    }
}
