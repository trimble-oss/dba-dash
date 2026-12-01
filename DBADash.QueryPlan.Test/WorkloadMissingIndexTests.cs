using System.Linq;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>
    /// Suggestions read from somewhere other than a plan - the Query Stats report's Missing Indexes grid, from
    /// dbo.MissingIndexes, in the form sys.dm_db_missing_index_details gives them - advised on and scripted as one table's.
    /// </summary>
    [TestClass]
    public class WorkloadMissingIndexTests
    {
        /// <summary>The script with its wrapped lines joined, to read a sentence whichever line it breaks on.</summary>
        private static string Flat(string script) => System.Text.RegularExpressions.Regex.Replace(script, @"\n\s+", " ");

        [TestMethod]
        public void FromDmv_ReadsTheBracketedLists()
        {
            var index = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID], [Status]", "[OrderDate]", "[Amount], [Odd]]Name], [With, Comma]", 42.5);

            CollectionAssert.AreEqual(new[] { "CustomerID", "Status" }, index.EqualityColumns.ToArray());
            CollectionAssert.AreEqual(new[] { "OrderDate" }, index.InequalityColumns.ToArray());
            CollectionAssert.AreEqual(new[] { "Amount", "Odd]Name", "With, Comma" }, index.IncludedColumns.ToArray(), "a ]] is one ], and a comma inside brackets is part of the name");
            Assert.AreEqual(42.5, index.Impact);
            Assert.AreEqual("Sales.dbo.Orders", index.QualifiedTableName);
            StringAssert.StartsWith(index.CreateStatement, "USE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Orders_CustomerID_Status_OrderDate]\n    ON [dbo].[Orders] ([CustomerID], [Status], [OrderDate])");
        }

        [TestMethod]
        public void FromDmv_KeepsSpacesInABracketedName() =>
            CollectionAssert.AreEqual(new[] { " CustomerID", "Order Date " }, PlanMissingIndex.DmvColumns("[ CustomerID], [Order Date ]").ToArray());

        [TestMethod]
        public void FromDmv_EmptyAndUnbracketedLists()
        {
            var index = PlanMissingIndex.FromDmv(null, "dbo", "Orders", null, " ", "Amount, Notes", 10);
            Assert.AreEqual(0, index.EqualityColumns.Count);
            Assert.AreEqual(0, index.InequalityColumns.Count);
            CollectionAssert.AreEqual(new[] { "Amount", "Notes" }, index.IncludedColumns.ToArray());
        }

        private static TableDefinitionModel Orders() => new("dbo", "Orders",
            [
                new TableColumn { Name = "OrderID", TypeName = "int", IsNullable = false },
                new TableColumn { Name = "CustomerID", TypeName = "int" },
                new TableColumn { Name = "Status", TypeName = "nvarchar", Length = 20 },
                new TableColumn { Name = "OrderDate", TypeName = "datetime2" },
                new TableColumn { Name = "Amount", TypeName = "decimal", Precision = 18 }
            ],
            [
                new TableIndex { Name = "PK_Orders", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("OrderID")] },
                new TableIndex { Name = "IX_Orders_CustomerID", Keys = [new IndexKeyColumn("CustomerID")] }
            ]);

        [TestMethod]
        public void Script_TheOneChosenFirstAndRunnable_TheTablesOthersCommentedOut_CheckedAgainstTheTable()
        {
            // Chosen: (CustomerID) including Amount.  The table's other: (CustomerID, Status).  One index serves both, and
            // IX_Orders_CustomerID is keyed on the start of it.
            var chosen = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID]", null, "[Amount]", 80);
            var other = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID], [Status]", null, null, 60);
            var advice = TableIndexAdvisor.Advise([chosen, other], Orders(), 250_000);
            var script = PlanScripts.WorkloadMissingIndexes(advice, "the schema snapshot taken 2026-12-01 06:00", "at its last size collection");

            StringAssert.StartsWith(Flat(script), "/* Missing indexes the plans in this window wanted on Sales.dbo.Orders: the one chosen first, then the table's other one.");
            StringAssert.Contains(Flat(script), "Checked against the table's indexes, from the schema snapshot taken 2026-12-01 06:00 - ! marks a warning.");
            StringAssert.Contains(script, "The table had about 250,000 rows at its last size collection.");

            // Numbered, impact for a statement, and the existing index and the merge found.
            StringAssert.Contains(script, "/* 1. Sales.dbo.Orders: estimated to reduce a statement's cost by 80%");
            StringAssert.Contains(script, "/* 2. Sales.dbo.Orders: estimated to reduce a statement's cost by 60%");
            StringAssert.Contains(script, "IX_Orders_CustomerID (CustomerID)");
            StringAssert.Contains(Flat(script), "Suggestions 1 and 2 can be one index");

            // The name the script gives the chosen one is the existing index's: said, as the CREATE would fail.
            StringAssert.Contains(Flat(script), "! Name: The table already has an index named IX_Orders_CustomerID, the name the script gives this one: rename it before creating it.");

            // The chosen one's CREATE INDEX runs as it is; the other's is in a block comment.  Each is directly under a USE for
            // its database, the statements to run instead too, so one copied on its own runs in the right place.
            Assert.IsFalse(script.Contains("[Sales]."));
            Assert.AreEqual(System.Text.RegularExpressions.Regex.Matches(script, "^CREATE ", System.Text.RegularExpressions.RegexOptions.Multiline).Count,
                System.Text.RegularExpressions.Regex.Matches(script, @"^USE \[Sales\];\nCREATE ", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
            StringAssert.Contains(script, "*/\nUSE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Orders_CustomerID]\n    ON [dbo].[Orders] ([CustomerID])\n    INCLUDE ([Amount])\n");
            StringAssert.Contains(script, "/*\nUSE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Orders_CustomerID_Status]");
        }

        [TestMethod]
        public void Script_WithTheDefinition_PutsItFirst_AndCommentsOutEverySuggestion()
        {
            const string ddl = "CREATE TABLE [dbo].[Orders](\n\t[OrderID] [int] NOT NULL\n)\nGO\n";
            var chosen = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID]", null, "[Amount]", 80);
            var other = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID], [Status]", null, null, 60);
            var script = PlanScripts.WorkloadMissingIndexes(TableIndexAdvisor.Advise([chosen, other], Orders()), "SQL01 just now", definition: ddl);

            StringAssert.StartsWith(script, "USE [Sales];\nGO\n" + ddl.TrimEnd() + "\n\n/* Missing Indexes\n   Missing indexes the plans in this window wanted on Sales.dbo.Orders.");
            StringAssert.Contains(Flat(script), "Checked against the indexes above, from SQL01 just now - ! marks a warning.");

            // What's left without the block comments is the table's script and nothing to run by accident.
            var code = System.Text.RegularExpressions.Regex.Replace(script, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.AreEqual("USE [Sales];\nGO\n" + ddl.TrimEnd(), code.Trim());

            // The definition not to hand: the suggestions alone, still commented out.
            var without = PlanScripts.WorkloadMissingIndexes(TableIndexAdvisor.Advise([chosen, other], null), "it isn't in the schema snapshot", definition: string.Empty);
            StringAssert.Contains(Flat(without), "! marks a warning.  It isn't in the schema snapshot.");
            StringAssert.StartsWith(without, "/* Missing Indexes\n");
            Assert.AreEqual(string.Empty, System.Text.RegularExpressions.Regex.Replace(without, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline).Trim());
        }

        [TestMethod]
        public void Script_WithoutADefinition_SaysWhyAndWhatToCheck()
        {
            var chosen = PlanMissingIndex.FromDmv("Sales", "dbo", "Orders", "[CustomerID]", null, "[Amount]", 80);
            var script = PlanScripts.WorkloadMissingIndexes(TableIndexAdvisor.Advise([chosen], null), "There are no schema snapshots of Sales.");

            StringAssert.StartsWith(script, "/* Missing indexes the plans in this window wanted on Sales.dbo.Orders.  Each impact");
            StringAssert.Contains(Flat(script), "before creating one.  ! marks a warning.  There are no schema snapshots of Sales.");
            StringAssert.Contains(script, "/* Sales.dbo.Orders: estimated to reduce a statement's cost by 80%", "one suggestion isn't numbered");
            Assert.IsFalse(script.Contains("rows at"), "no row count, no sentence about it");
        }
    }
}
