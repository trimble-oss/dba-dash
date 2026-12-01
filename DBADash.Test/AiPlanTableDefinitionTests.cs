using System.Collections.Generic;
using DBADashAI.Mcp;
using DBADashAI.Models;
using DBADashAI.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.Test
{
    /// <summary>The table definitions a plan analysis request carries, as the AI service checks them and puts them to the model.</summary>
    [TestClass]
    public class AiPlanTableDefinitionTests
    {
        private const string OrdersDdl =
            "CREATE TABLE [dbo].[Orders]([OrderID] [int] NOT NULL, [Amount] [decimal](18, 2) NOT NULL " +
            "CONSTRAINT [DF_Orders_Amount] DEFAULT ((0)), [Status] [nvarchar](20) NOT NULL)\r\n" +
            "CREATE NONCLUSTERED INDEX [IX_Orders_Status] ON [dbo].[Orders] ([Status]) WHERE ([Status]=N'Open')";

        private static AiPlanAnalysisRequest Request() => new()
        {
            StatementText = "SELECT OrderID FROM dbo.Orders WHERE Status = N'Open'",
            TableDefinitions = new List<AiPlanTableDefinition>
            {
                new()
                {
                    Database = "Sales",
                    Name = "dbo.Orders",
                    ObjectType = "Table",
                    Source = "schema snapshot taken 2026-11-28 06:00",
                    Ddl = OrdersDdl
                },
                new()
                {
                    Database = "Sales",
                    Name = "dbo.Customers",
                    Note = "There are no schema snapshots of Sales on SQLPROD01."
                }
            }
        };

        [TestMethod]
        public void Prompt_CarriesTheDefinitionsAndSaysWhatToDoWithThem()
        {
            var prompt = new AiPlanPromptBuilder().Build(Request());

            StringAssert.Contains(prompt, "-- Sales.dbo.Orders (Table, schema snapshot taken 2026-11-28 06:00)");
            StringAssert.Contains(prompt, "CREATE NONCLUSTERED INDEX [IX_Orders_Status]");
            StringAssert.Contains(prompt, "check an index you would suggest against the ones that exist");

            // One that couldn't be read is named, so the model knows it wasn't shown it rather than that it has no indexes.
            StringAssert.Contains(prompt, "-- Sales.dbo.Customers");
            StringAssert.Contains(prompt, "Not available: There are no schema snapshots of Sales on SQLPROD01.");
        }

        [TestMethod]
        public void Prompt_CarriesTheIndexAdviceAfterItsDefinition()
        {
            var request = Request();
            request.TableDefinitions[0].IndexAdvice = new List<string>
            {
                "Suggestion 1 (impact 80%): equality (Status) include (Amount)",
                "  - IX_Orders_Status (Status) already seeks on these columns and lacks only Amount"
            };

            var prompt = new AiPlanPromptBuilder().Build(request);
            var definition = prompt.IndexOf("CREATE NONCLUSTERED INDEX [IX_Orders_Status]", System.StringComparison.Ordinal);
            var advice = prompt.IndexOf("Suggestion 1 (impact 80%)", System.StringComparison.Ordinal);
            Assert.IsTrue(definition >= 0 && advice > definition, prompt);
            StringAssert.Contains(prompt, "checked the plan's missing index suggestions for this table");
            StringAssert.Contains(prompt, "lacks only Amount");

            Assert.IsFalse(new AiPlanPromptBuilder().Build(Request()).Contains("checked the plan's missing index suggestions"));
        }

        [TestMethod]
        public void Validate_CountsTheIndexAdviceTowardsTheCap()
        {
            var request = Request();
            request.TableDefinitions[0].IndexAdvice = new List<string> { new('x', AiPlanAnalysisRequest.MaxTableDefinitionsLength), null! };
            StringAssert.Contains(request.Validate(), "TableDefinitions");
        }

        [TestMethod]
        public void Prompt_NamesTheTablesLeftOut()
        {
            var request = Request();
            request.TableDefinitionsLeftOut = new List<string> { "Sales.dbo.OrderLines" };

            StringAssert.Contains(new AiPlanPromptBuilder().Build(request), "Sales.dbo.OrderLines");
        }

        [TestMethod]
        public void Prompt_SaysNothingAboutDefinitionsWhenThereAreNone()
        {
            // A plan from a file, or from an MCP client: the instructions already cover a model working from the plan alone.
            var request = Request();
            request.TableDefinitions.Clear();

            Assert.IsFalse(new AiPlanPromptBuilder().Build(request).Contains("Definitions of the tables"));
        }

        [TestMethod]
        public void Validate_CapsTheDefinitions()
        {
            var request = Request();
            Assert.IsNull(request.Validate());

            request.TableDefinitions.Add(new AiPlanTableDefinition
            {
                Name = "dbo.Huge",
                Ddl = new string('x', AiPlanAnalysisRequest.MaxTableDefinitionsLength)
            });
            StringAssert.Contains(request.Validate(), "TableDefinitions");
        }

        [TestMethod]
        public void Validate_TakesANullDefinition()
        {
            // JSON can say [null]; the endpoint drops it, and the check mustn't throw on the way there.
            var request = Request();
            request.TableDefinitions.Add(null!);

            Assert.IsNull(request.Validate());
            StringAssert.Contains(new AiPlanPromptBuilder().Build(request), "dbo.Orders");
        }

        [TestMethod]
        public void MaskingLiterals_KeepsTheTypesAndMasksTheValues()
        {
            // Defaults and filtered indexes carry literals; the column types' lengths and precisions are not values.
            var masked = AiDataMasker.MaskSql(OrdersDdl, AiDataMask.Default);

            StringAssert.Contains(masked, "[decimal](18, 2)");
            StringAssert.Contains(masked, "[nvarchar](20)");
            StringAssert.Contains(masked, "DEFAULT ((?))");
            StringAssert.Contains(masked, "([Status]=?)");
            Assert.IsFalse(masked.Contains("Open"));
        }

        [TestMethod]
        public void MaskingLiterals_FollowsTheScriptsQuotedIdentifierSetting()
        {
            // SMO scripts a trigger created with QUOTED_IDENTIFIER OFF under that setting, where "text" is a string.
            const string ddl = "CREATE TABLE [dbo].[Orders]([OrderID] [int] NOT NULL)\r\nGO\r\nSET QUOTED_IDENTIFIER OFF\r\nGO\r\n" +
                               "CREATE TRIGGER [dbo].[trOrders] ON [dbo].[Orders] AFTER INSERT AS PRINT \"private value\"\r\nGO";

            var masked = AiDataMasker.MaskSql(ddl, AiDataMask.Default);

            Assert.IsFalse(masked.Contains("private value"), masked);
            StringAssert.Contains(masked, "PRINT ?");
        }

        [TestMethod]
        public void Validate_TakesNullCollections()
        {
            // "tableDefinitions": null in the JSON is a null list, not an omitted one - it must not throw on its way to a 400 or an answer.
            var request = Request();
            request.TableDefinitions = null!;
            request.TableDefinitionsLeftOut = null!;
            request.Objects = null!;
            request.History = null!;

            Assert.IsNull(request.Validate());
            Assert.IsNotNull(request.TableDefinitions);
            StringAssert.Contains(new AiPlanPromptBuilder().Build(request), "SELECT OrderID");
        }
    }
}
