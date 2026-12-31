using System;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>
    /// Plans with a great many levels.  Running out of stack can't be caught, so a parser that calls itself for each one
    /// ends the program, and here the whole test run.
    /// </summary>
    [TestClass]
    public class PlanDepthTests
    {
        /// <summary>The smallest stack that a plan is opened on is the 1 MB of the Windows app's main thread, which has some of it in use</summary>
        private const int Stack = 768 * 1024;

        private static T OnSmallStack<T>(Func<T> action)
        {
            T? result = default;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            }, Stack);
            thread.Start();
            thread.Join();
            return error == null ? result! : throw error;
        }

        private static string Repeat(string text, int times) => new StringBuilder().Insert(0, text, times).ToString();

        private static string Filter(int depth) =>
            $"""<RelOp NodeId="0" PhysicalOp="Filter" LogicalOp="Filter"><OutputList/><Filter><Predicate>{Repeat("<ScalarOperator><Arithmetic Operation=\"ADD\">", depth)}""" +
            """<ScalarOperator><Identifier><ColumnReference Table="[T]" Column="a"/></Identifier></ScalarOperator>""" +
            $"{Repeat("</Arithmetic></ScalarOperator>", depth)}</Predicate>{InlinePlan.Op(1, "Table Scan", "Table Scan", string.Empty)}</Filter></RelOp>";

        private static string Operators(int depth) =>
            $"{Repeat("<RelOp NodeId=\"0\" PhysicalOp=\"Top\" LogicalOp=\"Top\"><OutputList/><Top>", depth)}{Repeat("</Top></RelOp>", depth)}";

        /// <summary>What adding thousands of values together makes</summary>
        [TestMethod]
        public void DeepExpression_IsRead()
        {
            var root = OnSmallStack(() => InlinePlan.Parse(Filter(5_000))).RootOperator!;

            Assert.AreEqual(1, root.Children.Count);
            Assert.AreEqual("arithmetic", root.ColumnUses.Single(u => u.Column.Column == "a").WrappedIn);
        }

        [TestMethod]
        public void OperatorsUpToTheLimit_AreRead() =>
            Assert.AreEqual(PlanParser.MaxDepth, OnSmallStack(() => InlinePlan.Parse(Operators(PlanParser.MaxDepth)).Operators.Count()));

        [TestMethod]
        [DataRow(PlanParser.MaxDepth + 1)]
        [DataRow(2_000)]
        public void OperatorsPastTheLimit_AreRefused(int depth) =>
            Assert.ThrowsExactly<PlanParseException>(() => OnSmallStack(() => InlinePlan.Parse(Operators(depth))));

        /// <summary>Each plan of a cursor has XML of its own, which is made from the cursor's</summary>
        private static string Cursor(string root) =>
            $"""<ShowPlanXML><BatchSequence><Batch><Statements><StmtCursor StatementId="1" StatementText="c"><CursorPlan><Operation OperationType="PopulateQuery"><QueryPlan>{root}</QueryPlan></Operation><Operation OperationType="FetchQuery"><QueryPlan>{InlinePlan.Op(9, "Table Scan", "Table Scan", string.Empty)}</QueryPlan></Operation></CursorPlan></StmtCursor></Statements></Batch></BatchSequence></ShowPlanXML>""";

        [TestMethod]
        public void DeepExpressionInACursor_IsRead()
        {
            var statements = OnSmallStack(() => PlanParser.Parse(Cursor(Filter(5_000)))).Statements;

            CollectionAssert.AreEqual(new[] { "PopulateQuery", "FetchQuery" }, statements.Select(s => s.StatementType).ToList());
            Assert.AreEqual("arithmetic", statements[0].RootOperator!.ColumnUses.Single(u => u.Column.Column == "a").WrappedIn);
            Assert.IsFalse(statements[0].Xml!.Contains("FetchQuery"), "Only its own operation");
            Assert.IsFalse(statements[1].Xml!.Contains("PopulateQuery"), "Only its own operation");
        }

        [TestMethod]
        public void OperatorsPastTheLimitInACursor_AreRefused() =>
            Assert.ThrowsExactly<PlanParseException>(() => OnSmallStack(() => PlanParser.Parse(Cursor(Operators(5_000)))));

        [TestMethod]
        public void StatementsPastTheLimit_AreRefused()
        {
            const int depth = PlanParser.MaxDepth + 1;
            var xml = $"<ShowPlanXML>{Repeat("<Statements><StmtCond><Then>", depth)}{Repeat("</Then></StmtCond></Statements>", depth)}</ShowPlanXML>";

            Assert.ThrowsExactly<PlanParseException>(() => OnSmallStack(() => PlanParser.Parse(xml)));
        }

        [TestMethod]
        public void Operators_AreInTheOrderOfThePlan()
        {
            string Op(int id, params string[] children) => InlinePlan.Op(id, "Concatenation", "Concatenation", string.Empty, children);
            var statement = InlinePlan.Parse(Op(0, Op(1, Op(2), Op(3)), Op(4, Op(5)), Op(6)));

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4, 5, 6 }, statement.Operators.Select(o => o.NodeId).ToList());
        }
    }
}
