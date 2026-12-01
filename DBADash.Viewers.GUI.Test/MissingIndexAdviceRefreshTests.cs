using DBADash.QueryPlan;
using DBADash.QueryPlan.Model;
using DBADashGUI.QueryPlans;
using DBADashGUI.Viewers;
using DBADashGUI;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>The missing index advice on screen keeps up with the statement shown and with the table's definition coming in.</summary>
    [TestClass]
    public class MissingIndexAdviceRefreshTests
    {
        private const string Ddl = "CREATE TABLE [dbo].[Orders]([OrderID] [int] NOT NULL, [CustomerID] [int] NULL,\r\n" +
                                   " CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([OrderID] ASC))\r\nGO\r\n" +
                                   "CREATE NONCLUSTERED INDEX [IX_Customer] ON [dbo].[Orders]([CustomerID] ASC)\r\nGO\r\n";

        /// <summary>Answers when the test says so.</summary>
        private sealed class Host : IViewerHost, IObjectScriptSource
        {
            public TaskCompletionSource<ObjectScriptResult> Definition { get; } = new();

            public IObjectScriptSource CreateObjectScriptSource() => this;

            public bool CanScriptFromInstance => false;

            public Task<ObjectScriptResult> GetAsync(ObjectScriptRequest request, bool fromInstance, CancellationToken cancellationToken) => Definition.Task;

            public void Answer() => Definition.SetResult(new ObjectScriptResult { Ddl = Ddl });
        }

        /// <summary>A scan for one customer's orders, at <paramref name="node"/>, with the same suggestion whichever.</summary>
        private static string Statement(int id, int node) => $"""
            <StmtSimple StatementId="{id}" StatementText="SELECT {id}" StatementType="SELECT" StatementSubTreeCost="5"><QueryPlan CompileCPU="1">
              <MissingIndexes><MissingIndexGroup Impact="80"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                <ColumnGroup Usage="EQUALITY"><Column Name="[CustomerID]" ColumnId="2" /></ColumnGroup></MissingIndex></MissingIndexGroup></MissingIndexes>
              <RelOp NodeId="{node}" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="10" TableCardinality="100000" AvgRowSize="10" EstimatedTotalSubtreeCost="5">
                <OutputList /><IndexScan Ordered="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" IndexKind="Clustered" />
                <Predicate><ScalarOperator><Compare CompareOp="EQ">
                  <ScalarOperator><Identifier><ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Orders]" Column="CustomerID" /></Identifier></ScalarOperator>
                  <ScalarOperator><Const ConstValue="(1)" /></ScalarOperator></Compare></ScalarOperator></Predicate></IndexScan>
              </RelOp></QueryPlan></StmtSimple>
            """;

        private static (Form Form, QueryPlanViewerControl Viewer) Open(Host host, params string[] statements)
        {
            var xml = """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2"><BatchSequence><Batch><Statements>""" +
                      string.Concat(statements) + "</Statements></Batch></BatchSequence></ShowPlanXML>";
            var form = new Form { Width = 1000, Height = 600, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -3000 };
            var viewer = new QueryPlanViewerControl(PlanParser.Parse(xml), xml, null, host) { Dock = DockStyle.Fill };
            form.Controls.Add(viewer);
            form.Show();
            Pump();
            return (form, viewer);
        }

        private static void Pump()
        {
            for (var i = 0; i < 20; i++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        private static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;

        private static void Call(object owner, string name, params object[] args) =>
            owner.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance, args.Select(a => a.GetType()).ToArray())!.Invoke(owner, args);

        [STATestMethod]
        public void TablesTab_AdvisesOnTheStatementShown_WhenAnotherHasTheSameSuggestion()
        {
            var host = new Host();
            host.Answer();
            var (form, viewer) = Open(host, Statement(1, 11), Statement(2, 22));
            using (form)
            {
                Field<TabControl>(viewer, "_tabs").SelectedTab = Field<TabPage>(viewer, "_tablesTab");
                Pump();
                var shown = viewer.CurrentStatement;
                var editor = Field<object>(Field<object>(viewer, "_tablesControl"), "_script");
                var (first, second) = shown.StatementText == "SELECT 1" ? ("node 11", "node 22") : ("node 22", "node 11");
                StringAssert.Contains(Script(), first);

                Call(viewer, "Show", Field<ExecutionPlan>(viewer, "_plan").Statements.Single(s => s != shown), true);
                Pump();
                StringAssert.Contains(Script(), second);
                Assert.IsFalse(Script().Contains(first), "the other statement's reads");

                string Script() => (string)editor.GetType().GetProperty("Text")!.GetValue(editor)!;
            }
        }

        [STATestMethod]
        public void TablesTab_StartsWithTheDatabase_AndStillSelectsAnIndexInTheScript()
        {
            var host = new Host();
            host.Answer();
            var (form, viewer) = Open(host, Statement(1, 11));
            using (form)
            {
                Field<TabControl>(viewer, "_tabs").SelectedTab = Field<TabPage>(viewer, "_tablesTab");
                Pump();
                var tables = Field<object>(viewer, "_tablesControl");
                var editor = Field<object>(tables, "_script");
                var script = ((string)editor.GetType().GetProperty("Text")!.GetValue(editor)!).Replace("\r\n", "\n");
                StringAssert.StartsWith(script, "USE [Sales];\nGO\nCREATE TABLE [dbo].[Orders]");

                tables.GetType().GetField("_pendingIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tables, "IX_Customer");
                Call(tables, "ShowResult", new ObjectScriptResult { Ddl = Ddl });
                var text = Field<object>(editor, "txtCode");
                StringAssert.StartsWith((string)text.GetType().GetProperty("SelectedText")!.GetValue(text)!, "CREATE NONCLUSTERED INDEX [IX_Customer]");
            }
        }

        [STATestMethod]
        public void DoubleClickedSuggestion_IsCheckedWhenTheDefinitionComesIn()
        {
            var host = new Host();
            var (form, viewer) = Open(host, Statement(1, 11));
            using (form)
            {
                viewer.OpenMissingIndexes();
                Pump();
                Call(viewer, "MissingIndexGrid_CellDoubleClick", viewer, new DataGridViewCellEventArgs(0, 0));
                Pump();

                var code = Application.OpenForms.OfType<CodeViewer>().Single();
                using (code)
                {
                    StringAssert.StartsWith(code.Code, "/* Reading the definition of dbo.Orders");
                    Assert.IsFalse(code.Code.Contains("IX_Customer ("));

                    host.Answer();
                    Pump();
                    StringAssert.Contains(code.Code, "IX_Customer (CustomerID) already seeks on these columns");
                    Assert.IsFalse(code.Code.Contains("Reading the definition"));
                }
            }
        }
    }
}