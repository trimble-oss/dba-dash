using System;
using System.Linq;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    [TestClass]
    public class PlanParserTests
    {
        [TestMethod]
        public void Parse_ReadsDocumentLevelAttributes()
        {
            var plan = TestPlans.Load(TestPlans.KeyLookupSeek);

            Assert.AreEqual("1.539", plan.Version);
            Assert.AreEqual("16.0.4165.4", plan.Build);
            Assert.AreEqual(1, plan.Statements.Count);
        }

        [TestMethod]
        public void Parse_ReadsStatementAttributes()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);

            Assert.AreEqual(1, statement.StatementId);
            Assert.AreEqual("SELECT", statement.StatementType);
            Assert.AreEqual(0.5, statement.StatementSubTreeCost);
            Assert.AreEqual("FULL", statement.OptimisationLevel);
            Assert.AreEqual("0x1122334455667788", statement.QueryHash);
            Assert.AreEqual(true, statement.RetrievedFromCache);
            Assert.AreEqual(1, statement.DegreeOfParallelism);
            Assert.AreEqual("EstimatedDOPIsOne", statement.NonParallelPlanReason);
            Assert.IsTrue(statement.HasPlan);
            Assert.IsFalse(statement.IsActualPlan, "An estimated plan carries no runtime counters.");
        }

        [TestMethod]
        public void Parse_BuildsTheOperatorTreeWithParentsAndDepths()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);
            var root = statement.RootOperator!;

            Assert.AreEqual(PlanOperatorKind.NestedLoops, root.Kind);
            Assert.IsNull(root.Parent);
            Assert.AreEqual(0, root.Depth);
            Assert.AreEqual(2, root.Children.Count);

            // Showplan order is meaningful for a join: the first input is the outer one.
            Assert.AreEqual(1, root.Children[0].NodeId);
            Assert.AreEqual(2, root.Children[1].NodeId);

            foreach (var child in root.Children)
            {
                Assert.AreSame(root, child.Parent);
                Assert.AreEqual(1, child.Depth);
            }

            Assert.AreEqual(3, statement.Operators.Count());
        }

        [TestMethod]
        public void Parse_ClassifiesALookupSeekAsAKeyLookup()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);

            // The physical operator says Clustered Index Seek; the Lookup attribute is the only
            // thing that makes it the key lookup everyone actually goes hunting for.
            var lookup = TestPlans.Operator(statement, 2);

            Assert.AreEqual("Clustered Index Seek", lookup.PhysicalOp);
            Assert.IsTrue(lookup.IsLookup);
            Assert.AreEqual(PlanOperatorKind.KeyLookup, lookup.Kind);
            Assert.AreEqual("Key Lookup", lookup.DisplayName);

            // ...and the one without the attribute stays an ordinary seek.
            Assert.AreEqual(PlanOperatorKind.NonClusteredIndexSeek, TestPlans.Operator(statement, 1).Kind);
        }

        [TestMethod]
        public void Parse_DerivesOperatorCostFromTheSubtreeCosts()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);

            // Showplan only gives subtree costs, so the root appears to cost everything until its
            // children are subtracted: 0.5 - 0.0032886 - 0.4967114 is what is left for the join.
            var root = statement.RootOperator!;
            Assert.AreEqual(0, root.OperatorCost, 0.000001);

            var lookup = TestPlans.Operator(statement, 2);
            Assert.AreEqual(0.4967114, lookup.OperatorCost, 0.000001);
            Assert.AreEqual(0.9934228, lookup.CostPercent, 0.000001);
            Assert.AreEqual(0.9934228, lookup.SubtreeCostPercent, 0.000001);
        }

        [TestMethod]
        public void Parse_ReadsObjectsWithBracketsStripped()
        {
            var seek = TestPlans.Operator(TestPlans.Statement(TestPlans.KeyLookupSeek), 1);
            var target = seek.PrimaryObject!;

            Assert.AreEqual("Sales", target.Database);
            Assert.AreEqual("dbo", target.Schema);
            Assert.AreEqual("Orders", target.Table);
            Assert.AreEqual("IX_Orders_CustomerID", target.Index);
            Assert.AreEqual("NonClustered", target.IndexKind);
            Assert.AreEqual("o", target.Alias);

            Assert.AreEqual("Orders.IX_Orders_CustomerID AS o", target.ShortName);
            Assert.AreEqual("Sales.dbo.Orders", target.QualifiedTableName);
            Assert.AreEqual("[Sales].[dbo].[Orders].[IX_Orders_CustomerID] AS [o]", target.ToString());
        }

        [TestMethod]
        public void Parse_DescribesSeekAndResidualPredicatesSeparately()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);

            // The difference between the two is the difference between an index doing its job and an
            // index being read end to end, so they must not be merged.
            var seek = TestPlans.Operator(statement, 1);
            Assert.AreEqual("CustomerID = (42)", seek.SeekPredicate);
            Assert.IsNull(seek.Predicate);

            var lookup = TestPlans.Operator(statement, 2);
            Assert.AreEqual("OrderID = [Sales].[dbo].[Orders].[OrderID] as [o].[OrderID]", lookup.SeekPredicate);
            Assert.AreEqual("[Sales].[dbo].[Orders].[Total] as [o].[Total]>(100.)", lookup.Predicate);
        }

        [TestMethod]
        public void Parse_DescribesTheSeekOfASimpleUpdate()
        {
            // DELETE ... WHERE Code = @1 seeks within the Clustered Index Delete itself, with the
            // SeekPredicateNew straight under the SimpleUpdate rather than wrapped in SeekPredicates.
            var statement = InlinePlan.Parse("""
                <RelOp NodeId="0" PhysicalOp="Clustered Index Delete" LogicalOp="Delete" EstimateRows="1" EstimatedTotalSubtreeCost="0.01">
                  <OutputList />
                  <SimpleUpdate DMLRequestSort="0">
                    <Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" IndexKind="Clustered" Storage="RowStore" />
                    <SeekPredicateNew>
                      <SeekKeys>
                        <Prefix ScanType="EQ">
                          <RangeColumns><ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Orders]" Column="Code" /></RangeColumns>
                          <RangeExpressions><ScalarOperator ScalarString="[@1]"><Identifier><ColumnReference Column="@1" /></Identifier></ScalarOperator></RangeExpressions>
                        </Prefix>
                      </SeekKeys>
                    </SeekPredicateNew>
                  </SimpleUpdate>
                </RelOp>
                """);

            var delete = TestPlans.Operator(statement, 0);
            Assert.AreEqual("Code = [@1]", delete.SeekPredicate);
            Assert.AreEqual("Orders.PK_Orders", delete.PrimaryObject!.ShortName);
        }

        [TestMethod]
        public void Parse_DescribesWhatAnUpdateSets()
        {
            // UPDATE ... SET Amount = 10 WHERE ID = 1, as a trivial plan: the SetPredicate sits beside
            // the seek in the SimpleUpdate.
            var statement = InlinePlan.Parse("""
                <RelOp NodeId="0" PhysicalOp="Clustered Index Update" LogicalOp="Update" EstimateRows="1" EstimatedTotalSubtreeCost="0.01">
                  <OutputList />
                  <SimpleUpdate DMLRequestSort="0">
                    <Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" IndexKind="Clustered" Storage="RowStore" />
                    <SeekPredicateNew>
                      <SeekKeys>
                        <Prefix ScanType="EQ">
                          <RangeColumns><ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Orders]" Column="ID" /></RangeColumns>
                          <RangeExpressions><ScalarOperator ScalarString="(1)"><Const ConstValue="(1)" /></ScalarOperator></RangeExpressions>
                        </Prefix>
                      </SeekKeys>
                    </SeekPredicateNew>
                    <SetPredicate>
                      <ScalarOperator ScalarString="[Sales].[dbo].[Orders].[Amount] = (10.00)" />
                    </SetPredicate>
                  </SimpleUpdate>
                </RelOp>
                """);

            var update = TestPlans.Operator(statement, 0);
            Assert.AreEqual("ID = (1)", update.SeekPredicate);
            Assert.AreEqual("[Sales].[dbo].[Orders].[Amount] = (10.00)", update.SetPredicate);
            Assert.AreEqual(update.SetPredicate, update.Properties.Single(p => p.Name == "Set Predicate").Value);
        }

        [TestMethod]
        public void Parse_LabelsEachActionOfAMerge()
        {
            // A MERGE that inserts and updates has a SetPredicate for each, and they would be
            // indistinguishable without the type.
            var statement = InlinePlan.Parse(
                """
                <RelOp NodeId="0" PhysicalOp="Clustered Index Merge" LogicalOp="Merge" EstimateRows="1" EstimatedTotalSubtreeCost="0.01">
                  <OutputList />
                  <Update DMLRequestSort="0" ActionColumn="Action1004">
                    <Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" IndexKind="Clustered" Storage="RowStore" />
                    <SetPredicate SetPredicateType="Update"><ScalarOperator ScalarString="[Sales].[dbo].[Orders].[Amount] = [s].[Amount]" /></SetPredicate>
                    <SetPredicate SetPredicateType="Insert"><ScalarOperator ScalarString="[Sales].[dbo].[Orders].[ID] = [s].[ID],[Sales].[dbo].[Orders].[Amount] = [s].[Amount]" /></SetPredicate>
                """ +
                InlinePlan.Op(1, "Constant Scan", "Constant Scan", "") +
                """
                  </Update>
                </RelOp>
                """);

            Assert.AreEqual(
                "Update: [Sales].[dbo].[Orders].[Amount] = [s].[Amount]" + Environment.NewLine +
                "Insert: [Sales].[dbo].[Orders].[ID] = [s].[ID],[Sales].[dbo].[Orders].[Amount] = [s].[Amount]",
                TestPlans.Operator(statement, 0).SetPredicate);
        }

        [TestMethod]
        public void Parse_ReadsMissingIndexesAndWritesARunnableCreateStatement()
        {
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);

            Assert.AreEqual(1, statement.MissingIndexes.Count);
            var missing = statement.MissingIndexes[0];

            Assert.AreEqual(92.4, missing.Impact, 0.001);
            Assert.AreEqual("Sales.dbo.Orders", missing.QualifiedTableName);
            CollectionAssert.AreEqual(new[] { "CustomerID" }, missing.EqualityColumns.ToArray());
            CollectionAssert.AreEqual(new[] { "OrderDate" }, missing.InequalityColumns.ToArray());
            CollectionAssert.AreEqual(new[] { "Total" }, missing.IncludedColumns.ToArray());

            var create = missing.CreateStatement;

            // Equality columns lead the key, inequality columns follow, includes go in INCLUDE.
            StringAssert.Contains(create, "CREATE NONCLUSTERED INDEX [IX_Orders_CustomerID_OrderDate]");
            StringAssert.Contains(create, "ON [Sales].[dbo].[Orders] ([CustomerID], [OrderDate])");
            StringAssert.Contains(create, "INCLUDE ([Total])");
            StringAssert.EndsWith(create, ";");
        }

        [TestMethod]
        public void Parse_MatchesAMissingIndexOnATempTableToTheOperatorThatReadsIt()
        {
            // Showplan names the same temp table two ways: the operator's Object carries the name the
            // query used, the MissingIndex the 128 character name tempdb stores it under - the query's
            // name, padded with underscores, then a hex suffix.  Compared as they arrive they are two
            // different tables, and the recommendation ends up attached to no operator at all.
            var statement = TempTableStatement("#Ids");
            var missing = statement.MissingIndexes.Single();
            Assert.AreEqual("tempdb.dbo.#Ids", missing.QualifiedTableName);

            var scan = TestPlans.Operator(statement, 0);
            CollectionAssert.AreEqual(new[] { missing }, statement.MissingIndexesFor(scan).ToArray());

            // The index has to be created from the session that owns the table, by the name that
            // session knows it by, so the tempdb.dbo qualifier would only stop the script running.
            StringAssert.Contains(missing.CreateStatement, "ON [#Ids] ([Item])");
        }

        [TestMethod]
        public void Parse_MatchesATempTableWhoseNameEndsInAnUnderscore()
        {
            // The padding and the last character of this name are the same character, so the stored
            // name says nothing about where the name ends.  The operator does: #Ids_ is what the query
            // called it, and trimming the run of underscores instead would name a different table.
            var statement = TempTableStatement("#Ids_");

            Assert.AreEqual("tempdb.dbo.#Ids_", statement.MissingIndexes.Single().QualifiedTableName);
            CollectionAssert.AreEqual(
                new[] { statement.MissingIndexes[0] },
                statement.MissingIndexesFor(TestPlans.Operator(statement, 0)).ToArray());
        }

        [TestMethod]
        public void Parse_KeepsTheStoredNameOfATempTableNoOperatorReads()
        {
            // Nothing in the statement says what the query called it, so nothing is guessed: the
            // recommendation keeps the name tempdb holds it under, as it arrived.
            var stored = "#Ids" + new string('_', 112) + "0000000032AB";
            var statement = InlinePlan.Parse(MissingIndexXml(stored) + InlinePlan.Op(0, "Constant Scan", "Constant Scan", ""));

            Assert.AreEqual(stored, statement.MissingIndexes.Single().Table);
        }

        /// <summary>
        /// A statement whose one operator reads <paramref name="table"/>, and whose one missing index
        /// names that table the way tempdb stores it.
        /// </summary>
        private static PlanStatement TempTableStatement(string table)
        {
            var stored = table + new string('_', 116 - table.Length) + "0000000032AB";

            return InlinePlan.Parse(
                MissingIndexXml(stored) +
                InlinePlan.Op(0, "Table Scan", "Table Scan", "",
                    $"""<Object Database="[tempdb]" Schema="[dbo]" Table="[{table}]" IndexKind="Heap" />"""));
        }

        private static string MissingIndexXml(string table) =>
            $"""
             <MissingIndexes>
               <MissingIndexGroup Impact="99.2">
                 <MissingIndex Database="[tempdb]" Schema="[dbo]" Table="[{table}]">
                   <ColumnGroup Usage="EQUALITY"><Column Name="[Item]" ColumnId="1" /></ColumnGroup>
                 </MissingIndex>
               </MissingIndexGroup>
             </MissingIndexes>
             """;

        [TestMethod]
        public void Parse_AggregatesRuntimeCountersAcrossThreads()
        {
            var statement = TestPlans.Statement(TestPlans.ParallelSpill);
            var sort = TestPlans.Operator(statement, 1);
            var runtime = sort.Runtime!;

            // Rows, CPU and reads are summed; elapsed is the slowest thread, because the threads ran
            // at the same time and summing would report four times the wall clock.
            Assert.AreEqual(1000, runtime.ActualRows);
            Assert.AreEqual(1280, runtime.ActualCpuMs);
            Assert.AreEqual(900, runtime.ActualElapsedMs);
            Assert.AreEqual(500, runtime.ActualLogicalReads);

            // Thread 0 is the coordinator and did no work, so it is not one of the four workers.
            Assert.AreEqual(4, runtime.WorkerThreadCount);
        }

        [TestMethod]
        public void Parse_ReportsThreadSkew()
        {
            var sort = TestPlans.Operator(TestPlans.Statement(TestPlans.ParallelSpill), 1);

            // One thread took 700 of 1000 rows where an even share of four is 250: 700 / 250.
            Assert.AreEqual(2.8, sort.Runtime!.ThreadSkew!.Value, 0.0001);

            // A serial operator has nothing to compare, so there is no skew rather than a skew of 1.
            var serial = TestPlans.Operator(TestPlans.Statement(TestPlans.ParallelSpill), 0);
            Assert.IsNull(serial.Runtime!.ThreadSkew);
        }

        [TestMethod]
        public void Parse_ScalesTheEstimateByLogicalExecutionsNotThreadCount()
        {
            var statement = TestPlans.Statement(TestPlans.ParallelSpill);
            var scan = TestPlans.Operator(statement, 3);

            // Four threads, one execution each, so the operator ran once as far as the estimate is
            // concerned.  Multiplying by four instead would report every parallel operator in every
            // plan as having over-estimated by the degree of parallelism.
            Assert.AreEqual(4, scan.Runtime!.ActualExecutions);
            Assert.AreEqual(1, scan.Runtime.LogicalExecutions);
            Assert.AreEqual(100, scan.EstimateRowsAllExecutions!.Value, 0.0001);

            // 10,000 actual against 100 estimated is a hundredfold under-estimate.
            Assert.AreEqual(100, scan.RowEstimateRatio!.Value, 0.0001);
        }

        [TestMethod]
        public void Parse_ReportsRowsReadButDiscarded()
        {
            var scan = TestPlans.Operator(TestPlans.Statement(TestPlans.ParallelSpill), 3);

            // 40,000 read, 10,000 returned: the residual predicate threw away three quarters of the
            // work, which is invisible in the row count the plan draws on the arrow.
            Assert.AreEqual(40000, scan.Runtime!.ActualRowsRead);
            Assert.AreEqual(10000, scan.Runtime.ActualRows);
            Assert.AreEqual(30000, scan.RowsDiscarded);
        }

        [TestMethod]
        public void Parse_ReadsSpillWarningsWithTheirDetail()
        {
            var statement = TestPlans.Statement(TestPlans.ParallelSpill);

            var sortWarning = TestPlans.Operator(statement, 1).Warnings.Single();
            Assert.AreEqual(PlanWarningKind.SortSpill, sortWarning.Kind);
            Assert.AreEqual(PlanWarningSeverity.Critical, sortWarning.Severity);
            Assert.IsTrue(sortWarning.IsSpill);
            StringAssert.Contains(sortWarning.Detail, "8 MB");

            var hashWarning = TestPlans.Operator(statement, 2).Warnings.Single();
            Assert.AreEqual(PlanWarningKind.HashSpill, hashWarning.Kind);
            Assert.IsTrue(hashWarning.IsSpill);
        }

        [TestMethod]
        public void Parse_ReadsPlanLevelWarnings()
        {
            var plan = TestPlans.Load(TestPlans.Batch);
            var statement = plan.Statements.Single(s => s.StatementId == 2);

            var warning = statement.Warnings.Single();
            Assert.AreEqual(PlanWarningKind.NoJoinPredicate, warning.Kind);
            Assert.AreEqual(PlanWarningSeverity.Critical, warning.Severity);
        }

        [TestMethod]
        public void Parse_ReadsBatchAndMemoryGrantFigures()
        {
            var statement = TestPlans.Statement(TestPlans.ParallelSpill);

            Assert.AreEqual(4, statement.DegreeOfParallelism);
            Assert.AreEqual(9, statement.UsedThreads);
            Assert.AreEqual(8, statement.ReservedThreads);
            Assert.AreEqual(1500, statement.QueryTimeStats!.ElapsedMs);
            Assert.AreEqual(3200, statement.QueryTimeStats.CpuMs);

            var grant = statement.MemoryGrant!;
            Assert.AreEqual(8192, grant.RequestedMemoryKb);
            Assert.AreEqual(1024, grant.MaxUsedMemoryKb);
            Assert.AreEqual(25, grant.GrantWaitTimeMs);

            // An eighth of a large grant used is the number the grant warning is really about.
            Assert.AreEqual(0.125, grant.GrantUsedFraction!.Value, 0.0001);
        }

        [TestMethod]
        public void Parse_PairsCompiledAndRuntimeParameterValues()
        {
            var parameter = TestPlans.Statement(TestPlans.ParallelSpill).Parameters.Single();

            Assert.AreEqual("@CustomerID", parameter.Name);
            Assert.AreEqual("int", parameter.DataType);
            Assert.AreEqual("(1)", parameter.CompiledValue);
            Assert.AreEqual("(9999)", parameter.RuntimeValue);
            Assert.IsTrue(parameter.CompiledValueDiffers, "Compiled for one value and run with another.");
        }

        [TestMethod]
        public void Parse_OrdersWaitStatsByTimeSpent()
        {
            var waits = TestPlans.Statement(TestPlans.ParallelSpill).WaitStats;

            Assert.AreEqual(2, waits.Count);
            Assert.AreEqual("PAGEIOLATCH_SH", waits[0].WaitType);
            Assert.AreEqual(1200, waits[0].WaitTimeMs);
            Assert.AreEqual(4, waits[0].AverageWaitMs, "1,200 ms over 300 waits.");
        }

        [TestMethod]
        public void Parse_PutsTheParametersInTheStatementProperties()
        {
            var properties = TestPlans.Statement(TestPlans.ParallelSpill).Properties;

            // Where SSMS shows them: a list on the statement, each parameter with its values under it.
            var list = properties.Single(p => p.Name == "Parameter List");
            Assert.AreEqual("1", list.Value);

            var parameter = list.Children.Single();
            Assert.AreEqual("@CustomerID", parameter.Name);
            Assert.AreEqual("int", parameter.Children.Single(p => p.Name == "Data Type").Value);
            Assert.AreEqual("(1)", parameter.Children.Single(p => p.Name == "Compiled Value").Value);
            Assert.AreEqual("(9999)", parameter.Children.Single(p => p.Name == "Runtime Value").Value);
        }

        [TestMethod]
        public void Parse_PutsEveryWaitInTheStatementProperties()
        {
            var properties = TestPlans.Statement(TestPlans.ParallelSpill).Properties;

            var waits = properties.Single(p => p.Name == "Wait Stats");
            Assert.AreEqual("1,680 ms", waits.Value, "The total time spent waiting.");
            CollectionAssert.AreEqual(
                new[] { "PAGEIOLATCH_SH", "CXPACKET" },
                waits.Children.Select(w => w.Name).ToArray(),
                "Longest first, like the list they came from.");
            Assert.AreEqual("1,200 ms  (300 waits)", waits.Children[0].Value);
        }

        [TestMethod]
        public void Parse_FormatsTheOptimizerHardwareMemoryProperties()
        {
            var properties = InlinePlan.Parse(
                """<OptimizerHardwareDependentProperties EstimatedAvailableMemoryGrant="139801" EstimatedPagesCached="104850" EstimatedAvailableDegreeOfParallelism="6" MaxCompileMemory="6783216" />""" +
                InlinePlan.Op(1, "Sort", "Sort", "")).Properties;

            // Left where SSMS shows them, but in MB/GB like the memory grant.
            var optimizer = properties.Single(p => p.Name == "Optimizer Hardware Dependent Properties");
            Assert.AreEqual("136.5 MB", optimizer.Children.Single(p => p.Name == "Estimated Available Memory Grant").Value);
            Assert.AreEqual("6.47 GB", optimizer.Children.Single(p => p.Name == "Max Compile Memory").Value);
            Assert.AreEqual("104,850 (819.1 MB)", optimizer.Children.Single(p => p.Name == "Estimated Pages Cached").Value);
        }

        [TestMethod]
        public void Parse_ReadsMemoryGrantFeedback()
        {
            var statement = InlinePlan.Parse(
                """<MemoryGrantInfo SerialRequiredMemory="1024" SerialDesiredMemory="4096" IsMemoryGrantFeedbackAdjusted="Yes: Adjusting" LastRequestedMemory="2048" />""" +
                InlinePlan.Op(1, "Sort", "Sort", ""));

            Assert.AreEqual("Yes: Adjusting", statement.MemoryGrant!.IsMemoryGrantFeedbackAdjusted);
            Assert.AreEqual(2048, statement.MemoryGrant.LastRequestedMemoryKb);

            var memory = statement.Properties.Single(p => p.Name == "Memory Grant");
            Assert.AreEqual("Yes: Adjusting", memory.Children.Single(p => p.Name == "Is Memory Grant Feedback Adjusted").Value);
            Assert.AreEqual("2 MB", memory.Children.Single(p => p.Name == "Last Requested Memory").Value);
        }

        [TestMethod]
        public void Parse_LeavesOutParametersAndWaitsAPlanDoesNotHave()
        {
            var properties = TestPlans.Statement(TestPlans.KeyLookupSeek).Properties;

            Assert.IsFalse(properties.Any(p => p.Name is "Parameter List" or "Wait Stats"));
        }

        [TestMethod]
        public void Parse_FlattensNestedStatementsAndKeepsTheirNesting()
        {
            var plan = TestPlans.Load(TestPlans.Batch);

            // Three statements at the top level, plus the one inside the conditional's THEN branch.
            Assert.AreEqual(4, plan.Statements.Count);

            var nested = plan.Statements.Single(s => s.StatementId == 4);
            Assert.AreEqual(1, nested.NestingLevel, "A statement inside a branch is one level in.");
            Assert.AreEqual(0, plan.Statements[0].NestingLevel);
        }

        [TestMethod]
        public void PrimaryStatement_IsTheMostExpensiveRatherThanTheFirst()
        {
            var plan = TestPlans.Load(TestPlans.Batch);

            // A batch that starts with a few cheap statements and ends with the slow one is the
            // normal case; opening on the first would send everybody straight to the dropdown.
            Assert.AreEqual(2, plan.PrimaryStatement!.StatementId);
        }

        [TestMethod]
        public void Parse_KeepsTheOptimiserEarlyAbortReason()
        {
            var statement = TestPlans.Load(TestPlans.Batch).Statements.Single(s => s.StatementId == 2);

            Assert.AreEqual("TimeOut", statement.OptimisationEarlyAbortReason);
        }

        [TestMethod]
        public void Parse_BuildsThePropertyTree()
        {
            var lookup = TestPlans.Operator(TestPlans.Statement(TestPlans.KeyLookupSeek), 2);

            Assert.AreEqual("Physical Operation", lookup.Properties[0].Name);
            Assert.AreEqual("Clustered Index Seek", lookup.Properties[0].Value);

            // Rebinds only appear when showplan reported them, rather than as a zero on every node.
            Assert.IsTrue(lookup.Properties.Any(p => p.Name == "Estimated Rebinds"));
            Assert.IsFalse(TestPlans.Operator(TestPlans.Statement(TestPlans.KeyLookupSeek), 1)
                .Properties.Any(p => p.Name == "Estimated Rebinds"));
        }

        [TestMethod]
        public void Parse_ShowsTheDerivedOperatorCostInTheProperties()
        {
            // Operator cost is derived by subtracting the children's subtree costs, which can only
            // happen once the whole tree is parsed - so the property list has to be built after
            // that, or every operator reports a cost of zero.
            var statement = TestPlans.Statement(TestPlans.KeyLookupSeek);
            var lookup = TestPlans.Operator(statement, 2);

            var cost = lookup.Properties.Single(p => p.Name == "Estimated Operator Cost");
            Assert.AreEqual(PlanFormat.Cost(lookup.OperatorCost), cost.Value);
            Assert.AreNotEqual("0", cost.Value);
        }

        [TestMethod]
        public void EstimateRatio_SaysSoWhenNoRowsCameBack()
        {
            // "0x" reads as a typo; an operator that returned nothing should say so.
            Assert.AreEqual("no rows returned", PlanFormat.EstimateRatio(0));
            Assert.AreEqual("as estimated", PlanFormat.EstimateRatio(1.0000012));
            Assert.AreEqual("as estimated", PlanFormat.EstimateRatio(0.95));
            Assert.AreEqual("1.5x more", PlanFormat.EstimateRatio(1.5));
            Assert.AreEqual("12x more", PlanFormat.EstimateRatio(12));
            Assert.AreEqual("50x fewer", PlanFormat.EstimateRatio(0.02));
        }

        [TestMethod]
        public void Rows_RoundsFractionsToWholeRows()
        {
            // 1.046 must not read as 1,046 - the decimal point is easy to miss at plan font sizes.
            Assert.AreEqual("1", PlanFormat.Rows(1.046));
            Assert.AreEqual("2", PlanFormat.Rows(1.5));
            Assert.AreEqual("9", PlanFormat.Rows(8.7));
            Assert.AreEqual("1,046", PlanFormat.Rows(1046.4));
            Assert.AreEqual("1,234,568", PlanFormat.Rows(1_234_567.8));
            Assert.AreEqual("0", PlanFormat.Rows(0));
            // A fraction that rounds to nothing is not zero rows.
            Assert.AreEqual("<1", PlanFormat.Rows(0.3));
        }

        [TestMethod]
        public void ShortDuration_KeepsAboutThreeSignificantFigures()
        {
            Assert.AreEqual("0 ms", PlanFormat.ShortDuration(0));
            Assert.AreEqual("807 ms", PlanFormat.ShortDuration(807));
            Assert.AreEqual("1.00 s", PlanFormat.ShortDuration(1000));
            Assert.AreEqual("1.15 s", PlanFormat.ShortDuration(1154));
            Assert.AreEqual("9.99 s", PlanFormat.ShortDuration(9994));
            Assert.AreEqual("10.0 s", PlanFormat.ShortDuration(9995));
            Assert.AreEqual("59.9 s", PlanFormat.ShortDuration(59_949));
            Assert.AreEqual("1m 00s", PlanFormat.ShortDuration(60_000));
            Assert.AreEqual("3m 46s", PlanFormat.ShortDuration(225_870));
            Assert.AreEqual("1h 00m", PlanFormat.ShortDuration(3_599_600));
            Assert.AreEqual("1h 02m", PlanFormat.ShortDuration(3_720_000));
        }

        [TestMethod]
        public void Bytes_UsesTheLargestUnitThatKeepsTheNumberShort()
        {
            Assert.AreEqual("0 B", PlanFormat.Bytes(0));
            Assert.AreEqual("512 B", PlanFormat.Bytes(512));
            Assert.AreEqual("293 KB", PlanFormat.Bytes(300_000));
            Assert.AreEqual("100 MB", PlanFormat.Bytes(100d * 1024 * 1024));
            Assert.AreEqual("1.5 GB", PlanFormat.Bytes(1.5 * 1024 * 1024 * 1024));
        }

        [TestMethod]
        public void DataSize_IsRowsTimesRowSize()
        {
            var scan = TestPlans.Operator(TestPlans.Statement(TestPlans.ParallelSpill), 3);

            // Measured rows times the estimated row size: showplan never reports an actual size.
            Assert.AreEqual(10_000 * 30, scan.DataSizeForDisplay, 0.0001);
        }

        [TestMethod]
        public void Parse_NestsActualCountersUnderOneHeading()
        {
            var sort = TestPlans.Operator(TestPlans.Statement(TestPlans.ParallelSpill), 1);

            var actual = sort.Properties.Single(p => p.Name == "Actual Execution");
            Assert.IsTrue(actual.HasChildren);
            Assert.IsTrue(actual.Children.Any(c => c.Name == "Thread Skew"));

            // Per thread rows, so an uneven parallel operator can be seen rather than inferred.
            var perThread = actual.Children.Single(c => c.Name == "Rows Per Thread");
            Assert.AreEqual(5, perThread.Children.Count);
        }

        [TestMethod]
        public void Parse_AcceptsAPlanNestedInsideAnotherDocument()
        {
            // Plans reach DBA Dash wrapped in whatever the tool that produced them uses - an
            // extended events envelope, a results element, a query_plan column.
            var wrapped = "<event name=\"query_post_execution_showplan\"><data name=\"showplan_xml\"><value>" +
                          TestPlans.Xml(TestPlans.KeyLookupSeek).Replace("<?xml version=\"1.0\" encoding=\"utf-8\"?>", string.Empty) +
                          "</value></data></event>";

            var plan = PlanParser.Parse(wrapped);
            Assert.AreEqual(1, plan.Statements.Count);
        }

        [TestMethod]
        public void Parse_AcceptsAPlanWithAByteOrderMark()
        {
            var plan = PlanParser.Parse("﻿" + TestPlans.Xml(TestPlans.KeyLookupSeek));
            Assert.AreEqual(1, plan.Statements.Count);
        }

        [TestMethod]
        public void Parse_RejectsWhatIsNotAPlanWithAMessageWorthShowing()
        {
            var empty = Assert.ThrowsExactly<PlanParseException>(() => PlanParser.Parse("   "));
            StringAssert.Contains(empty.Message, "empty");

            var malformed = Assert.ThrowsExactly<PlanParseException>(() => PlanParser.Parse("<ShowPlanXML"));
            StringAssert.Contains(malformed.Message, "not well formed");

            var wrongDocument = Assert.ThrowsExactly<PlanParseException>(() => PlanParser.Parse("<deadlock />"));
            StringAssert.Contains(wrongDocument.Message, "deadlock");
        }

        [TestMethod]
        public void TryParse_ReportsFailureWithoutThrowing()
        {
            Assert.IsFalse(PlanParser.TryParse("<deadlock />", out var none));
            Assert.IsNull(none);

            Assert.IsTrue(PlanParser.TryParse(TestPlans.Xml(TestPlans.Batch), out var plan));
            Assert.IsNotNull(plan);
        }

        [TestMethod]
        public void TryExtractShowPlanXml_LiftsAPlanOutOfItsEnvelope()
        {
            var bare = TestPlans.Xml(TestPlans.KeyLookupSeek);
            var wrapped = "<event name=\"query_post_execution_showplan\"><data name=\"showplan_xml\"><value>" +
                          bare.Replace("<?xml version=\"1.0\" encoding=\"utf-8\"?>", string.Empty) +
                          "</value></data></event>";

            Assert.IsTrue(PlanParser.TryExtractShowPlanXml(wrapped, out var extracted));
            Assert.IsNotNull(extracted);

            // What comes out is a .sqlplan another application will open: the plan and nothing above
            // it, still carrying the showplan namespace it was declared with.
            StringAssert.StartsWith(extracted, "<ShowPlanXML");
            StringAssert.Contains(extracted, "schemas.microsoft.com/sqlserver/2004/07/showplan");
            Assert.AreEqual(1, PlanParser.Parse(extracted).Statements.Count);
        }

        [TestMethod]
        public void TryExtractShowPlanXml_HandsBackABarePlanUntouched()
        {
            var bare = TestPlans.Xml(TestPlans.Batch);

            Assert.IsTrue(PlanParser.TryExtractShowPlanXml(bare, out var extracted));
            Assert.AreEqual(bare, extracted);
        }

        [TestMethod]
        public void TryExtractShowPlanXml_RefusesWhatIsNotAPlan()
        {
            Assert.IsFalse(PlanParser.TryExtractShowPlanXml("<deadlock />", out var none));
            Assert.IsNull(none);

            Assert.IsFalse(PlanParser.TryExtractShowPlanXml("<ShowPlanXML", out _));
            Assert.IsFalse(PlanParser.TryExtractShowPlanXml("   ", out _));
            Assert.IsFalse(PlanParser.TryExtractShowPlanXml(null, out _));
        }

        [TestMethod]
        public void ExtractStatementXml_HoldsOnlyThatStatement_AsAPlanInItsOwnRight()
        {
            var source = TestPlans.Xml(TestPlans.Batch);
            var plan = PlanParser.Parse(source);
            Assert.IsTrue(plan.Statements.Count > 1, "The batch sample needs several statements for this test.");

            foreach (var statement in plan.Statements)
            {
                var xml = PlanParser.ExtractStatementXml(source, statement);
                var reparsed = PlanParser.Parse(xml);

                Assert.AreEqual(statement.StatementText, reparsed.Statements[0].StatementText);
                Assert.AreEqual(statement.StatementSubTreeCost, reparsed.Statements[0].StatementSubTreeCost);
            }
        }

        [TestMethod]
        public void ExtractStatementXml_KeepsTheDocumentsVersionAndNamespace()
        {
            var source = TestPlans.Xml(TestPlans.KeyLookupSeek);
            var statement = PlanParser.Parse(source).Statements[0];

            var xml = PlanParser.ExtractStatementXml(source, statement);

            StringAssert.StartsWith(xml, "<ShowPlanXML");
            StringAssert.Contains(xml, "schemas.microsoft.com/sqlserver/2004/07/showplan");

            var original = PlanParser.Parse(source);
            var reparsed = PlanParser.Parse(xml);

            Assert.AreEqual(original.Version, reparsed.Version);
            Assert.AreEqual(original.Build, reparsed.Build);
            Assert.AreEqual(statement.StatementText, reparsed.Statements[0].StatementText);
            Assert.AreEqual(statement.Operators.Count(), reparsed.Statements[0].Operators.Count());
        }

        [TestMethod]
        public void ExtractOperatorXml_HoldsThatRelOp_WithItsChildrenReplacedByComments()
        {
            var statement = PlanParser.Parse(TestPlans.Xml(TestPlans.KeyLookupSeek)).Statements[0];
            var op = statement.Operators.First(o => o.NodeId >= 0 && o.Children.Count > 0);

            var xml = PlanParser.ExtractOperatorXml(statement, op.NodeId);
            var element = System.Xml.Linq.XElement.Parse(xml!);

            Assert.AreEqual("RelOp", element.Name.LocalName);
            Assert.AreEqual(op.NodeId.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)element.Attribute("NodeId"));
            Assert.IsFalse(element.Descendants().Any(e => e.Name.LocalName == "RelOp"));
            foreach (var child in op.Children.Where(c => c.NodeId >= 0))
            {
                StringAssert.Contains(xml, "RelOp NodeId=\"" + child.NodeId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"");
            }

            Assert.IsNull(PlanParser.ExtractOperatorXml(statement, 99999));
        }

        [TestMethod]
        public void ExtractStatementXml_OfOneStatementOfABatch_LeavesTheOthersOut()
        {
            var source = TestPlans.Xml(TestPlans.Batch);
            var plan = PlanParser.Parse(source);
            var last = plan.Statements[^1];

            var reparsed = PlanParser.Parse(PlanParser.ExtractStatementXml(source, last));

            Assert.IsTrue(reparsed.Statements.Count < plan.Statements.Count);
            Assert.AreEqual(last.StatementText, reparsed.Statements[0].StatementText);
        }

        [TestMethod]
        public void ExtractStatementXml_WorksWhenThePlanArrivedInAnEnvelope()
        {
            var bare = TestPlans.Xml(TestPlans.KeyLookupSeek);
            var wrapped = "<event name=\"x\"><data name=\"showplan_xml\"><value>" +
                          bare.Replace("<?xml version=\"1.0\" encoding=\"utf-8\"?>", string.Empty) +
                          "</value></data></event>";

            var statement = PlanParser.Parse(wrapped).Statements[0];
            var xml = PlanParser.ExtractStatementXml(wrapped, statement);

            StringAssert.StartsWith(xml, "<ShowPlanXML");
            Assert.AreEqual(1, PlanParser.Parse(xml).Statements.Count);
        }

        [TestMethod]
        public void ExtractStatementXml_OfACursorOperation_HoldsOnlyThatOperation()
        {
            static string Operation(string type, int nodeId) =>
                $"""
                 <Operation OperationType="{type}">
                   <QueryPlan>
                     <RelOp NodeId="{nodeId}" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="1" AvgRowSize="9" EstimatedTotalSubtreeCost="1"><Body /></RelOp>
                   </QueryPlan>
                 </Operation>
                 """;

            var source = $"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtCursor StatementId="1" StatementText="DECLARE c CURSOR FOR SELECT 1" StatementType="DECLARE CURSOR">
                      <CursorPlan CursorName="c">{Operation("FetchQuery", 7)}{Operation("PopulateQuery", 8)}</CursorPlan>
                    </StmtCursor>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """;

            var plan = PlanParser.Parse(source);
            var populate = plan.Statements.Single(s => s.StatementType == "PopulateQuery");

            var reparsed = PlanParser.Parse(PlanParser.ExtractStatementXml(source, populate));

            // One statement, and it is the operation that was chosen rather than the first or all.
            var only = reparsed.Statements.Single();
            Assert.AreEqual("PopulateQuery", only.StatementType);
            Assert.AreEqual(8, only.RootOperator!.NodeId);
        }

        [TestMethod]
        public void ExtractStatementXml_WithNoReadableSource_StillBuildsADocument()
        {
            var statement = PlanParser.Parse(TestPlans.Xml(TestPlans.KeyLookupSeek)).Statements[0];

            var reparsed = PlanParser.Parse(PlanParser.ExtractStatementXml(null, statement));

            Assert.AreEqual(statement.StatementText, reparsed.Statements[0].StatementText);
        }

        [TestMethod]
        public void LooksLikeExecutionPlan_AnswersWithoutParsing()
        {
            Assert.IsTrue(PlanParser.LooksLikeExecutionPlan(TestPlans.Xml(TestPlans.Batch)));
            Assert.IsFalse(PlanParser.LooksLikeExecutionPlan("SELECT 1"));
            Assert.IsFalse(PlanParser.LooksLikeExecutionPlan(null));
        }

        /// <summary>
        /// Every operator in Hugo Kornelis's Execution Plan Reference operator list
        /// (https://sqlserverfast.com/epr/operator-list/) that turns up as a RelOp, so none of them is
        /// drawn as unknown.  Hash Match and Parallelism are classified by their logical operator and
        /// covered elsewhere; the language elements, COND and Result are statement types rather than
        /// operators, and name the statement's root.
        /// </summary>
        [TestMethod]
        public void Classify_KnowsEveryOperatorInTheExecutionPlanReference()
        {
            string[] operators =
            [
                "Adaptive Join", "Assert", "Batch Hash Table Build", "Bitmap",
                "Clustered Index Delete", "Clustered Index Insert", "Clustered Index Merge",
                "Clustered Index Scan", "Clustered Index Seek", "Clustered Index Update", "Collapse",
                "Columnstore Index Delete", "Columnstore Index Insert", "Columnstore Index Merge",
                "Columnstore Index Scan", "Columnstore Index Update", "Compute Scalar", "Concatenation",
                "Constant Scan", "Deleted Scan", "Filter", "Foreign Key References Check",
                "Index Delete", "Index Insert", "Index Scan", "Index Seek", "Index Spool", "Index Update",
                "Inserted Scan", "JSON Index Delete", "JSON Index Insert", "JSON Index Seek",
                "JSON Index Update", "Key Lookup", "Merge Interval", "Merge Join", "Nested Loops",
                "Online Index Insert", "Parameter Table Scan", "Put", "Remote Delete", "Remote Insert",
                "Remote Query", "Remote Scan", "Remote Update", "RID Lookup", "Row Count Spool",
                "Segment", "Sequence", "Sequence Project", "Sort", "Split", "Stream Aggregate", "Switch",
                "Table Delete", "Table Insert", "Table Merge", "Table Scan", "Table Spool", "Table Update",
                "Table Valued Function", "Table-valued function", "Top", "UDX", "Window Aggregate",
                "Window Spool",

                // Cursor types, in the plan as operators under a cursor's statement.
                "Dynamic", "Fast Forward", "Fetch Query", "Keyset", "Population Query", "Snapshot"
            ];

            var unknown = operators
                .Where(op => PlanOperatorClassifier.Classify(op, op) == PlanOperatorKind.Unknown)
                .ToList();

            Assert.AreEqual(0, unknown.Count, "Drawn as unknown: " + string.Join(", ", unknown));
        }

        [TestMethod]
        public void OperatorNames_KeepThePlansNameWhereAKindCoversSeveral()
        {
            // The kind picks the icon; the caption stays what the plan said.
            Assert.AreEqual("JSON Index Seek", PlanOperatorNames.For(PlanOperatorClassifier.Classify("JSON Index Seek", "Index Seek"), "JSON Index Seek"));
            Assert.AreEqual("Batch Hash Table Build", PlanOperatorNames.For(PlanOperatorClassifier.Classify("Batch Hash Table Build", null), "Batch Hash Table Build"));
            Assert.AreEqual("Foreign Key References Check", PlanOperatorNames.For(PlanOperatorClassifier.Classify("Foreign Key References Check", null), "Foreign Key References Check"));
            Assert.AreEqual("Index Seek", PlanOperatorNames.For(PlanOperatorClassifier.Classify("Index Seek", "Index Seek"), "Index Seek"));
        }

        [TestMethod]
        public void Classify_FallsBackRatherThanThrowingOnAnUnknownOperator()
        {
            // New physical operators arrive with every release, and a plan containing one is still
            // worth drawing.
            Assert.AreEqual(
                PlanOperatorKind.Unknown,
                PlanOperatorClassifier.Classify("Quantum Entanglement Join", "Inner Join"));

            Assert.AreEqual(
                PlanOperatorCategory.Other,
                PlanOperatorClassifier.CategoryOf(PlanOperatorKind.Unknown));
        }

        [TestMethod]
        public void Classify_SplitsHashMatchByWhatItIsDoing()
        {
            Assert.AreEqual(
                PlanOperatorKind.HashMatchJoin,
                PlanOperatorClassifier.Classify("Hash Match", "Inner Join"));

            Assert.AreEqual(
                PlanOperatorKind.HashMatchAggregate,
                PlanOperatorClassifier.Classify("Hash Match", "Partial Aggregate"));

            Assert.AreEqual(
                PlanOperatorCategory.Join,
                PlanOperatorClassifier.CategoryOf(PlanOperatorKind.HashMatchJoin));

            Assert.AreEqual(
                PlanOperatorCategory.Transform,
                PlanOperatorClassifier.CategoryOf(PlanOperatorKind.HashMatchAggregate));
        }

        [TestMethod]
        public void Classify_NamesWhichExchangeAParallelismOperatorIs()
        {
            Assert.AreEqual(
                PlanOperatorKind.GatherStreams,
                PlanOperatorClassifier.Classify("Parallelism", "Gather Streams"));

            Assert.AreEqual(
                PlanOperatorKind.RepartitionStreams,
                PlanOperatorClassifier.Classify("Parallelism", "Repartition Streams"));

            Assert.AreEqual(
                PlanOperatorKind.DistributeStreams,
                PlanOperatorClassifier.Classify("Parallelism", "Distribute Streams"));
        }

        [TestMethod]
        public void AllWarnings_PutsTheWorstFirst()
        {
            var statement = TestPlans.Statement(TestPlans.ParallelSpill);
            var warnings = statement.AllWarnings.ToList();

            Assert.AreEqual(2, warnings.Count);
            Assert.IsTrue(warnings.All(w => w.Severity == PlanWarningSeverity.Critical));
        }
    }
}
