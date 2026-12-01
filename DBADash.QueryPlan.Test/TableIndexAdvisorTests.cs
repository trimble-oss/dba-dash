using System.Collections.Generic;
using System.Linq;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>The plan's missing index suggestions weighed against the indexes a table has - see <see cref="TableIndexAdvisor"/>.</summary>
    [TestClass]
    public class TableIndexAdvisorTests
    {
        private static TableColumn Column(string name, string type = "int", int? length = null) => new() { Name = name, TypeName = type, Length = length };

        /// <summary>dbo.Orders: clustered on OrderID, with a few nonclustered indexes the tests add.</summary>
        private static TableDefinitionModel Orders(params TableIndex[] indexes) => new("dbo", "Orders",
            [
                Column("OrderID"), Column("CustomerID"), Column("Status", "nvarchar", 20), Column("OrderDate", "datetime2"),
                Column("Amount", "decimal"), Column("ShipCity", "nvarchar", 200), Column("Notes", "nvarchar", -1), Column("Code", "char", 1000),
                Column("Code2", "char", 1000)
            ],
            new[] { Index("PK_Orders", ["OrderID"], clustered: true, primaryKey: true) }.Concat(indexes).ToList());

        private static TableIndex Index(string name, string[] keys, string[]? included = null, bool clustered = false, bool primaryKey = false,
            bool unique = false, string? filter = null, bool disabled = false, string[]? options = null, string? storage = null) => new()
        {
            Name = name,
            Keys = keys.Select(k => new IndexKeyColumn(k)).ToList(),
            Included = included ?? [],
            IsClustered = clustered,
            IsPrimaryKey = primaryKey,
            IsConstraint = primaryKey,
            IsUnique = unique || primaryKey,
            Filter = filter,
            IsDisabled = disabled,
            Options = options ?? [],
            Storage = storage
        };

        private static PlanMissingIndex Missing(string[] equality, string[]? inequality = null, string[]? included = null, double impact = 50) => new()
        {
            Impact = impact,
            Database = "Sales",
            Schema = "dbo",
            Table = "Orders",
            EqualityColumns = equality,
            InequalityColumns = inequality ?? [],
            IncludedColumns = included ?? []
        };

        private static IReadOnlyList<IndexAdviceFinding> Findings(TableDefinitionModel definition, PlanMissingIndex index, double? rows = null) =>
            TableIndexAdvisor.Advise([index], definition, rows).Suggestions.Single().Findings;

        private static IndexAdviceFinding Single(IReadOnlyList<IndexAdviceFinding> findings, IndexAdviceKind kind) =>
            findings.Single(f => f.Kind == kind);

        [TestMethod]
        public void Covered_ByAnIndexWithTheEqualityColumnsInAnotherOrder()
        {
            // Equality columns come in table order, not selectivity order: (Status, CustomerID) seeks as well as the suggestion.
            var definition = Orders(Index("IX_Status_Customer", ["Status", "CustomerID"], ["Amount"]));
            var findings = Findings(definition, Missing(["CustomerID", "Status"], included: ["Amount"]));

            var covered = Single(findings, IndexAdviceKind.AlreadyCovered);
            StringAssert.Contains(covered.Text, "IX_Status_Customer");
            StringAssert.Contains(covered.Text, "newer than the plan");
            Assert.IsFalse(findings.Any(f => f.Kind is IndexAdviceKind.WidenExisting or IndexAdviceKind.ReplaceExisting));
        }

        [TestMethod]
        public void Covered_CountsTheClusteringKeyANonclusteredIndexCarries()
        {
            var findings = Findings(Orders(Index("IX_Customer", ["CustomerID"])), Missing(["CustomerID"], included: ["OrderID"]));
            Assert.AreEqual(IndexAdviceKind.AlreadyCovered, findings.First().Kind);
        }

        [TestMethod]
        public void Covered_ButDisabledOrFiltered_SaysWhy()
        {
            var disabled = Findings(Orders(Index("IX_Customer", ["CustomerID"], disabled: true)), Missing(["CustomerID"]));
            StringAssert.Contains(Single(disabled, IndexAdviceKind.AlreadyCovered).Text, "disabled");

            var filtered = Findings(Orders(Index("IX_Customer", ["CustomerID"], filter: "([Status]=N'Open')")), Missing(["CustomerID"]));
            var text = Single(filtered, IndexAdviceKind.AlreadyCovered).Text;
            StringAssert.Contains(text, "it is filtered on Status");
            StringAssert.Contains(text, "parameter");
            Assert.IsFalse(text.Contains("Open"), "The filter isn't quoted: the advice goes to an AI provider as it is, so it holds no literals.");
        }

        [TestMethod]
        public void Widen_AnIndexWithTheKeys_KeepingItsOptionsAndStorage()
        {
            var definition = Orders(Index("IX_Customer", ["CustomerID"], ["OrderDate"],
                options: ["PAD_INDEX = OFF", "DROP_EXISTING = OFF", "DATA_COMPRESSION = PAGE"], storage: "[PRIMARY]"));
            var finding = Single(Findings(definition, Missing(["CustomerID"], included: ["Amount", "Status"])), IndexAdviceKind.WidenExisting);

            StringAssert.Contains(finding.Text, "lacks only Amount, Status");
            Assert.AreEqual(
                "USE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Customer]\n" +
                "    ON [dbo].[Orders] ([CustomerID])\n" +
                "    INCLUDE ([OrderDate], [Amount], [Status])\n" +
                "    WITH (PAD_INDEX = OFF, DATA_COMPRESSION = PAGE, DROP_EXISTING = ON)\n" +
                "    ON [PRIMARY];",
                finding.Script);
        }

        [TestMethod]
        public void Widen_PicksTheIndexNeedingFewestColumns()
        {
            var definition = Orders(Index("IX_A", ["CustomerID"]), Index("IX_B", ["CustomerID"], ["Amount"]));
            var finding = Single(Findings(definition, Missing(["CustomerID"], included: ["Amount", "Status"])), IndexAdviceKind.WidenExisting);
            StringAssert.StartsWith(finding.Text, "IX_B");
        }

        [TestMethod]
        public void Widen_CountsTheColumnsItLacks_WhenThereAreMany()
        {
            var wide = Single(Findings(Orders(Index("IX_Customer", ["CustomerID"])),
                Missing(["CustomerID"], included: ["Status", "OrderDate", "Amount", "ShipCity", "Notes", "Code", "Code2"])), IndexAdviceKind.WidenExisting);
            StringAssert.Contains(wide.Text, "already seeks on these columns and lacks 7 of the 8 columns this query wants:");

            var few = Single(Findings(Orders(Index("IX_Customer", ["CustomerID"])), Missing(["CustomerID"], included: ["Status", "Amount"])),
                IndexAdviceKind.WidenExisting);
            StringAssert.Contains(few.Text, "lacks only Status, Amount:");
        }

        [TestMethod]
        public void Widen_NotOffered_ForAConstraintOrAFilteredIndex()
        {
            var definition = new TableDefinitionModel("dbo", "Orders", [Column("OrderID"), Column("Amount", "decimal")],
                [Index("PK_Orders", ["OrderID"], primaryKey: true)]);
            var constraint = Single(Findings(definition, Missing(["OrderID"], included: ["Amount"])), IndexAdviceKind.WidenExisting);
            Assert.IsNull(constraint.Script);
            StringAssert.Contains(constraint.Text, "primary key");

            var filtered = Single(Findings(Orders(Index("IX_Customer", ["CustomerID"], filter: "([Status]=N'Open')")),
                Missing(["CustomerID"], included: ["Amount"])), IndexAdviceKind.WidenExisting);
            Assert.IsNull(filtered.Script);
            Assert.IsTrue(filtered.IsWarning);
        }

        [TestMethod]
        public void Replace_AnIndexKeyedOnTheStartOfTheSuggestion()
        {
            var definition = Orders(Index("IX_Customer", ["CustomerID"], ["Amount"]));
            var finding = Single(Findings(definition, Missing(["CustomerID", "Status"], ["OrderDate"], ["ShipCity"])), IndexAdviceKind.ReplaceExisting);

            StringAssert.Contains(finding.Text, "(CustomerID, Status, OrderDate)");
            StringAssert.Contains(finding.Script, "[IX_Customer]");
            StringAssert.Contains(finding.Script, "([CustomerID], [Status], [OrderDate])");
            StringAssert.Contains(finding.Script, "INCLUDE ([Amount], [ShipCity])");
            StringAssert.Contains(finding.Script, "DROP_EXISTING = ON");
        }

        [TestMethod]
        public void Replace_NotOffered_ForAUniqueIndex()
        {
            var finding = Single(Findings(Orders(Index("UX_Customer", ["CustomerID"], unique: true)), Missing(["CustomerID", "Status"])),
                IndexAdviceKind.ReplaceExisting);
            Assert.IsNull(finding.Script);
            StringAssert.Contains(finding.Text, "unique");
        }

        [TestMethod]
        public void Inequality_OnlyTheColumnAfterTheEqualityColumnsSeeks()
        {
            // (CustomerID, OrderDate) seeks CustomerID = and OrderDate >; (OrderDate, CustomerID) can't serve the equality first.
            var findings = Findings(Orders(Index("IX_Customer_Date", ["CustomerID", "OrderDate"], ["Amount"])),
                Missing(["CustomerID"], ["OrderDate"], ["Amount"]));
            Assert.AreEqual(IndexAdviceKind.AlreadyCovered, findings.First().Kind);

            var reversed = Findings(Orders(Index("IX_Date_Customer", ["OrderDate", "CustomerID"])), Missing(["CustomerID"], ["OrderDate"]));
            Assert.IsFalse(reversed.Any(f => f.Kind is IndexAdviceKind.AlreadyCovered or IndexAdviceKind.WidenExisting or IndexAdviceKind.ReplaceExisting));
        }

        [TestMethod]
        public void PartialOverlap_ForAnIndexSharingOnlyTheLeadingColumn()
        {
            var findings = Findings(Orders(Index("IX_Customer_Date", ["CustomerID", "OrderDate"])), Missing(["CustomerID", "Status"]));
            var partial = Single(findings, IndexAdviceKind.PartialOverlap);
            StringAssert.Contains(partial.Text, "IX_Customer_Date");
            StringAssert.Contains(partial.Text, "starts with 1 of this suggestion's 2 equality columns");
        }

        [TestMethod]
        public void NearlyCovering_AnIndexAColumnShort_IsOfferedTheColumn()
        {
            // Seeks on CustomerID and holds Amount and OrderDate: only Status is missing.
            var definition = Orders(Index("IX_Customer_City", ["CustomerID", "ShipCity"], ["Amount", "OrderDate"]));
            var findings = Findings(definition, Missing(["CustomerID", "Status"], included: ["Amount", "OrderDate"]));

            var nearly = Single(findings, IndexAdviceKind.WidenExisting);
            Assert.IsFalse(nearly.IsWarning);
            Assert.AreEqual("Add Status to IX_Customer_City", nearly.Summary);
            StringAssert.Contains(nearly.Text, "seeks on CustomerID and holds every other column this query needs but Status.");
            StringAssert.Contains(nearly.Text, "Seeking on Status too needs a new index: putting it in this one's key ahead of ShipCity would change it");
            Assert.IsFalse(nearly.Text.Contains("passes it over"), "without the plan's reads, nothing is said of why it wasn't used");
            StringAssert.Contains(nearly.Script!, "INCLUDE ([Amount], [OrderDate], [Status])");
            Assert.IsFalse(findings.Any(f => f.Kind == IndexAdviceKind.PartialOverlap), "said as the compromise instead");
        }

        [TestMethod]
        public void AnIndexLeadingWithAnotherColumn_IsNotACandidate()
        {
            // CustomerID is in its key, behind ShipCity: re-keying it to lead with CustomerID would change it for every query
            // on ShipCity, so it's only worth a word where it explains a scan - and without the plan's reads there is none.
            var findings = Findings(Orders(Index("IX_City_Customer", ["ShipCity", "CustomerID"], ["Amount"])), Missing(["CustomerID"], included: ["Amount"]));
            Assert.IsFalse(findings.Any(f => f.Text.Contains("IX_City_Customer")));
        }

        [TestMethod]
        public void NearlyCovering_NotForAConstraintsIndex()
        {
            // A unique constraint's index can't be re-created with included columns while the constraint uses it.
            var constraint = new TableIndex
            {
                Name = "UQ_Customer_City",
                IsUnique = true,
                IsConstraint = true,
                Keys = [new IndexKeyColumn("CustomerID"), new IndexKeyColumn("ShipCity")],
                Included = ["Amount", "OrderDate"]
            };
            var findings = Findings(Orders(constraint), Missing(["CustomerID", "Status"], included: ["Amount", "OrderDate"]));
            Assert.IsFalse(findings.Any(f => f.Script?.Contains("DROP_EXISTING") == true));
        }

        [TestMethod]
        public void NearlyCovering_NotForAnIndexLackingHalfOfWhatIsWanted()
        {
            var findings = Findings(Orders(Index("IX_Customer_City", ["CustomerID", "ShipCity"])), Missing(["CustomerID", "Status"], included: ["Amount"]));
            Assert.IsFalse(findings.Any(f => f.Kind == IndexAdviceKind.WidenExisting));
            Assert.AreEqual(IndexAdviceKind.PartialOverlap, findings.First().Kind);
        }

        [TestMethod]
        public void RangeOrder_WithoutAPlan_SaysOnlyTheFirstIsSought()
        {
            var finding = Single(Findings(Orders(), Missing(["CustomerID"], ["OrderDate", "Amount"])), IndexAdviceKind.RangeOrder);
            Assert.IsFalse(finding.IsWarning);
            Assert.IsNull(finding.Script, "nothing to say which narrows more");
            StringAssert.Contains(finding.Text, "as written it seeks on OrderDate and checks Amount row by row");
            Assert.IsNull(Findings(Orders(), Missing(["CustomerID"], ["OrderDate"])).FirstOrDefault(f => f.Kind == IndexAdviceKind.RangeOrder));
        }

        [TestMethod]
        public void TheClusteredIndex_IsNeverWidenedOrReplaced()
        {
            // Keyed on OrderID: a suggestion on (OrderID, Status) shares its lead but the clustered index isn't re-keyed.
            var findings = Findings(Orders(), Missing(["OrderID", "Status"]));
            Assert.IsFalse(findings.Any(f => f.Kind is IndexAdviceKind.ReplaceExisting or IndexAdviceKind.WidenExisting));
            Assert.AreEqual(IndexAdviceKind.PartialOverlap, findings.First().Kind);
        }

        [TestMethod]
        public void Merge_SuggestionsOneIndexCanServe()
        {
            var advice = TableIndexAdvisor.Advise(
            [
                Missing(["Status"], included: ["Amount"], impact: 80),
                Missing(["CustomerID", "Status"], included: ["OrderDate"], impact: 60),
                Missing(["ShipCity"], impact: 40)
            ], Orders());

            var merge = Single(advice.Suggestions[0].Findings, IndexAdviceKind.Merge);
            StringAssert.Contains(merge.Text, "Suggestions 1 and 2 can be one index, keyed (Status, CustomerID)");
            StringAssert.Contains(merge.Script, "([Status], [CustomerID])");
            StringAssert.Contains(merge.Script, "INCLUDE ([Amount], [OrderDate])");
            StringAssert.Contains(Single(advice.Suggestions[1].Findings, IndexAdviceKind.Merge).Text, "see suggestion 1");
            Assert.IsFalse(advice.Suggestions[2].Findings.Any(f => f.Kind == IndexAdviceKind.Merge));
        }

        [TestMethod]
        public void Merge_GrowsOutOfAnExistingIndexKeyedOnItsLead()
        {
            // Suggestion 2's equality columns come in table order (Status, CustomerID); keyed CustomerID first, the combined
            // index is IX_Customer grown - three indexes become one.
            var advice = TableIndexAdvisor.Advise(
            [
                Missing(["CustomerID"], included: ["Amount"], impact: 80),
                Missing(["Status", "CustomerID"], impact: 60)
            ], Orders(Index("IX_Customer", ["CustomerID"], ["OrderDate"]), Index("UX_Customer", ["CustomerID"], unique: true)));

            var merge = Single(advice.Suggestions[0].Findings, IndexAdviceKind.Merge);
            StringAssert.Contains(merge.Text, "keyed (CustomerID, Status)");
            StringAssert.Contains(merge.Text, "IX_Customer (CustomerID) INCLUDE (OrderDate) is keyed on its leading column");
            StringAssert.Contains(merge.Text, "does the work of 3");
            StringAssert.Contains(merge.Script, "INDEX [IX_Customer]");
            StringAssert.Contains(merge.Script, "([CustomerID], [Status])");
            StringAssert.Contains(merge.Script, "INCLUDE ([OrderDate], [Amount])");
            StringAssert.Contains(merge.Script, "DROP_EXISTING = ON");
        }

        [TestMethod]
        public void Merge_WithoutADefinition_StillComparesTheSuggestions()
        {
            var advice = TableIndexAdvisor.Advise([Missing(["CustomerID"]), Missing(["CustomerID"], ["OrderDate"])], null);
            Assert.IsFalse(advice.HasDefinition);
            StringAssert.Contains(Single(advice.Suggestions[0].Findings, IndexAdviceKind.Merge).Text, "keyed (CustomerID, OrderDate)");
        }

        [TestMethod]
        public void Width_WarnsOfLargeObjectsWideColumnsAndALongKey()
        {
            var findings = Findings(Orders(), Missing(["Code", "Code2"], included: ["Notes", "ShipCity"]));
            var width = findings.Where(f => f.Kind == IndexAdviceKind.Width).Select(f => f.Text).ToList();

            Assert.IsTrue(width.Any(t => t.StartsWith(
                "Includes large-object data - Notes is nvarchar(max): the index would keep its own copy of every value, which makes it big and " +
                "makes every insert and update of it slower.  Left out of the index, it would be fetched from the table with a key lookup for " +
                "each row the seek finds - usually the better trade, unless the seek finds many rows.", System.StringComparison.Ordinal)), string.Join("\n", width));
            Assert.IsTrue(width.Any(t => t.Contains("Includes wide columns - ShipCity is nvarchar(200): up to 400 bytes")), string.Join("\n", width));
            Assert.IsTrue(width.Any(t => t.Contains("2,000 bytes") && t.Contains("1,700-byte limit")), string.Join("\n", width));
        }

        [TestMethod]
        public void Width_WarnsWhenMostOfTheTableIsCopied()
        {
            var findings = Findings(Orders(), Missing(["CustomerID"], included: ["Status", "OrderDate", "Amount", "ShipCity", "Notes", "Code"]));
            Assert.IsTrue(findings.Any(f => f.Kind == IndexAdviceKind.Width && f.Text.Contains("second copy of the table")));
        }

        [TestMethod]
        public void Width_NamesColumnsTheDefinitionDoesNotHave()
        {
            var findings = Findings(Orders(), Missing(["CustomerID"], included: ["Discount"]));
            StringAssert.Contains(Single(findings, IndexAdviceKind.Note).Text, "Discount");
        }

        [TestMethod]
        public void Size_EstimatedFromTheColumnTypesAndRows()
        {
            var advice = TableIndexAdvisor.Advise([Missing(["CustomerID"], included: ["Amount"])], Orders(), 10_000_000).Suggestions.Single();

            // int + decimal(18) + the clustering key int: 4 + 9 + 4 + 9 overhead = 26 bytes, 289 rows a page.
            Assert.IsNotNull(advice.EstimatedBytes);
            Assert.AreEqual(10_000_000 / 289d * 8192 * 1.01, advice.EstimatedBytes!.Value, 8192 * 2);
            var size = Single(advice.Findings, IndexAdviceKind.Size).Text;
            StringAssert.StartsWith(size, "Roughly 273 MB");
            StringAssert.Contains(size, "10,000,000 rows");
            StringAssert.Contains(size, "% of the size of the table's own rows");
        }

        [TestMethod]
        public void Size_NotGuessedWithoutRows()
        {
            var advice = TableIndexAdvisor.Advise([Missing(["CustomerID"])], Orders()).Suggestions.Single();
            Assert.IsNull(advice.EstimatedBytes);
            Assert.IsFalse(advice.Findings.Any(f => f.Kind == IndexAdviceKind.Size));
        }

        [TestMethod]
        public void Describe_OneLineASuggestion_ItsFindingsAfter()
        {
            var lines = TableIndexAdvisor.Advise([Missing(["CustomerID"], ["OrderDate"], ["Amount"], impact: 87.25)],
                Orders(Index("IX_Customer", ["CustomerID"], ["Amount"]))).Describe();

            Assert.AreEqual("Suggestion 1 (impact 87.3%): equality (CustomerID) inequality (OrderDate) include (Amount)", lines[0]);
            StringAssert.StartsWith(lines[1], "  - Existing index: IX_Customer (CustomerID) INCLUDE (Amount) is keyed on the start");
        }

        // ---------------------------------------------------------------- from a plan

        /// <summary>A column of dbo.{table} as showplan names it in a predicate - by table, so it can be told from another's.</summary>
        private static string ColumnXml(string table, string column) =>
            $"""<ScalarOperator><Identifier><ColumnReference Database="[Sales]" Schema="[dbo]" Table="[{table}]" Column="{column}" /></Identifier></ScalarOperator>""";

        /// <summary>table.column compared with a constant.</summary>
        private static string CompareXml(string table, string column, string op = "EQ") =>
            $"""<ScalarOperator><Compare CompareOp="{op}">{ColumnXml(table, column)}<ScalarOperator><Const ConstValue="(1)" /></ScalarOperator></Compare></ScalarOperator>""";

        private const string PlanXml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="10">
                  <QueryPlan>
                    <MissingIndexes>
                      <MissingIndexGroup Impact="90"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                        <ColumnGroup Usage="EQUALITY"><Column Name="[Status]" ColumnId="3" /></ColumnGroup>
                      </MissingIndex></MissingIndexGroup>
                    </MissingIndexes>
                    <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="{rows}" TableCardinality="1000000"
                           AvgRowSize="10" EstimatedTotalSubtreeCost="10" EstimateIO="9" EstimateCPU="1">
                      <OutputList />
                      <IndexScan>
                        <Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" />
                        <Predicate>{predicate}</Predicate>
                      </IndexScan>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;

        private static PlanStatement OrdersScan(double rows, string? predicate = null) =>
            PlanParser.Parse(PlanXml.Replace("{rows}", rows.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Replace("{predicate}", predicate ?? CompareXml("Orders", "Status"))).Statements.Single();

        /// <summary>The findings on the statement's one suggestion, as every place that shows it has them.</summary>
        private static IReadOnlyList<IndexAdviceFinding> FindingsOf(PlanStatement statement, TableDefinitionModel definition) =>
            PlanIndexAdvice.For(statement, _ => definition).For(statement.MissingIndexes.Single())!.Findings;

        [TestMethod]
        public void EstimatedRows_IsTheTableCardinalityTheOptimizerCompiledFor()
        {
            Assert.AreEqual(1_000_000d, PlanTables.In(OrdersScan(400_000)).Single().EstimatedRows);
        }

        [TestMethod]
        public void Selectivity_WarnsWhenThePredicateKeepsMostOfTheTable()
        {
            var finding = Single(FindingsOf(OrdersScan(400_000), Orders()), IndexAdviceKind.Selectivity);
            Assert.IsTrue(finding.IsWarning);
            StringAssert.StartsWith(finding.Text, "Keeps 400,000 of 1,000,000 rows (40%) by estimate: a seek would still read most of the table");
        }

        [TestMethod]
        public void Selectivity_SaysWhenThePredicateIsSelective()
        {
            var finding = Single(FindingsOf(OrdersScan(200), Orders()), IndexAdviceKind.Selectivity);
            Assert.IsFalse(finding.IsWarning);
            StringAssert.Contains(finding.Text, "Keeps 200 of 1,000,000 rows (0.02%) by estimate");
            StringAssert.Contains(finding.Text, "selective");
        }

        [TestMethod]
        public void Selectivity_NotGuessedWithoutTheReadItIsFor()
        {
            // Advised on a table alone - no statement to find its reads in - there is nothing to say what its predicate keeps.
            var findings = TableIndexAdvisor.Advise(PlanTables.In(OrdersScan(200)).Single(), Orders()).Suggestions.Single().Findings;
            Assert.IsFalse(findings.Any(f => f.Kind == IndexAdviceKind.Selectivity));
        }

        // ---------------------------------------------------------------- a flag the optimizer misjudged

        /// <summary>dbo.Messages: 20 million rows, a Deleted flag, and a wide body column.</summary>
        private static TableDefinitionModel Messages() => new("dbo", "Messages",
            [Column("MessageID"), Column("SenderID"), Column("KindID"), Column("Deleted", "bit"), Column("Body", "nvarchar", 4000)],
            [Index("PK_Messages", ["MessageID"], clustered: true, primaryKey: true)]);

        /// <summary>
        /// A scan of dbo.Messages for Deleted &lt;&gt; 1 - estimated at 120 rows - returning SenderID and KindID, with
        /// whatever else the test gives it.
        /// </summary>
        private static PlanStatement MessagesScan(string rowGoal = "", string runtime = "", string? predicate = null) =>
            PlanParser.Parse($"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="10">
                      <QueryPlan>
                        <MissingIndexes>
                          <MissingIndexGroup Impact="95"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Messages]">
                            <ColumnGroup Usage="EQUALITY"><Column Name="[Deleted]" ColumnId="4" /></ColumnGroup>
                            <ColumnGroup Usage="INCLUDE"><Column Name="[SenderID]" ColumnId="2" /><Column Name="[KindID]" ColumnId="3" /></ColumnGroup>
                          </MissingIndex></MissingIndexGroup>
                        </MissingIndexes>
                        <RelOp NodeId="4" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="120" {rowGoal} TableCardinality="20000000"
                               AvgRowSize="10" EstimatedTotalSubtreeCost="10" EstimateIO="9" EstimateCPU="1">
                          <OutputList>
                            <ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Messages]" Column="SenderID" />
                            <ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Messages]" Column="KindID" />
                          </OutputList>
                          {runtime}
                          <IndexScan>
                            <Object Database="[Sales]" Schema="[dbo]" Table="[Messages]" Index="[PK_Messages]" />
                            <Predicate>{predicate ?? CompareXml("Messages", "Deleted", "NE")}</Predicate>
                          </IndexScan>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """).Statements.Single();

        private static IReadOnlyList<IndexAdviceFinding> MessageFindings(PlanStatement statement) => FindingsOf(statement, Messages());

        [TestMethod]
        public void BitOnlyKey_IsWarnedOf()
        {
            var finding = Single(MessageFindings(MessagesScan()), IndexAdviceKind.Cardinality);
            Assert.IsTrue(finding.IsWarning);
            StringAssert.Contains(finding.Text, "Keyed only on Deleted (a bit): at most two values");
            StringAssert.Contains(finding.Text, "WHERE Deleted = that value");
        }

        [TestMethod]
        public void BitOnlyKey_EstimatedSelective_IsNotTakenOnTrust()
        {
            // 120 of 20 million for Deleted <> 1: the estimate says selective, the column says it probably isn't.
            var finding = Single(MessageFindings(MessagesScan()), IndexAdviceKind.Selectivity);
            Assert.IsTrue(finding.IsWarning);
            StringAssert.Contains(finding.Text, "selective only if that value really is that rare");
            StringAssert.Contains(finding.Text, "Deleted is a bit");
            Assert.IsFalse(finding.Text.Contains("reads little"));
        }

        [TestMethod]
        public void RowGoal_TheEstimateWithoutItIsUsed()
        {
            // Under a TOP or EXISTS the plan expects to stop after 120 rows; the predicate itself matches 20 million.
            var finding = Single(MessageFindings(MessagesScan(rowGoal: "EstimateRowsWithoutRowGoal=\"19800000\"")), IndexAdviceKind.Selectivity);
            Assert.IsTrue(finding.IsWarning);
            StringAssert.Contains(finding.Text, "Keeps 19,800,000 of 20,000,000 rows (99%) by estimate without the row goal (120 with it)");
            StringAssert.Contains(finding.Text, "read most of the table");
        }

        [TestMethod]
        public void RowGoal_TheRowsItStoppedAt_AreNotTakenForTheEstimateBeingOut()
        {
            // TOP stopped the scan at 120 rows, as the plan expected under its goal: that says nothing about the predicate.
            var runtime = """<RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="120" ActualExecutions="1" /></RunTimeInformation>""";
            var findings = MessageFindings(MessagesScan(rowGoal: "EstimateRowsWithoutRowGoal=\"19800000\"", runtime: runtime))
                .Where(f => f.Kind == IndexAdviceKind.Selectivity).ToList();

            Assert.AreEqual(1, findings.Count, string.Join("\n", findings));
            Assert.IsFalse(findings[0].Text.Contains("actually"));
        }

        [TestMethod]
        public void ActualPlan_SaysTheEstimateWasOut_AndJudgesByWhatHappened()
        {
            var runtime = """<RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="19800000" ActualExecutions="1" /></RunTimeInformation>""";
            var findings = MessageFindings(MessagesScan(runtime: runtime)).Where(f => f.Kind == IndexAdviceKind.Selectivity).ToList();

            Assert.AreEqual(2, findings.Count);
            StringAssert.Contains(findings[0].Text, "; actually 19,800,000 (99%)");
            StringAssert.Contains(findings[0].Text, "read most of the table");
            StringAssert.StartsWith(findings[1].Text, "165,000 times out - 120 rows expected, 19,800,000 produced.");
            Assert.AreEqual("Estimate", findings[1].Label);
            StringAssert.Contains(findings[1].Text, "statistics on Deleted");
            Assert.IsTrue(findings[1].IsWarning);
        }

        [TestMethod]
        public void BitmapProbe_TheShareIsTheWholePredicates()
        {
            // A hash join's bitmap cuts the scan's rows on the join column: 120 says nothing about Deleted alone.
            var probe = $"""
                <ScalarOperator><Logical Operation="AND">
                  <ScalarOperator><Intrinsic FunctionName="PROBE">
                    <ScalarOperator><Identifier><ColumnReference Column="Opt_Bitmap1005" /></Identifier></ScalarOperator>
                    {ColumnXml("Messages", "SenderID")}
                  </Intrinsic></ScalarOperator>
                  {CompareXml("Messages", "Deleted", "NE")}
                </Logical></ScalarOperator>
                """;
            var findings = MessageFindings(MessagesScan(predicate: probe));
            var finding = Single(findings, IndexAdviceKind.Selectivity);

            StringAssert.Contains(finding.Text, "- but the reads also probe a hash join's bitmap, so that is the whole predicate's share");
            StringAssert.Contains(finding.Text, "not these columns' alone");
            Assert.IsFalse(finding.Text.Contains("selective"));
            StringAssert.Contains(string.Join("\n", findings), "SenderID is probed by the Clustered Index Scan (node 4)");
        }

        [TestMethod]
        public void Size_NotComparedWithATableOfMostlyGuessedWidths()
        {
            // nvarchar(4000) taken as half full is 4 KB a row of guesswork: the share of the table would be noise.
            var size = Single(MessageFindings(MessagesScan()), IndexAdviceKind.Size).Text;
            StringAssert.Contains(size, "20,000,000 rows");
            Assert.IsFalse(size.Contains("% of the size"), size);
        }

        // ---------------------------------------------------------------- one numbering wherever a suggestion is shown

        /// <summary>A statement reading Orders and Customers, with suggestions for both - Orders' best and third best.</summary>
        private static PlanStatement TwoTables() => PlanParser.Parse("""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="10">
                  <QueryPlan>
                    <MissingIndexes>
                      <MissingIndexGroup Impact="70"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                        <ColumnGroup Usage="EQUALITY"><Column Name="[CustomerID]" ColumnId="2" /><Column Name="[Status]" ColumnId="3" /></ColumnGroup>
                      </MissingIndex></MissingIndexGroup>
                      <MissingIndexGroup Impact="90"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                        <ColumnGroup Usage="EQUALITY"><Column Name="[CustomerID]" ColumnId="2" /></ColumnGroup>
                        <ColumnGroup Usage="INCLUDE"><Column Name="[Amount]" ColumnId="5" /></ColumnGroup>
                      </MissingIndex></MissingIndexGroup>
                      <MissingIndexGroup Impact="80"><MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Customers]">
                        <ColumnGroup Usage="EQUALITY"><Column Name="[Region]" ColumnId="2" /></ColumnGroup>
                      </MissingIndex></MissingIndexGroup>
                    </MissingIndexes>
                    <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="10">
                      <OutputList />
                      <NestedLoops Optimized="false">
                        <RelOp NodeId="1" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="5">
                          <OutputList /><IndexScan><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                        </RelOp>
                        <RelOp NodeId="2" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="5">
                          <OutputList /><IndexScan><Object Database="[Sales]" Schema="[dbo]" Table="[Customers]" Index="[PK_Customers]" /></IndexScan>
                        </RelOp>
                      </NestedLoops>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """).Statements.Single();

        [TestMethod]
        public void PlanAdvice_NumbersAsTheStatementListsThem_WhicheverTable()
        {
            var statement = TwoTables();
            var advice = PlanIndexAdvice.For(statement, table => table.Name == "Orders" ? Orders(Index("IX_Customer", ["CustomerID"])) : null);
            var orders = advice.ForTable(new PlanTableKey("Sales", "dbo", "Orders"));

            // Best first across the statement: Orders 90% is 1, Customers 80% is 2, Orders 70% is 3.
            CollectionAssert.AreEqual(new[] { 1, 3 }, orders.Suggestions.Select(s => s.Number).ToArray());
            Assert.AreEqual(2, advice.For(statement.MissingIndexes.Single(m => m.Table == "Customers"))!.Number);
            StringAssert.Contains(Single(orders.Suggestions[0].Findings, IndexAdviceKind.Merge).Text, "Suggestions 1 and 3 can be one index");
            Assert.IsTrue(advice.HasDefinitions);
            Assert.AreEqual(1, advice.ReaderOf(statement.MissingIndexes.Single(m => m.Impact == 90))!.NodeId);
        }

        [TestMethod]
        public void PlanAdvice_GoesIntoTheScript_WithTheAlternativesCommentedOut()
        {
            var statement = TwoTables();
            var advice = PlanIndexAdvice.For(statement, table => table.Name == "Orders" ? Orders(Index("IX_Customer", ["CustomerID"])) : null);
            var script = PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n");

            StringAssert.Contains(script, "Checked below against the table's indexes and the plan's reads - ! marks a warning.");
            StringAssert.Contains(script, "   - Existing index: IX_Customer (CustomerID) already seeks on these columns and lacks only Amount");
            StringAssert.Contains(script, "/* Instead, the existing index with the columns added:\nUSE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Customer]");
            // The suggestion's own statement still runs as it is; only the alternatives are commented out.
            StringAssert.Contains(script, "*/\nUSE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Orders_CustomerID]");

            // On its own, numbered as the tab numbers it, so "see suggestion 1" means something.
            var third = PlanScripts.MissingIndex(statement, statement.MissingIndexes.Single(m => m.Impact == 70), advice);
            StringAssert.Contains(third, "/* 3. Sales.dbo.Orders");
            StringAssert.Contains(third, "see suggestion 1");
        }

        [TestMethod]
        public void PlanAdvice_Summary_ForAGridCell()
        {
            var statement = TwoTables();
            var advice = PlanIndexAdvice.For(statement, table => table.Name == "Orders" ? Orders(Index("IX_Customer", ["CustomerID"])) : null);
            var best = advice.For(statement.MissingIndexes.Single(m => m.Impact == 90))!;

            Assert.AreEqual("Widen IX_Customer; Combine with 3 into IX_Customer", best.Summary);
            StringAssert.StartsWith(best.FullText, "- Existing index: IX_Customer (CustomerID) already seeks");
            Assert.AreEqual(string.Empty, PlanIndexAdvice.For(statement, _ => null).For(statement.MissingIndexes.Single(m => m.Table == "Customers"))!.Summary);
        }

        // ---------------------------------------------------------------- filtered indexes

        [TestMethod]
        public void AFilteredIndex_DoesNotHideOneThatCanBeWidened()
        {
            // The filtered one lacks fewer columns, but widening it wouldn't help: the other is the one to offer.
            var definition = Orders(
                Index("IX_Open", ["CustomerID"], ["Amount"], filter: "([Status]=N'Open')"),
                Index("IX_Customer", ["CustomerID"]));
            var finding = Single(Findings(definition, Missing(["CustomerID"], included: ["Amount", "ShipCity"])), IndexAdviceKind.WidenExisting);
            StringAssert.StartsWith(finding.Text, "IX_Customer");
            Assert.IsNotNull(finding.Script);

            // Nor one to re-create with a longer key, behind a filtered index that covers it.
            definition = Orders(
                Index("IX_Open", ["CustomerID", "OrderDate"], filter: "([Status]=N'Open')"),
                Index("IX_Customer", ["CustomerID"]));
            var findings = Findings(definition, Missing(["CustomerID"], ["OrderDate"]));
            StringAssert.StartsWith(Single(findings, IndexAdviceKind.ReplaceExisting).Text, "IX_Customer");
            Assert.IsFalse(findings.Any(f => f.Kind == IndexAdviceKind.AlreadyCovered));

            // With nothing to change, why the filtered one isn't used.
            findings = Findings(Orders(Index("IX_Open", ["CustomerID", "OrderDate"], filter: "([Status]=N'Open')")), Missing(["CustomerID"], ["OrderDate"]));
            StringAssert.Contains(Single(findings, IndexAdviceKind.AlreadyCovered).Text, "it is filtered on Status");
        }

        [TestMethod]
        [DataRow("EQ", true, "which this query can't match")]
        [DataRow("GE", true, "which this query can't match")]
        [DataRow("IS NOT", true, "which this query can't match")]
        [DataRow("IS", false, "it looks for rows where Status is NULL")]
        public void AFilterOnlyLeavingOutNulls_IsMetByAComparison(string comparison, bool usable, string says)
        {
            var finding = Single(FindingsOf(OrdersScan(200, CompareXml("Orders", "Status", comparison)),
                Orders(Index("IX_Status", ["Status"], filter: "([Status] IS NOT NULL)"))), IndexAdviceKind.AlreadyCovered);
            StringAssert.Contains(finding.Text, says);
            Assert.AreEqual(usable ? "Covered by IX_Status" : "Filter doesn't match IX_Status", finding.Summary);
        }

        [TestMethod]
        public void AFilterOnlyLeavingOutNulls_IsNotMetInsideAnOr()
        {
            var either = $"""<ScalarOperator><Logical Operation="OR">{CompareXml("Orders", "Status")}{CompareXml("Orders", "Amount")}</Logical></ScalarOperator>""";
            var finding = Single(FindingsOf(OrdersScan(200, either), Orders(Index("IX_Status", ["Status"], filter: "([Status] IS NOT NULL)"))),
                IndexAdviceKind.AlreadyCovered);
            StringAssert.Contains(finding.Text, "filters Status only inside an OR");
        }

        [TestMethod]
        public void AFilterOnlyLeavingOutNulls_IsKeptByTheWidenedIndex()
        {
            var definition = Orders(Index("IX_Customer", ["CustomerID"], filter: "([CustomerID] IS NOT NULL AND [Status] IS NOT NULL)"));

            // Without the plan's reads, an equality column can be an IS NULL test, so it says to check; a range can't be.
            var equality = Single(Findings(definition, Missing(["CustomerID", "Status"], included: ["Amount"])), IndexAdviceKind.ReplaceExisting);
            StringAssert.Contains(equality.Script, "WHERE ([CustomerID] IS NOT NULL AND [Status] IS NOT NULL)");
            StringAssert.Contains(equality.Text, "but not one that tests IS NULL");

            var range = Single(Findings(Orders(Index("IX_Date", ["OrderDate"], filter: "([OrderDate] IS NOT NULL)")),
                Missing([], ["OrderDate"], ["Amount"])), IndexAdviceKind.WidenExisting);
            StringAssert.Contains(range.Text, "leaves out rows where OrderDate is NULL, which this query can't match");
            Assert.IsNotNull(range.Script);

            // A column the suggestion doesn't name isn't known to be compared.
            var other = Single(Findings(definition, Missing(["CustomerID"], included: ["Amount"])), IndexAdviceKind.WidenExisting);
            Assert.IsNull(other.Script);
        }

        // ---------------------------------------------------------------- estimates and ranges

        [TestMethod]
        public void Selectivity_LessThanARow_IsNotShownAsNone() =>
            StringAssert.StartsWith(Single(FindingsOf(OrdersScan(0.2), Orders()), IndexAdviceKind.Selectivity).Text, "Keeps <1 of 1,000,000 rows");

        [TestMethod]
        public void Merge_SeeksOnTheRangeThatNarrowsMost_OrSaysWhereItDoesNot()
        {
            // CustomerID from a value, OrderDate between two: the date narrows more, though the suggestion lists it second.
            var predicate = $"""
                <ScalarOperator><Logical Operation="AND">{CompareXml("Orders", "Status")}{CompareXml("Orders", "CustomerID", "GT")}
                {CompareXml("Orders", "OrderDate", "GE")}{CompareXml("Orders", "OrderDate", "LT")}</Logical></ScalarOperator>
                """;
            var path = PlanAccessPaths.In(OrdersScan(200, predicate)).Single();
            var both = Missing(["Status"], ["CustomerID", "OrderDate"]);

            var agreed = Combined(Missing(["Status"], ["OrderDate"]));
            StringAssert.Contains(agreed.Text, "keyed (Status, OrderDate, CustomerID)");
            Assert.IsFalse(agreed.Text.Contains("trade-off"));

            // The other seeks on CustomerID, and a key has one range column: the first gives up its better one, and is told so.
            var traded = Combined(Missing(["Status"], ["CustomerID"]));
            StringAssert.Contains(traded.Text, "keyed (Status, CustomerID, OrderDate)");
            StringAssert.Contains(traded.Text, "The trade-off: suggestion 1 then seeks on CustomerID (bounded on one side) and checks OrderDate (bounded on both sides)");

            IndexAdviceFinding Combined(PlanMissingIndex other) =>
                Single(TableIndexAdvisor.Advise([both, other], Orders(), 1_000_000, m => m == both ? new PlanAccessMatch(path, [path]) : null)
                    .Suggestions[0].Findings, IndexAdviceKind.Merge);
        }

        [TestMethod]
        public void Selectivity_AFilterTestingOnlyAParameterCompiledAsNull_IsNotCalledSelective()
        {
            // "WHERE Status = 1 AND @Flag = 1": a Filter over the scan tests @Flag, through a constant expression, as showplan has it.
            const string gate = """
                <RelOp NodeId="9" PhysicalOp="Filter" LogicalOp="Filter" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="10"><OutputList />
                  <Filter StartupExpression="1">{read}<Predicate><ScalarOperator ScalarString="[@Flag]=(1)"><Identifier>
                    <ColumnReference Column="ConstExpr1002"><ScalarOperator><Compare CompareOp="EQ">
                      <ScalarOperator><Identifier><ColumnReference Column="@Flag" /></Identifier></ScalarOperator><ScalarOperator><Const ConstValue="(1)" /></ScalarOperator>
                    </Compare></ScalarOperator></ColumnReference></Identifier></ScalarOperator></Predicate></Filter></RelOp>
                <ParameterList><ColumnReference Column="@Flag" ParameterDataType="int" ParameterCompiledValue="NULL" /></ParameterList>
                """;
            var start = PlanXml.IndexOf("<RelOp", System.StringComparison.Ordinal);
            var end = PlanXml.IndexOf("</RelOp>", System.StringComparison.Ordinal) + "</RelOp>".Length;
            var xml = PlanXml[..start] + gate.Replace("{read}", PlanXml[start..end]) + PlanXml[end..];
            var statement = PlanParser.Parse(xml.Replace("{rows}", "1").Replace("{predicate}", CompareXml("Orders", "Status"))).Statements.Single();

            var finding = Single(FindingsOf(statement, Orders()), IndexAdviceKind.Selectivity);
            Assert.IsTrue(finding.IsWarning);
            StringAssert.Contains(finding.Text, "compiled with @Flag as NULL, and it is compared here");
        }

        // ---------------------------------------------------------------- names

        [TestMethod]
        public void ABracketInAName_IsEscapedInTheScript()
        {
            // Showplan doubles it, as T-SQL does: [Odd]]Name] is Odd]Name.
            var xml = PlanXml.Replace("{rows}", "200").Replace("{predicate}", CompareXml("Orders", "Status"))
                .Replace("Name=\"[Status]\"", "Name=\"[Odd]]Name]\"").Replace("Table=\"[Orders]\"", "Table=\"[Or]]ders]\"");
            var index = PlanParser.Parse(xml).Statements.Single().MissingIndexes.Single();
            Assert.AreEqual("Odd]Name", index.EqualityColumns.Single());
            Assert.AreEqual("USE [Sales];\nCREATE NONCLUSTERED INDEX [IX_Or]]ders_Odd]]Name]\n    ON [dbo].[Or]]ders] ([Odd]]Name]);", index.CreateStatement);
        }

        [TestMethod]
        public void ColumnWidths()
        {
            Assert.AreEqual(new ColumnWidth(9, false, false), Column("A", "decimal").Width);
            Assert.AreEqual(new ColumnWidth(8, false, false), Column("A", "datetime2").Width);
            Assert.AreEqual(new ColumnWidth(100, true, false), Column("A", "nvarchar", 50).Width);
            Assert.IsTrue(Column("A", "varbinary", -1).Width.IsLob);
            Assert.IsTrue(Column("A", "xml").Width.IsLob);
            Assert.IsNull(Column("A", "MyAliasType").Width.MaxBytes);
        }
    }
}
