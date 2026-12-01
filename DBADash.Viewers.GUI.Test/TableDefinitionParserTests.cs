using System.Linq;
using System;
using DBADash.QueryPlan;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using DBADashGUI.QueryPlans;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>A table's columns and indexes read from its script as SMO writes it - see <see cref="TableDefinitionParser"/>.</summary>
    [TestClass]
    public class TableDefinitionParserTests
    {
        /// <summary>The way SMO scripts a table for a schema snapshot or the Tables tab.</summary>
        private const string Script = """
            SET ANSI_NULLS ON
            GO
            SET QUOTED_IDENTIFIER ON
            GO
            CREATE TABLE [dbo].[Orders](
            	[OrderID] [int] IDENTITY(1,1) NOT NULL,
            	[CustomerID] [int] NOT NULL,
            	[Status] [nvarchar](20) NOT NULL,
            	[OrderDate] [datetime2](3) NOT NULL,
            	[Amount] [decimal](18, 2) NOT NULL,
            	[Notes] [nvarchar](max) NULL,
            	[Total]  AS ([Amount]*(2)),
            	[Code] [sysname] NOT NULL,
             CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED
            (
            	[OrderID] ASC
            )WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY]
            ) ON [PRIMARY] TEXTIMAGE_ON [PRIMARY]
            GO
            ALTER TABLE [dbo].[Orders] ADD  CONSTRAINT [DF_Orders_Status]  DEFAULT (N'New') FOR [Status]
            GO
            ALTER TABLE [dbo].[Orders] ADD  CONSTRAINT [UQ_Orders_Code] UNIQUE NONCLUSTERED
            (
            	[Code] ASC
            ) ON [PRIMARY]
            GO
            CREATE NONCLUSTERED INDEX [IX_Orders_Customer] ON [dbo].[Orders]
            (
            	[CustomerID] ASC,
            	[OrderDate] DESC
            )
            INCLUDE([Amount]) WHERE ([Status]=N'Open')
            WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, DATA_COMPRESSION = PAGE) ON [PRIMARY]
            GO
            CREATE NONCLUSTERED INDEX [IX_Orders_Status] ON [dbo].[Orders]
            (
            	[Status] ASC
            )WITH (PAD_INDEX = OFF) ON [PRIMARY]
            GO
            ALTER INDEX [IX_Orders_Status] ON [dbo].[Orders] DISABLE
            GO
            CREATE NONCLUSTERED COLUMNSTORE INDEX [NCCI_Orders] ON [dbo].[Orders]
            (
            	[Amount]
            )WITH (DROP_EXISTING = OFF, COMPRESSION_DELAY = 0) ON [PRIMARY]
            GO
            """;

        private static TableDefinitionModel Orders() => TableDefinitionParser.Parse(Script);

        private static TableIndex Index(string name) => Orders().Indexes.Single(i => i.Name == name);

        [TestMethod]
        public void Columns_WithTheirTypes()
        {
            var table = Orders();
            Assert.AreEqual("dbo", table.Schema);
            Assert.AreEqual("Orders", table.Name);
            Assert.AreEqual("OrderID, CustomerID, Status, OrderDate, Amount, Notes, Total, Code", string.Join(", ", table.Columns.Select(c => c.Name)));

            Assert.AreEqual("nvarchar(20)", table.Column("Status").DisplayType);
            Assert.AreEqual(3, table.Column("OrderDate").Scale);
            Assert.AreEqual("decimal(18, 2)", table.Column("Amount").DisplayType);
            Assert.IsTrue(table.Column("Notes").Width.IsLob);
            Assert.IsTrue(table.Column("Notes").IsNullable);
            Assert.IsFalse(table.Column("CustomerID").IsNullable);
            Assert.IsTrue(table.Column("Total").IsComputed);
            Assert.AreEqual(256, table.Column("Code").Width.MaxBytes);
        }

        [TestMethod]
        public void PrimaryKey_InsideTheCreateTable()
        {
            var pk = Index("PK_Orders");
            Assert.IsTrue(pk.IsClustered && pk.IsPrimaryKey && pk.IsConstraint && pk.IsUnique);
            Assert.AreEqual("OrderID", pk.Keys.Single().Name);
            Assert.AreEqual("PK_Orders", Orders().Clustered.Name);
        }

        [TestMethod]
        public void UniqueConstraint_AddedAfterTheTable()
        {
            var unique = Index("UQ_Orders_Code");
            Assert.IsTrue(unique.IsConstraint && unique.IsUnique && !unique.IsClustered && !unique.IsPrimaryKey);
        }

        [TestMethod]
        public void Index_WithItsKeysIncludesFilterOptionsAndStorage()
        {
            var index = Index("IX_Orders_Customer");
            Assert.AreEqual("CustomerID, OrderDate DESC", string.Join(", ", index.Keys));
            Assert.AreEqual("Amount", index.Included.Single());
            Assert.AreEqual("([Status]=N'Open')", index.Filter);
            CollectionAssert.Contains(index.Options.ToList(), "DATA_COMPRESSION = PAGE");
            Assert.AreEqual("[PRIMARY]", index.Storage);
            Assert.IsFalse(index.IsDisabled);
        }

        [TestMethod]
        public void Index_DisabledAfterItWasCreated()
        {
            Assert.IsTrue(Index("IX_Orders_Status").IsDisabled);
        }

        [TestMethod]
        public void Columnstore_IsKeptApart()
        {
            Assert.AreEqual(TableIndexKind.Columnstore, Index("NCCI_Orders").Kind);
        }

        [TestMethod]
        public void NotATable_OrNothing()
        {
            Assert.IsNull(TableDefinitionParser.Parse("CREATE VIEW dbo.V AS SELECT 1 AS A"));
            Assert.IsNull(TableDefinitionParser.Parse(null));
            Assert.IsNull(TableDefinitionParser.Parse("not sql at all ("));
        }

        [TestMethod]
        public void Advice_InTheTablesTabScript_ComparesWithTheTablesIndexes()
        {
            var plan = PlanParser.Parse("""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="1">
                      <QueryPlan>
                        <MissingIndexes>
                          <MissingIndexGroup Impact="75"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                            <ColumnGroup Usage="EQUALITY"><Column Name="[Code]" ColumnId="8" /></ColumnGroup>
                            <ColumnGroup Usage="INCLUDE"><Column Name="[Notes]" ColumnId="6" /></ColumnGroup>
                          </MissingIndex></MissingIndexGroup>
                        </MissingIndexes>
                        <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" TableCardinality="5000" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                          <OutputList /><IndexScan><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """);
            var table = PlanTables.In(plan).Single();
            var advice = TableDefinitionParser.Advise(plan.Statements, table, Script);

            var script = TableScriptIndex.AppendMissingIndexes(Script, advice.ForTable(table.Key), advice);
            var section = script[TableScriptIndex.FindMissingIndexes(script).Value.Offset..];

            StringAssert.Contains(section, "checked against the indexes above");
            StringAssert.Contains(section, "5,000 rows when the plan was compiled");
            // The unique constraint has the key, but its index can't be re-created with an included column.
            StringAssert.Contains(section, "UQ_Orders_Code (Code) already seeks on these columns and lacks only Notes");
            StringAssert.Contains(section, "! Width: Includes large-object data - Notes is nvarchar(max)");

            // The suggestions' block comments don't hide the table's own indexes, nor pass for one.
            Assert.IsNotNull(TableScriptIndex.Find(script, "IX_Orders_Customer"));
            Assert.IsNull(TableScriptIndex.Find(script, "IX_Orders_Code"));

            // The Missing Indexes tab, the properties panel and an insight's T-SQL write the suggestion the same way: the
            // notes, findings and CREATE INDEX are the same text, commented out on the Tables tab as it ends a runnable script.
            var statement = plan.Statements.Single();
            var tab = PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n");
            var one = PlanScripts.MissingIndex(statement, statement.MissingIndexes[0], advice).Replace("\r\n", "\n");
            var notes = Notes(tab);
            Assert.AreEqual(notes, Notes(one));
            Assert.AreEqual(notes, Notes(section.Replace("\r\n", "\n")));
            StringAssert.Contains(notes, "Read by Clustered Index Scan (node 0)");
            StringAssert.Contains(tab, "Checked below against the table's indexes and the plan's reads");
            StringAssert.Contains(section.Replace("\r\n", "\n"), "*/\n/*\nUSE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Orders_Code]");
            StringAssert.Contains(tab, "\nCREATE NONCLUSTERED INDEX [IX_Orders_Code]");

            static string Notes(string script)
            {
                // From the table on: a script of the one suggestion leaves off the "1. " that tells several apart.
                var start = script.IndexOf("Sales.dbo.Orders: estimated", StringComparison.Ordinal);
                return script[start..script.IndexOf("*/", start, StringComparison.Ordinal)];
            }
        }

        [TestMethod]
        public void Advice_WithoutATable_IsNone()
        {
            var advice = TableDefinitionParser.Advise([], null, Script);
            Assert.AreSame(PlanIndexAdvice.None, advice);
            Assert.AreEqual("x", TableScriptIndex.AppendMissingIndexes("x", TableIndexAdvice.None));
        }
    }
}
