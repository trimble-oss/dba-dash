using System;
using System.Linq;
using DBADash.QueryPlan.Analysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>
    /// The table definitions an AI analysis of a plan can carry - what the Tables tab scripted, sent so the model can
    /// see the indexes that exist and not only the one the plan used.
    /// </summary>
    [TestClass]
    public class PlanAnalysisTableDefinitionTests
    {
        private const string OrdersDdl =
            "CREATE TABLE [dbo].[Orders](\r\n\t[OrderID] [int] NOT NULL,\r\n\t[CustomerID] [int] NOT NULL\r\n)\r\n" +
            "CREATE NONCLUSTERED INDEX [IX_Orders_CustomerID] ON [dbo].[Orders] ([CustomerID])";

        private static PlanTableDefinition Orders(string? ddl = OrdersDdl, string? note = null) =>
            PlanTableDefinition.Create("Sales", "dbo.Orders", "Table", "schema snapshot taken 2026-11-28 06:00", ddl, note);

        private static PlanAnalysisPayload Build(params PlanTableDefinition[] definitions)
        {
            var plan = TestPlans.Load(TestPlans.KeyLookupSeek);
            var statement = plan.PrimaryStatement ?? plan.Statements[0];

            return PlanAnalysisPayload.Build(plan, statement, "SQLPROD01", tableDefinitions: definitions);
        }

        [TestMethod]
        public void Preview_ShowsEachDefinitionThatWouldBeSent()
        {
            // The preview is the consent step: a definition sent but not shown would make it a lie.
            var payload = Build(Orders());
            var preview = payload.ToPreview();

            StringAssert.Contains(preview, "Table definitions");
            StringAssert.Contains(preview, payload.TableDefinitions[0].Heading());
            StringAssert.Contains(preview, "CREATE NONCLUSTERED INDEX [IX_Orders_CustomerID]");
            StringAssert.Contains(preview, "schema snapshot taken 2026-11-28 06:00");
        }

        [TestMethod]
        public void Version_SaysWhenDefinitionsWent()
        {
            StringAssert.Contains(Build(Orders()).Version, "+tables");
            Assert.IsFalse(Build().Version.Contains("tables"), "Nothing sent, nothing to say.");

            // A table that couldn't be scripted goes as a note - it isn't a definition, and an answer drawn from the plan
            // alone shouldn't be recorded as one that saw the schema.
            var unscripted = Build(Orders(ddl: null, note: "There are no schema snapshots of Sales."));
            Assert.IsFalse(unscripted.Version.Contains("tables"));
            StringAssert.Contains(unscripted.ToPreview(), "There are no schema snapshots of Sales.");
        }

        [TestMethod]
        public void IndexAdvice_GoesWithItsDefinition_InThePreviewAndTheVersion()
        {
            var advice = new[] { "Suggestion 1 (impact 80%): equality (CustomerID) include (Amount)", "  - IX_Orders_CustomerID (CustomerID) already seeks on these columns and lacks only Amount" };
            var payload = Build(PlanTableDefinition.Create("Sales", "dbo.Orders", "Table", "snapshot", OrdersDdl, indexAdvice: advice));

            StringAssert.Contains(payload.Version, "+tables+advice");
            var preview = payload.ToPreview();
            StringAssert.Contains(preview, "Missing index suggestions checked against these indexes:");
            StringAssert.Contains(preview, "lacks only Amount");

            Assert.IsFalse(Build(Orders()).Version.Contains("advice"), "No suggestions, no advice.");
            Assert.IsFalse(Build(PlanTableDefinition.Create("Sales", "dbo.Orders", "Table", "snapshot", null, "None", advice)).Version.Contains("advice"),
                "Advice is worked out from a definition: without one there is none to send.");
        }

        [TestMethod]
        public void IndexAdvice_CountsTowardsTheTotal()
        {
            var definition = PlanTableDefinition.Create("Sales", "dbo.Orders", "Table", "snapshot", "x", indexAdvice: ["0123456789"]);
            Assert.AreEqual(1 + 11, definition.Length);
        }

        [TestMethod]
        public void NoDefinitions_LeavesThePreviewAsItWas()
        {
            Assert.IsFalse(Build().ToPreview().Contains("Table definitions"));
            Assert.AreEqual(0, Build().TableDefinitions.Count);
        }

        [TestMethod]
        public void ALongDefinition_IsCutAtALineAndSaysSo()
        {
            var columns = string.Join("\r\n", Enumerable.Range(1, 2000).Select(i => $"\t[Column{i}] [int] NULL,"));
            var definition = Orders("CREATE TABLE [dbo].[Wide](\r\n" + columns + "\r\n)");

            Assert.IsTrue(definition.Truncated);
            Assert.IsTrue(definition.Ddl.Length <= PlanTableDefinition.MaxDdlLength + 32);
            StringAssert.EndsWith(definition.Ddl, "-- [truncated]");

            // At a line break, so the last column in it is a whole one.
            var lines = definition.Ddl.Split(Environment.NewLine);
            StringAssert.EndsWith(lines[^2], "NULL,");
            StringAssert.Contains(definition.Heading(), "cut to 16 KB");
        }

        [TestMethod]
        public void DefinitionsPastTheTotal_AreLeftOutWholeAndNamed()
        {
            // Each just under the per-table cut, so five of them come to more than the total.
            var big = new string('x', PlanTableDefinition.MaxDdlLength - 100);
            var definitions = Enumerable.Range(1, 6)
                .Select(i => PlanTableDefinition.Create("Sales", $"dbo.T{i}", "Table", "snapshot", big))
                .ToArray();

            var payload = Build(definitions);

            Assert.IsTrue(payload.TableDefinitions.Sum(d => d.Ddl.Length) <= PlanTableDefinition.MaxTotalLength);
            Assert.AreEqual(6, payload.TableDefinitions.Count + payload.TableDefinitionsLeftOut.Count);
            Assert.IsTrue(payload.TableDefinitionsLeftOut.Count > 0);

            // The first ones go - they are given most expensive first - and nothing goes cut to fit.
            Assert.AreEqual("dbo.T1", payload.TableDefinitions[0].Name);
            Assert.IsTrue(payload.TableDefinitions.All(d => d.Ddl == big));
            CollectionAssert.Contains(payload.TableDefinitionsLeftOut.ToList(), "Sales.dbo.T6");
            StringAssert.Contains(payload.ToPreview(), "Sales.dbo.T6");
        }

        [TestMethod]
        public void ADefinitionThatDoesNotFit_DoesNotStopASmallerOneAfterIt()
        {
            var big = new string('x', PlanTableDefinition.MaxDdlLength - 100);
            var definitions = Enumerable.Range(1, 4)
                .Select(i => PlanTableDefinition.Create("Sales", $"dbo.T{i}", "Table", "snapshot", big))
                .Append(PlanTableDefinition.Create("Sales", "dbo.Big", "Table", "snapshot", big))
                .Append(Orders())
                .ToArray();

            var payload = Build(definitions);

            CollectionAssert.Contains(payload.TableDefinitionsLeftOut.ToList(), "Sales.dbo.Big");
            Assert.IsTrue(payload.TableDefinitions.Any(d => d.Name == "dbo.Orders"));
        }
    }
}
