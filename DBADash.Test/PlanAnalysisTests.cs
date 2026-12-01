using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using DBADash.QueryPlan;
using DBADash.QueryPlan.Model;
using DBADash.QueryStats;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.Test
{
    /// <summary>
    /// The collector's single-pass reading of a query stats plan.  The parity tests hold it to the plan viewer's
    /// parser over the viewer's own sample plans, so the grid never flags a plan the viewer then shows nothing about,
    /// or the reverse.  The inline plans cover what the samples don't have.
    /// </summary>
    [TestClass]
    public class PlanAnalysisTests
    {
        private static string[] SamplePlans() =>
            Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Plans"), "*.sqlplan");

        [TestMethod]
        public void SamplePlansAreFound()
        {
            Assert.IsTrue(SamplePlans().Length >= 20, "The plan viewer's sample plans should be copied to the test output.");
        }

        [TestMethod]
        public void MissingIndexesMatchThePlanViewer()
        {
            var checkedWithIndexes = 0;
            foreach (var file in SamplePlans())
            {
                var xml = File.ReadAllText(file);
                var analysis = PlanAnalysis.Analyse(xml);
                Assert.IsNotNull(analysis, file);

                var expected = PlanParser.Parse(xml).Statements
                    .SelectMany(s => s.MissingIndexes)
                    .Where(i => !i.IsTempTable && !(i.Table ?? "").StartsWith('@'))
                    .ToList();

                Assert.AreEqual(expected.Count, analysis.MissingIndexes.Count, Path.GetFileName(file));
                foreach (var (viewer, collector) in expected.OrderBy(i => i.Table).ThenBy(i => i.Impact)
                             .Zip(analysis.MissingIndexes.OrderBy(i => i.Table).ThenBy(i => i.Impact)))
                {
                    Assert.AreEqual(viewer.Impact, collector.Impact, 0.0001, Path.GetFileName(file));
                    Assert.AreEqual(viewer.Database, collector.Database, Path.GetFileName(file));
                    Assert.AreEqual(viewer.Schema, collector.Schema, Path.GetFileName(file));
                    Assert.AreEqual(viewer.Table, collector.Table, Path.GetFileName(file));
                    CollectionAssert.AreEquivalent(viewer.EqualityColumns.ToList(), Columns(collector.EqualityColumns), Path.GetFileName(file));
                    CollectionAssert.AreEquivalent(viewer.InequalityColumns.ToList(), Columns(collector.InequalityColumns), Path.GetFileName(file));
                    CollectionAssert.AreEquivalent(viewer.IncludedColumns.ToList(), Columns(collector.IncludedColumns), Path.GetFileName(file));
                }
                if (expected.Count > 0) checkedWithIndexes++;
            }
            Assert.IsTrue(checkedWithIndexes >= 3, "Some sample plans should have missing indexes to compare.");
        }

        [TestMethod]
        public void PlanFlagsMatchThePlanViewer()
        {
            foreach (var file in SamplePlans())
            {
                var xml = File.ReadAllText(file);
                var analysis = PlanAnalysis.Analyse(xml)!;
                var statements = PlanParser.Parse(xml).Statements;
                var operators = statements.SelectMany(s => s.Operators).ToList();
                var name = Path.GetFileName(file);

                Assert.AreEqual(operators.Any(o => o.IsLookup), analysis.HasKeyLookup, name + " key lookup");
                Assert.AreEqual(statements.Any(s => s.AllWarnings.Any(w => w.Kind == PlanWarningKind.NoJoinPredicate)),
                    analysis.HasNoJoinPredicate, name + " no join predicate");
                Assert.AreEqual(statements.Any(s => s.AllWarnings.Any(w => w.Kind == PlanWarningKind.ColumnsWithNoStatistics)),
                    analysis.HasColumnsWithNoStatistics, name + " no statistics");
                Assert.AreEqual(statements.Select(s => s.NonParallelPlanReason).FirstOrDefault(r => !string.IsNullOrEmpty(r)),
                    analysis.NonParallelPlanReason, name + " serial reason");
                Assert.AreEqual(statements.Any(s => PlanTableVariables.FunctionsIn(s).Count > 0), analysis.HasMultiStatementTvf,
                    name + " multi-statement TVF");
                var compileCpu = statements.Where(s => s.CompileCpuMs != null).Select(s => s.CompileCpuMs!.Value).ToList();
                Assert.AreEqual(compileCpu.Count == 0 ? null : compileCpu.Sum(), analysis.CompileCpuMs, name + " compile CPU");
            }
        }

        [TestMethod]
        public void BuiltInTableValuedFunctionsAreNotMultiStatement()
        {
            var analysis = PlanAnalysis.Analyse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", "StringSplit.sqlplan")))!;
            Assert.IsFalse(analysis.HasMultiStatementTvf);
            Assert.IsTrue(PlanAnalysis.Analyse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", "FunctionEstimated.sqlplan")))!.HasMultiStatementTvf);
        }

        [TestMethod]
        public void MissingIndexColumnsAreListedInColumnIdOrderAsTheDmvsGiveThem()
        {
            var analysis = PlanAnalysis.Analyse(Plan(queryPlanChildren: """
                <MissingIndexes>
                  <MissingIndexGroup Impact="87.5">
                    <MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Order]]s]">
                      <ColumnGroup Usage="EQUALITY"><Column Name="[Status]" ColumnId="7" /><Column Name="[CustomerID]" ColumnId="2" /></ColumnGroup>
                      <ColumnGroup Usage="INEQUALITY"><Column Name="[OrderDate]" ColumnId="4" /></ColumnGroup>
                      <ColumnGroup Usage="INCLUDE"><Column Name="[Total]" ColumnId="9" /><Column Name="[Notes]" ColumnId="5" /></ColumnGroup>
                    </MissingIndex>
                  </MissingIndexGroup>
                </MissingIndexes>
                """))!;

            var index = analysis.MissingIndexes.Single();
            Assert.AreEqual(87.5, index.Impact);
            Assert.AreEqual("Sales", index.Database);
            Assert.AreEqual("dbo", index.Schema);
            Assert.AreEqual("Order]s", index.Table);
            Assert.AreEqual("[CustomerID], [Status]", index.EqualityColumns);
            Assert.AreEqual("[OrderDate]", index.InequalityColumns);
            Assert.AreEqual("[Notes], [Total]", index.IncludedColumns);
            Assert.AreEqual(87.5, analysis.MaxMissingIndexImpact);
        }

        [TestMethod]
        public void TempTableAndTableVariableSuggestionsAreLeftOut()
        {
            var analysis = PlanAnalysis.Analyse(Plan(queryPlanChildren: """
                <MissingIndexes>
                  <MissingIndexGroup Impact="50">
                    <MissingIndex Database="[tempdb]" Schema="[dbo]" Table="[#Work_____________0001]">
                      <ColumnGroup Usage="EQUALITY"><Column Name="[ID]" ColumnId="1" /></ColumnGroup>
                    </MissingIndex>
                  </MissingIndexGroup>
                  <MissingIndexGroup Impact="40">
                    <MissingIndex Database="[tempdb]" Schema="[dbo]" Table="[@Work]">
                      <ColumnGroup Usage="EQUALITY"><Column Name="[ID]" ColumnId="1" /></ColumnGroup>
                    </MissingIndex>
                  </MissingIndexGroup>
                </MissingIndexes>
                """))!;

            Assert.AreEqual(0, analysis.MissingIndexes.Count);
            Assert.IsNull(analysis.MaxMissingIndexImpact);
        }

        [TestMethod]
        public void OnlyAConversionThatStopsASeekIsFlagged()
        {
            Assert.IsTrue(PlanAnalysis.Analyse(Plan(warnings: """<PlanAffectingConvert ConvertIssue="Seek Plan" Expression="CONVERT_IMPLICIT(nvarchar(20),[a].[Code],0)=[@p]" />"""))!.HasImplicitConvertSeek);
            Assert.IsFalse(PlanAnalysis.Analyse(Plan(warnings: """<PlanAffectingConvert ConvertIssue="Cardinality Estimate" Expression="CONVERT(varchar(10),[a].[ID],0)" />"""))!.HasImplicitConvertSeek);
        }

        [TestMethod]
        public void StatementAndQueryPlanAttributesAreRead()
        {
            var analysis = PlanAnalysis.Analyse(Plan(
                statementAttributes: """StatementOptmEarlyAbortReason="TimeOut" CardinalityEstimationModelVersion="150" PlanGuideName="pg_Orders" StatementSubTreeCost="12.5" """,
                queryPlanAttributes: """NonParallelPlanReason="TSQLUserDefinedFunctionsNotParallelizable" CompileTime="40" CompileCPU="35" CompileMemory="1024" UsePlan="true" """,
                scalar: """<ScalarOperator><UserDefinedFunction FunctionName="[Sales].[dbo].[fnTax]" /></ScalarOperator>"""))!;

            Assert.AreEqual("TimeOut", analysis.EarlyAbortReason);
            Assert.AreEqual(150, analysis.CardinalityEstimationModelVersion);
            Assert.AreEqual("pg_Orders", analysis.PlanGuideName);
            Assert.AreEqual(12.5, analysis.EstimatedCost);
            Assert.AreEqual("TSQLUserDefinedFunctionsNotParallelizable", analysis.NonParallelPlanReason);
            Assert.AreEqual(40, analysis.CompileTimeMs);
            Assert.AreEqual(35, analysis.CompileCpuMs);
            Assert.AreEqual(1024, analysis.CompileMemoryKB);
            Assert.IsTrue(analysis.IsForcedPlan);
            Assert.IsTrue(analysis.HasScalarUdf);
        }

        [TestMethod]
        public void TheEstimatedCostIsTheHighestStatementsNotTheBranchesAddedUp()
        {
            var analysis = PlanAnalysis.Analyse("""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtCond StatementId="1" StatementText="IF @x = 1" StatementType="COND" StatementSubTreeCost="0.5">
                      <Condition />
                      <Then><Statements><StmtSimple StatementId="2" StatementType="SELECT" StatementSubTreeCost="2" /></Statements></Then>
                      <Else><Statements><StmtSimple StatementId="3" StatementType="SELECT" StatementSubTreeCost="5" /></Statements></Else>
                    </StmtCond>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """)!;
            Assert.AreEqual(5, analysis.EstimatedCost, "Only one branch runs");
        }

        [TestMethod]
        public void AGoodEnoughPlanIsNotAnEarlyAbort()
        {
            Assert.IsNull(PlanAnalysis.Analyse(Plan(statementAttributes: """StatementOptmEarlyAbortReason="GoodEnoughPlanFound" """))!.EarlyAbortReason);
        }

        [TestMethod]
        public void SomethingThatIsNotAPlanHasNoAnalysis()
        {
            Assert.IsNull(PlanAnalysis.Analyse(null!));
            Assert.IsNull(PlanAnalysis.Analyse(""));
            Assert.IsNull(PlanAnalysis.Analyse("<not a plan"));
            Assert.IsNull(PlanAnalysis.Analyse("<root />"));
        }

        [TestMethod]
        public void TheXmlSentToTheRepositoryCarriesEverything()
        {
            var analysis = PlanAnalysis.Analyse(Plan(
                queryPlanAttributes: """CompileCPU="3" """,
                warnings: """<PlanAffectingConvert ConvertIssue="Seek Plan" Expression="x" />""",
                queryPlanChildren: """
                    <MissingIndexes><MissingIndexGroup Impact="12.25">
                      <MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                        <ColumnGroup Usage="INEQUALITY"><Column Name="[OrderDate]" ColumnId="4" /></ColumnGroup>
                      </MissingIndex>
                    </MissingIndexGroup></MissingIndexes>
                    """))!;

            var root = XElement.Parse(analysis.ToXml());
            Assert.AreEqual("PlanAnalysis", root.Name.LocalName);
            Assert.AreEqual(PlanAnalysis.CurrentVersion.ToString(), (string?)root.Attribute("Version"));
            Assert.AreEqual("1", (string?)root.Attribute("ImplicitConvertSeek"));
            Assert.AreEqual("0", (string?)root.Attribute("KeyLookup"));
            Assert.AreEqual("3", (string?)root.Attribute("CompileCPU"));
            Assert.IsNull(root.Attribute("EarlyAbortReason"), "Absent rather than empty, so the repository reads NULL.");
            var index = root.Elements("MissingIndex").Single();
            Assert.AreEqual("12.25", (string?)index.Attribute("Impact"));
            Assert.AreEqual("Orders", (string?)index.Attribute("Table"));
            Assert.AreEqual("[OrderDate]", (string?)index.Attribute("Inequality"));
            Assert.IsNull(index.Attribute("Equality"));
        }

        private static System.Collections.Generic.List<string> Columns(string? list) =>
            list == null
                ? new()
                : list.Split(", ").Select(c => c.Substring(1, c.Length - 2).Replace("]]", "]")).ToList();

        /// <summary>A one-statement estimated plan with a clustered index scan as its only operator.</summary>
        private static string Plan(string statementAttributes = "", string queryPlanAttributes = "", string queryPlanChildren = "",
            string warnings = "", string scalar = "") =>
            $"""
             <?xml version="1.0" encoding="utf-16"?>
             <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
               <BatchSequence><Batch><Statements>
                 <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" {statementAttributes}>
                   <QueryPlan {queryPlanAttributes}>
                     {(warnings.Length == 0 ? "" : "<Warnings>" + warnings + "</Warnings>")}
                     {queryPlanChildren}
                     <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                       <OutputList />
                       {(scalar.Length == 0 ? "" : "<ComputeScalar><DefinedValues><DefinedValue>" + scalar + "</DefinedValue></DefinedValues></ComputeScalar>")}
                       <IndexScan Ordered="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                     </RelOp>
                   </QueryPlan>
                 </StmtSimple>
               </Statements></Batch></BatchSequence>
             </ShowPlanXML>
             """;
    }
}
