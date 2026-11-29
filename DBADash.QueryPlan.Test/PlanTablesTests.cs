using System.Linq;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>The tables listed on the viewer's Tables tab - see <see cref="PlanTables"/>.</summary>
    [TestClass]
    public class PlanTablesTests
    {
        private static string Scan(int id, string physicalOp, string element, string objectAttributes, string children = "") =>
            $"""
             <RelOp NodeId="{id}" PhysicalOp="{physicalOp}" LogicalOp="{physicalOp}" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
               <OutputList />
               <{element}><Object {objectAttributes} />{children}</{element}>
             </RelOp>
             """;

        private static string Join(int id, params string[] inputs) =>
            $"""
             <RelOp NodeId="{id}" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
               <OutputList />
               <NestedLoops Optimized="false">{string.Concat(inputs)}</NestedLoops>
             </RelOp>
             """;

        private static string Statement(int id, string relOp) =>
            $"""
             <StmtSimple StatementId="{id}" StatementText="SELECT {id}" StatementType="SELECT" StatementSubTreeCost="1">
               <QueryPlan>{relOp}</QueryPlan>
             </StmtSimple>
             """;

        private static ExecutionPlan Plan(params string[] statements) =>
            PlanParser.Parse($"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>{string.Concat(statements)}</Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """);

        private const string Posts = """Database="[SO]" Schema="[dbo]" Table="[Posts]" """;
        private const string Users = """Database="[SO]" Schema="[dbo]" Table="[Users]" """;

        [TestMethod]
        public void ListsEachTableOnce_WithItsIndexesAndOperators_AcrossStatements()
        {
            var plan = Plan(
                Statement(1, Join(0,
                    Scan(1, "Index Seek", "IndexScan", Posts + """Index="[IX_OwnerUserId]" IndexKind="NonClustered" """),
                    Scan(2, "Clustered Index Seek", "IndexScan", Posts + """Index="[PK_Posts]" IndexKind="Clustered" """))),
                Statement(2, Join(0,
                    Scan(1, "Clustered Index Scan", "IndexScan", Users + """Index="[PK_Users]" IndexKind="Clustered" Alias="[u]" """),
                    Scan(2, "Index Seek", "IndexScan", Posts + """Index="[IX_OwnerUserId]" """))));

            var tables = PlanTables.In(plan);

            CollectionAssert.AreEqual(new[] { "SO.dbo.Posts", "SO.dbo.Users" }, tables.Select(t => t.QualifiedName).ToList());

            var posts = tables[0];
            CollectionAssert.AreEqual(new[] { "IX_OwnerUserId", "PK_Posts" }, posts.Indexes.ToList());
            Assert.AreEqual(3, posts.Operators.Count);
            Assert.AreEqual(2, posts.StatementCount);
            Assert.AreEqual("dbo.Posts", posts.SchemaQualifiedName);

            Assert.AreEqual(1, tables[1].StatementCount);
            Assert.AreSame(tables[1], PlanTables.For(tables, plan.Statements[1].Operators.Single(o => o.NodeId == 1)));
        }

        [TestMethod]
        public void KeepsApartTables_ThatDifferOnlyInCase_OrWhereTheDotsAre()
        {
            // A case-sensitive database can have both dbo.Posts and dbo.posts - showplan names each as its catalog does.
            // And sales.[order.items] and [sales.order].items read the same with the dots put in.
            var plan = Plan(Statement(1, Join(0,
                Scan(1, "Clustered Index Scan", "IndexScan", Posts + """Index="[PK_Posts]" """),
                Join(2,
                    Scan(3, "Clustered Index Scan", "IndexScan", """Database="[SO]" Schema="[dbo]" Table="[posts]" Index="[pk_posts]" """),
                    Join(4,
                        Scan(5, "Table Scan", "TableScan", """Database="[SO]" Schema="[sales]" Table="[order.items]" """),
                        Scan(6, "Table Scan", "TableScan", """Database="[SO]" Schema="[sales.order]" Table="[items]" """))))));

            var tables = PlanTables.In(plan);

            Assert.AreEqual(4, tables.Count);
            Assert.AreEqual(4, tables.Select(t => t.Key).Distinct().Count());
            var ops = plan.Statements[0].Operators;
            Assert.AreEqual("Posts", PlanTables.For(tables, ops.Single(o => o.NodeId == 1))!.Name);
            Assert.AreEqual("posts", PlanTables.For(tables, ops.Single(o => o.NodeId == 3))!.Name);
            Assert.AreEqual("sales", PlanTables.For(tables, ops.Single(o => o.NodeId == 5))!.Schema);
            Assert.AreEqual("sales.order", PlanTables.For(tables, ops.Single(o => o.NodeId == 6))!.Schema);
            Assert.AreEqual(tables[0].QualifiedName.ToUpperInvariant(), tables[1].QualifiedName.ToUpperInvariant());
            Assert.AreNotEqual(tables[0].Key, tables[1].Key);
        }

        [TestMethod]
        public void LeavesOutWhatHasNoDefinitionToLookUp()
        {
            var plan = Plan(Statement(1, Join(0,
                Scan(1, "Table Scan", "TableScan", """Table="[@t]" """),
                Join(2,
                    Scan(3, "Table Scan", "TableScan", """Database="[tempdb]" Schema="[dbo]" Table="[#work]" """),
                    Join(4,
                        Scan(5, "Clustered Index Scan", "IndexScan", """Database="[SO]" Schema="[sys]" Table="[sysschobjs]" Index="[clst]" """),
                        Scan(6, "Table Scan", "TableScan", """Table="[Worktable]" """))))));

            Assert.AreEqual(0, PlanTables.In(plan).Count);
            Assert.IsNull(PlanTables.For(PlanTables.In(plan), plan.Statements[0].Operators.Single(o => o.NodeId == 1)));
        }

        private static string Read(int id, string physicalOp, double cost, string objectAttributes, string runtime, bool lookup = false) =>
            $"""
             <RelOp NodeId="{id}" PhysicalOp="{physicalOp}" LogicalOp="{physicalOp}" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="{cost}">
               <OutputList />
               <RunTimeInformation>{runtime}</RunTimeInformation>
               <IndexScan{(lookup ? " Lookup=\"true\"" : "")}><Object {objectAttributes} /></IndexScan>
             </RelOp>
             """;

        private static string Runtime(int thread, long rows, long executions, long logicalReads, long? rowsRead = null) =>
            $"""<RunTimeCountersPerThread Thread="{thread}" ActualRows="{rows}" {(rowsRead is { } r ? $"ActualRowsRead=\"{r}\" " : "")}ActualExecutions="{executions}" ActualLogicalReads="{logicalReads}" />""";

        private const string MissingOwnerIndex = """
            <MissingIndexes><MissingIndexGroup Impact="{0}"><MissingIndex Database="[SO]" Schema="[dbo]" Table="[Posts]">
              <ColumnGroup Usage="EQUALITY"><Column Name="[OwnerUserId]" ColumnId="2" /></ColumnGroup>
            </MissingIndex></MissingIndexGroup></MissingIndexes>
            """;

        private static string ActualStatement(int id, double cost, string missingIndexes, string relOp) =>
            $"""
             <StmtSimple StatementId="{id}" StatementText="SELECT {id}" StatementType="SELECT" StatementSubTreeCost="{cost}">
               <QueryPlan>{missingIndexes}{relOp}</QueryPlan>
             </StmtSimple>
             """;

        [TestMethod]
        public void CountsHowEachTableIsRead_AndAddsUpItsCostAndRuntime()
        {
            var plan = Plan(
                ActualStatement(1, 10, string.Format(MissingOwnerIndex, 40),
                    $"""
                     <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="10">
                       <OutputList />
                       <NestedLoops Optimized="false">
                         {Read(1, "Index Seek", 2, Posts + """Index="[IX_Score]" """, Runtime(0, 50, 1, 3, rowsRead: 500))}
                         {Read(2, "Clustered Index Seek", 6, Posts + """Index="[PK_Posts]" """, Runtime(0, 30, 30, 90) + Runtime(1, 20, 20, 60), lookup: true)}
                       </NestedLoops>
                     </RelOp>
                     """),
                ActualStatement(2, 10, string.Format(MissingOwnerIndex, 75),
                    Read(0, "Clustered Index Scan", 10, Users + """Index="[PK_Users]" """, Runtime(0, 1000, 1, 40))));

            var tables = PlanTables.In(plan);
            var posts = tables.Single(t => t.Name == "Posts");
            var users = tables.Single(t => t.Name == "Users");

            Assert.AreEqual((1, 0, 1, 0), (posts.Seeks, posts.Scans, posts.Lookups, posts.Writes));
            Assert.AreEqual((0, 1, 0, 0), (users.Seeks, users.Scans, users.Lookups, users.Writes));

            Assert.AreEqual(0.4, posts.CostPercent, 1e-9, "8 of the plan's 20");
            Assert.AreEqual(0.5, users.CostPercent, 1e-9);

            Assert.IsTrue(posts.HasRuntime);
            Assert.AreEqual(51L, posts.Executions);
            Assert.AreEqual(550L, posts.RowsRead, "rows read where the plan has them, rows returned where it doesn't");
            Assert.AreEqual(153L, posts.LogicalReads);

            var lookup = posts.IndexAccess.Single(a => a.Access == PlanTableAccess.Lookup);
            Assert.AreEqual(("PK_Posts", 1, 50L, 150L), (lookup.Index, lookup.Operators, lookup.Executions, lookup.LogicalReads));
            Assert.AreEqual("IX_Score", posts.IndexAccess.Single(a => a.Access == PlanTableAccess.Seek).Index);

            var lines = posts.DescribeAccess().Split(System.Environment.NewLine);
            Assert.AreEqual(2, lines.Length);
            Assert.AreEqual($"IX_Score: Index Seek - 1 execution, {500:N0} rows read, 3 logical reads", lines[0]);
            Assert.AreEqual($"PK_Posts: Key Lookup - 50 executions, 50 rows read, {150:N0} logical reads", lines[1]);

            var missing = posts.MissingIndexes.Single();
            Assert.AreEqual(75, missing.Impact, "the same suggestion from two statements is listed once, with the higher impact");
            Assert.AreEqual(0, users.MissingIndexes.Count);
        }

        [TestMethod]
        public void ForOneStatement_ListsItsTablesOnly_WithCostSharesOfThatStatement()
        {
            var plan = Plan(
                ActualStatement(1, 10, string.Format(MissingOwnerIndex, 40),
                    Read(0, "Clustered Index Scan", 10, Posts + """Index="[PK_Posts]" """, Runtime(0, 10, 1, 5))),
                ActualStatement(2, 30, "",
                    Read(0, "Clustered Index Scan", 30, Users + """Index="[PK_Users]" """, Runtime(0, 10, 1, 5))));

            var first = PlanTables.In(plan.Statements[0]);
            Assert.AreEqual("SO.dbo.Posts", first.Single().QualifiedName);
            Assert.AreEqual(1.0, first.Single().CostPercent, 1e-9, "all of the statement's cost");
            Assert.AreEqual(1, first.Single().MissingIndexes.Count);

            var second = PlanTables.In(plan.Statements[1]).Single();
            Assert.AreEqual("SO.dbo.Users", second.QualifiedName);
            Assert.AreEqual(0, second.MissingIndexes.Count, "the other statement's suggestion isn't for this one");

            Assert.AreEqual(0.25, PlanTables.In(plan).Single(t => t.Name == "Posts").CostPercent, 1e-9, "10 of the plan's 40");
        }

        [TestMethod]
        public void EstimatedPlan_HasNoRuntimeTotals()
        {
            var plan = Plan(Statement(1, Scan(0, "Clustered Index Scan", "IndexScan", Posts + """Index="[PK_Posts]" """)));

            var posts = PlanTables.In(plan).Single();
            Assert.IsFalse(posts.HasRuntime);
            Assert.IsNull(posts.Executions);
            Assert.IsNull(posts.RowsRead);
            Assert.IsNull(posts.LogicalReads);
            Assert.AreEqual(1, posts.Scans);
            Assert.AreEqual(1.0, posts.CostPercent, 1e-9);
        }

        [TestMethod]
        public void CountsWrites()
        {
            var plan = Plan(Statement(1,
                $"""
                 <RelOp NodeId="0" PhysicalOp="Clustered Index Insert" LogicalOp="Insert" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                   <OutputList />
                   <Update><Object {Posts} Index="[PK_Posts]" /><Object {Posts} Index="[IX_Score]" />
                   <RelOp NodeId="1" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="0"><OutputList /><ConstantScan /></RelOp>
                   </Update>
                 </RelOp>
                 """));

            var posts = PlanTables.In(plan).Single();
            Assert.AreEqual(1, posts.Writes);
            Assert.AreEqual("PK_Posts", posts.IndexAccess.Single(a => a.Access == PlanTableAccess.Write).Index, "the figures go to the first index it maintains");
        }

        [TestMethod]
        public void Heap_HasNoIndexes()
        {
            var plan = Plan(Statement(1, Scan(0, "Table Scan", "TableScan", """Database="[SO]" Schema="[dbo]" Table="[Heap]" """)));

            var table = PlanTables.In(plan).Single();
            Assert.AreEqual(0, table.Indexes.Count);
            Assert.IsTrue(table.Matches(plan.Statements[0].Operators.First().PrimaryObject));
        }
    }
}
