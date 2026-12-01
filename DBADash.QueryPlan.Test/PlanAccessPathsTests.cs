using System.Collections.Generic;
using System.Linq;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADash.QueryPlan.Test
{
    /// <summary>
    /// The reads of each table instance a statement makes, grouped into access paths, and the missing index suggestions
    /// matched to them - see <see cref="PlanAccessPaths"/>.  Against actual plans captured on SQL Server; see TestPlans.
    /// </summary>
    [TestClass]
    public class PlanAccessPathsTests
    {
        private static PlanStatement Statement(string name) => TestPlans.Load(name).Statements.Last(s => s.HasPlan);

        private static PlanAccessPath Single(PlanStatement statement, string table, string? alias = null) =>
            PlanAccessPaths.In(statement).Single(p => p.Instance.Table == table && p.Instance.Alias == alias);

        private static string Nodes(PlanAccessPath path) => string.Join(",", path.Operators.Select(op => op.NodeId));

        private static string Filters(PlanAccessPath path) =>
            string.Join("; ", path.Filters.Select(f => f.Use.Role + " " + f.Use.Column.Column + "@" + f.Operator.NodeId).Distinct());

        [TestMethod]
        public void SeekAndKeyLookup_AreOnePath()
        {
            var statement = Statement(TestPlans.AccessSeekLookup);
            var path = Single(statement, "Orders");

            Assert.AreEqual("0,2,4", Nodes(path), "the seek, its lookup and the nested loops between them");
            Assert.AreEqual(4, path.Lookups.Single().NodeId);
            // The lookup's own seek is on the row locator it was handed: it finds rows rather than filtering them.
            Assert.AreEqual("SeekKey CustomerID@2; Residual Status@4", Filters(path));
            CollectionAssert.AreEquivalent(new[] { "OrderID", "Amount" }, path.Consumers.Keys.ToArray());
            Assert.AreEqual(16_040, path.ActualLookups);
        }

        [TestMethod]
        public void LookupWithAResidual_LetsThroughItsEstimateOverItsExecutions()
        {
            // The lookup's estimate is 179.109 for 16,040 lookups - for all of them, not each - so the path produces 179.
            var path = Single(Statement(TestPlans.AccessSeekLookup), "Orders");
            Assert.AreEqual(179.109, path.EstimatedRowsPerExecution, 0.01);
            Assert.AreEqual(40, path.ActualRowsPerExecution);
            Assert.AreEqual(2_000_000d, path.TableRows);
        }

        [TestMethod]
        public void IndexIntersection_IsOnePath_ItsSortIncluded()
        {
            var path = Single(Statement(TestPlans.AccessIntersection), "Orders");

            Assert.AreEqual(3, path.Intersection!.NodeId);
            Assert.AreEqual("0,3,5,6,8", Nodes(path));
            Assert.AreEqual(4, path.Intermediates.Single().NodeId, "the sort ahead of the merge join only passes rows on");
            Assert.AreEqual("SeekKey CustomerID@5; SeekKey Status@6", Filters(path));
            // The sort on OrderID is the path's own, not the plan using OrderID.
            CollectionAssert.AreEquivalent(new[] { "Amount" }, path.Consumers.Keys.ToArray());
            Assert.AreEqual(5_341.32, path.EstimatedRowsPerExecution, 0.01);
        }

        [TestMethod]
        public void HeapSeekAndRidLookup_AreOnePath()
        {
            var path = Single(Statement(TestPlans.AccessHeapRidLookup), "Events");
            Assert.AreEqual("0,2,4", Nodes(path));
            Assert.AreEqual("SeekKey Kind@2; Residual Source@4", Filters(path));
            Assert.AreEqual(285, path.ActualRowsPerExecution);
        }

        [TestMethod]
        public void LookupDrivenByAnotherTable_StaysWithItsSeek()
        {
            // Customers sits between the seek of Orders and its lookup, in the nested loops that drives the seek.
            var statement = Statement(TestPlans.AccessLoopJoinLookup);
            var orders = Single(statement, "Orders", "o");

            Assert.AreEqual("0,5,7", Nodes(orders));
            Assert.AreEqual("SeekKey CustomerID@5; Residual Status@7", Filters(orders));
            // Each of the 1,000 seeks finds 40 rows, a third of which the lookup keeps.
            Assert.AreEqual(13.32, orders.EstimatedRowsPerExecution, 0.01);
            Assert.AreEqual(12.667, orders.ActualRowsPerExecution!.Value, 0.001);

            var customers = Single(statement, "Customers", "c");
            Assert.IsTrue(customers.IsJoinedOn("CustomerID"));
        }

        [TestMethod]
        public void HashJoin_ItsColumnIsJoinedAboveTheRead()
        {
            var orders = Single(Statement(TestPlans.AccessHashJoin), "Orders", "o");

            Assert.AreEqual("Residual Deleted@2", Filters(orders));
            Assert.IsTrue(orders.IsJoinedOn("CustomerID"));
            Assert.AreEqual("joined at Hash Match (Join) (node 0)", orders.Consumers["CustomerID"].Single().Describe());
            Assert.AreEqual("returned by the statement", orders.Consumers["Amount"].Single().Describe());
        }

        [TestMethod]
        public void SelfJoin_EachAliasIsItsOwnPath_AndTheSuggestionGoesToItsRead()
        {
            var statement = Statement(TestPlans.AccessSelfJoin);
            var paths = PlanAccessPaths.In(statement);

            Assert.AreEqual(2, paths.Count);
            Assert.IsFalse(paths.Any(p => p.SharesInstance));
            Assert.AreEqual("joined at Nested Loops (node 0)", Single(statement, "Orders", "o").Consumers["ParentID"][0].Describe());

            var match = PlanAccessPaths.Match(paths, statement.MissingIndexes.Single());
            Assert.AreEqual("o", match.Path!.Instance.Alias, "Code is filtered by o's scan, not p's seek");
        }

        [TestMethod]
        public void ImplicitConversion_IsSeenOnTheColumn()
        {
            var filter = Single(Statement(TestPlans.AccessImplicitConvert), "Orders").Filters.Single();
            Assert.AreEqual("Code", filter.Use.Column.Column);
            Assert.AreEqual("CONVERT_IMPLICIT(nvarchar)", filter.Use.WrappedIn);
            Assert.IsTrue(filter.Use.IsImplicitlyConverted);
        }

        [TestMethod]
        public void SameTableTwiceWithoutAnAlias_IsAmbiguous_ButColumnsGoToTheReadBelowTheirUse()
        {
            var statement = Statement(TestPlans.AccessSameTableTwice);
            var paths = PlanAccessPaths.In(statement);

            Assert.AreEqual(2, paths.Count);
            Assert.IsTrue(paths.All(p => p.SharesInstance));

            // The average is over the subquery's read: only the read below the Stream Aggregate is used by it.
            var aggregated = paths.Where(p => p.Consumers.GetValueOrDefault("Amount")?.Any(c => c.Operator?.Kind == PlanOperatorKind.StreamAggregate) == true).ToList();
            Assert.AreEqual(1, aggregated.Count);

            foreach (var index in statement.MissingIndexes)
            {
                var match = PlanAccessPaths.Match(paths, index);
                Assert.IsTrue(match.IsAmbiguous, "nothing in the plan says which read each suggestion is for");
            }
        }

        [TestMethod]
        public void RowGoal_TheEstimateWithoutItIsTheOneUsed()
        {
            var path = Single(Statement(TestPlans.AccessRowGoal), "Orders");

            // 2,000 rows without the goal, about a tenth of them through the lookup; under the goal, 5.
            Assert.AreEqual(195.4, path.EstimatedRowsPerExecution, 0.1);
            Assert.AreEqual(4.9, path.RowGoalRowsPerExecution!.Value, 0.01);
            Assert.AreEqual(5, path.ActualRowsPerExecution);
        }

        [TestMethod]
        public void Matched_ToThePathThatHoldsItsColumns()
        {
            var statement = Statement(TestPlans.AccessSeekLookup);
            var match = PlanAccessPaths.Match(PlanAccessPaths.In(statement), statement.MissingIndexes.Single());
            Assert.AreEqual("0,2,4", Nodes(match.Path!));
        }

        // ---------------------------------------------------------------- what the advice says

        private static (MissingIndexAdvice Advice, string Script) Advise(string name)
        {
            var statement = Statement(name);
            var advice = PlanIndexAdvice.For(statement, _ => null);
            return (advice.For(statement.MissingIndexes.First())!, PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n"));
        }

        [TestMethod]
        public void Advice_SaysWhichLookupsItRemoves()
        {
            var (advice, script) = Advise(TestPlans.AccessSeekLookup);

            Assert.AreEqual("Removes 16,040 lookups", advice.Summary);
            StringAssert.Contains(advice.FullText, "- Lookup: Ran 16,040 times (estimated 16,040), fetching Amount and filtering Status - this index holds them, so the lookup goes.");
            StringAssert.Contains(advice.FullText, "- Columns: Status is filtered by the Key Lookup (node 4); CustomerID is sought by the Index Seek (node 2); Amount is returned by the statement.");
            StringAssert.Contains(advice.FullText, "- Selectivity: Keeps 179 of 2,000,000 rows (0.009%) by estimate; actually 40 (0.002%)");

            // The script lists the reads with their predicates - the lookup's own seek on the row locator left out.
            StringAssert.Contains(script, "   Would replace: Index Seek on IX_Orders_Customer (node 2), Key Lookup on PK_Orders (node 4)\n");
            StringAssert.Contains(script, "     node 2 seek: CustomerID >= (4000), CustomerID <= (4400)\n");
            StringAssert.Contains(script, "     node 4 predicate: [Status]='Rare'\n");
            Assert.IsFalse(script.Contains("node 4 seek"));
            Assert.IsFalse(script.Contains("Replaces:"), "listed once, with the predicates");
        }

        [TestMethod]
        public void Advice_NamesTheIntersection()
        {
            var (advice, _) = Advise(TestPlans.AccessIntersection);
            StringAssert.Contains(advice.FullText,
                "- Replaces: Index Seek on IX_Orders_Customer (node 5) and Index Seek on IX_Orders_Status (node 6), intersected by Merge Join (node 3), then Key Lookup on PK_Orders (node 8).");
            Assert.AreEqual("Removes 5,333 lookups", advice.Summary);
        }

        [TestMethod]
        public void Advice_WarnsOfTheImplicitConversion()
        {
            var (advice, _) = Advise(TestPlans.AccessImplicitConvert);
            var finding = advice.Findings.Single(f => f.Summary == "Implicit conversion");
            Assert.IsTrue(finding.IsWarning);
            StringAssert.StartsWith(finding.Text, "Code is compared through CONVERT_IMPLICIT(nvarchar) at Clustered Index Scan (node 1)");
        }

        [TestMethod]
        public void Advice_SaysWhereAnIncludedColumnIsJoined()
        {
            var (advice, _) = Advise(TestPlans.AccessHashJoin);
            StringAssert.Contains(advice.FullText, "CustomerID is joined at Hash Match (Join) (node 0)");
            StringAssert.Contains(advice.FullText, "a seek would still read most of the table");
        }

        [TestMethod]
        public void Advice_WhenTheReadIsAmbiguous_SaysSoAndNoMore()
        {
            var (advice, script) = Advise(TestPlans.AccessSameTableTwice);
            Assert.IsTrue(advice.Findings.Any(f => f.Summary == "Read more than once"));
            Assert.IsFalse(advice.Findings.Any(f => f.Kind is IndexAdviceKind.Selectivity or IndexAdviceKind.Replaces));
            StringAssert.Contains(script, "   Read by one of: Clustered Index Scan on PK_Orders (node 3), Clustered Index Scan on PK_Orders (node 4)\n");
        }

        /// <summary>The table of <see cref="TestPlans.AccessRangeOrder"/>, as its script reads.</summary>
        private static TableDefinitionModel Jobs() => new("dbo", "Jobs",
            [
                new TableColumn { Name = "JobCode", TypeName = "nvarchar", Length = 20, IsNullable = false },
                new TableColumn { Name = "ProjectID", TypeName = "int" },
                new TableColumn { Name = "OwnerID", TypeName = "int" },
                new TableColumn { Name = "Notes", TypeName = "nvarchar", Length = 1000 },
                new TableColumn { Name = "CreatedAt", TypeName = "datetime" },
                new TableColumn { Name = "BatchID", TypeName = "int" },
                new TableColumn { Name = "IsTemplate", TypeName = "bit" },
                new TableColumn { Name = "StageID", TypeName = "nvarchar", Length = 20 },
                new TableColumn { Name = "Archived", TypeName = "bit" },
                new TableColumn { Name = "Details", TypeName = "nvarchar", Length = 2000 }
            ],
            [
                new TableIndex { Name = "PK_Jobs", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("JobCode")] },
                new TableIndex
                {
                    Name = "IX_Jobs_StageID_IsTemplate_Archived",
                    Keys = [new IndexKeyColumn("StageID"), new IndexKeyColumn("IsTemplate"), new IndexKeyColumn("Archived")],
                    Included = ["Notes", "BatchID", "CreatedAt", "ProjectID", "OwnerID"]
                },
                new TableIndex
                {
                    Name = "IX_Jobs_BatchID_ProjectID_Archived_IsTemplate",
                    Keys = [new IndexKeyColumn("BatchID"), new IndexKeyColumn("ProjectID"), new IndexKeyColumn("Archived"), new IndexKeyColumn("IsTemplate")],
                    Included = ["StageID", "OwnerID"]
                },
                new TableIndex { Name = "IX_Jobs_IsTemplate_ProjectID", Keys = [new IndexKeyColumn("IsTemplate"), new IndexKeyColumn("ProjectID")] }
            ]);

        [TestMethod]
        public void Filters_SayHowEachColumnIsCompared()
        {
            var path = Single(Statement(TestPlans.AccessRangeOrder), "Jobs");
            var compared = path.Filters.Select(f => f.Use.Column.Column + " " + f.Use.Comparison).ToList();

            // CreatedAt >= DATEADD(...) AND CreatedAt < @Now: both ends of a range, each kept.
            CollectionAssert.IsSubsetOf(new[] { "CreatedAt GE", "CreatedAt LT", "BatchID IS", "IsTemplate EQ", "JobCode LIKE" }, compared);
            CollectionAssert.AreEqual(new[] { "@Now" }, path.NullCompiledParameters.ToArray());
        }

        [TestMethod]
        public void Comparison_IsAsIfTheColumnWereOnTheLeft()
        {
            // @from <= col is col >= @from; the operands of ISNULL aren't compared.
            var statement = InlinePlan.Parse(
                "<RelOp NodeId=\"0\" PhysicalOp=\"Filter\" LogicalOp=\"Filter\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\"><OutputList /><Filter StartupExpression=\"0\"><RelOp NodeId=\"1\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\"><OutputList /><ConstantScan /></RelOp>" +
                "<Predicate><ScalarOperator><Logical Operation=\"AND\">" +
                "<ScalarOperator><Compare CompareOp=\"LE\"><ScalarOperator><Identifier><ColumnReference Column=\"@from\" /></Identifier></ScalarOperator><ScalarOperator><Identifier><ColumnReference Table=\"[T]\" Column=\"A\" /></Identifier></ScalarOperator></Compare></ScalarOperator>" +
                "<ScalarOperator><Compare CompareOp=\"EQ\"><ScalarOperator><Identifier><ColumnReference Table=\"[T]\" Column=\"B\" /></Identifier></ScalarOperator><ScalarOperator><Intrinsic FunctionName=\"isnull\"><ScalarOperator><Identifier><ColumnReference Column=\"@b\" /></Identifier></ScalarOperator><ScalarOperator><Const ConstValue=\"(0)\" /></ScalarOperator></Intrinsic></ScalarOperator></Compare></ScalarOperator>" +
                "</Logical></ScalarOperator></Predicate></Filter></RelOp>");
            var uses = statement.Operators.Single(op => op.NodeId == 0).ColumnUses
                .ToDictionary(u => u.Column.Column!, u => u.Comparison);

            Assert.AreEqual("GE", uses["A"]);
            Assert.AreEqual("LE", uses["@from"]);
            Assert.AreEqual("EQ", uses["B"]);
            Assert.IsNull(uses["@b"], "what ISNULL hands on isn't its argument");
        }

        /// <summary>The table of <see cref="TestPlans.AccessCopiesTable"/>, as its script reads.</summary>
        private static TableDefinitionModel Tickets() => new("dbo", "Tickets",
            new[] { "TicketID", "ProjectID", "KindID", "StageID", "OwnerID", "PlaceID", "TeamID" }.Select(c => new TableColumn { Name = c, TypeName = "int" })
                .Append(new TableColumn { Name = "Title", TypeName = "nvarchar", Length = 255 })
                .Append(new TableColumn { Name = "Body", TypeName = "nvarchar", Length = -1 })
                .Append(new TableColumn { Name = "Notes", TypeName = "nvarchar", Length = -1 })
                .Append(new TableColumn { Name = "CreatedAt", TypeName = "datetimeoffset", Scale = 7 })
                .ToList(),
            [new TableIndex { Name = "PK_Tickets", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("TicketID")] }]);

        [TestMethod]
        public void Advice_ForACopyOfTheTable_IsOneWidthFinding_TheWaysOut_AndTheColumnsCounted()
        {
            var statement = Statement(TestPlans.AccessCopiesTable);
            var found = PlanIndexAdvice.For(statement, _ => Tickets()).For(statement.MissingIndexes.Single())!;

            // One width finding, naming the large and wide columns it would copy, and where the seek stands against the
            // tipping point - the narrower option isn't offered, so it says what a lookup would cost here.
            var width = found.Findings.Single(f => f.Kind == IndexAdviceKind.Width);
            StringAssert.StartsWith(width.Text,
                "Holds every one of the table's 11 columns: a second copy of the table, including large-object data (Body, Notes are " +
                "nvarchar(max)) and wide columns (Title is nvarchar(255)) - usually from a query selecting every column.");
            // About 1,200 rows of a table whose tipping point is a few hundred: past it, so lookups aren't offered as a way out.
            StringAssert.Contains(width.Text, "Selecting fewer columns may be the better trade.  Here the seek finds about 1,208 rows, past where looking rows " +
                                              "up tends to cost more than scanning (roughly ");
            StringAssert.EndsWith(width.Text, "so an index that needs lookups would likely be passed over for a scan.");
            Assert.IsFalse(found.Findings.Any(f => f.Kind == IndexAdviceKind.Narrower));

            // Clustering on ProjectID: the other way out, to weigh.
            StringAssert.StartsWith(found.Findings.Single(f => f.Kind == IndexAdviceKind.Clustering).Text,
                "Or, if most queries on dbo.Tickets filter on ProjectID, clustering the table on (ProjectID, TicketID) instead");

            // Every column returned: where four of them are joined besides is counted, not listed.
            var columns = found.Findings.Single(f => f.Label == "Columns").Text;
            StringAssert.Contains(columns, "all 10 of its columns are returned by the statement");
            StringAssert.Contains(columns, "4 of them are also joined");
            StringAssert.EndsWith(columns, " elsewhere in the plan.");
            Assert.IsFalse(columns.Contains("KindID"), columns);
        }

        [TestMethod]
        public void Narrower_ForACopyOfTheTable_IsOfferedNearerTheTippingPoint()
        {
            // About 240 rows: more than a tenth of the way to the tipping point, so not offered for an ordinary index - but this one
            // would be a second copy of the table, nvarchar(max) and all.
            var statement = Statement(TestPlans.AccessCopiesTableFewRows);
            var found = PlanIndexAdvice.For(statement, _ => Tickets()).For(statement.MissingIndexes.Single())!;

            var narrower = found.Findings.Single(f => f.Kind == IndexAdviceKind.Narrower);
            StringAssert.Contains(narrower.Text, "A seek finds about 242 rows, about 40% of the way to ");
            StringAssert.Contains(narrower.Text, "% of the way to where looking rows up tends to cost more than scanning");
            StringAssert.Contains(narrower.Text, "offered because the covering index would be a second copy of the table");

            // Only what the scan's predicate checks is kept, so rows are thrown away before they're looked up.  KindID is
            // joined above the read: the lookup fetches it anyway, so it isn't.
            StringAssert.StartsWith(narrower.Text, "Keyed alike but including only StageID, the index would be roughly ");
            StringAssert.EndsWith(narrower.Script!, "([TeamID])\n    INCLUDE ([StageID]);");

            // The width finding leaves the lookup's figures to it.
            StringAssert.EndsWith(found.Findings.Single(f => f.Kind == IndexAdviceKind.Width).Text, "The narrower option below weighs that lookup.");
        }

        /// <summary>The table of <see cref="TestPlans.AccessLookupResidual"/> and <see cref="TestPlans.AccessIntersectionResidual"/>.</summary>
        private static TableDefinitionModel TicketsIndexed()
        {
            var tickets = Tickets();
            return new TableDefinitionModel(tickets.Schema, tickets.Name, tickets.Columns,
                tickets.Indexes.Concat(new[] { "TeamID", "OwnerID", "PlaceID" }
                    .Select(c => new TableIndex { Name = "IX_Tickets_" + c, Keys = [new IndexKeyColumn(c)] })).ToList());
        }

        [TestMethod]
        public void Narrower_KeepsAColumnTheExistingLookupChecks_AfterASeek_OrAnIntersection()
        {
            // StageID is checked by the key lookup the plan does now, not the seek the suggestion is attached to: it's still
            // checked where the table is read, so the narrower index keeps it and throws rows away before looking them up.
            foreach (var (plan, keys) in new[] { (TestPlans.AccessLookupResidual, "([TeamID])"), (TestPlans.AccessIntersectionResidual, "([OwnerID], [PlaceID])") })
            {
                var statement = Statement(plan);
                var found = PlanIndexAdvice.For(statement, _ => TicketsIndexed()).For(statement.MissingIndexes.Single())!;

                var narrower = found.Findings.Single(f => f.Kind == IndexAdviceKind.Narrower);
                StringAssert.StartsWith(narrower.Text, "Keyed alike but including only StageID, the index would be roughly ", plan);
                StringAssert.EndsWith(narrower.Script!, keys + "\n    INCLUDE ([StageID]);", plan);
            }
        }

        [TestMethod]
        public void Selectivity_OfAKeyTheJoinCompares_IsWhatTheJoinKeepsForEachRow_NotWhatTheReadReturns()
        {
            // The scan returns all 12,000 teams for the nested loops join to compare Name: that's the join's work.  A seek on
            // Name would find about one team for the one row of Settings - by the join's own estimate.
            var statement = Statement(TestPlans.AccessJoinPredicate);
            var teams = new TableDefinitionModel("dbo", "Teams",
                [
                    new TableColumn { Name = "TeamID", TypeName = "int", IsNullable = false },
                    new TableColumn { Name = "Name", TypeName = "nvarchar", Length = 100, IsNullable = false },
                    new TableColumn { Name = "Region", TypeName = "nvarchar", Length = 50 }
                ],
                [new TableIndex { Name = "PK_Teams", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("TeamID")] }]);
            var found = PlanIndexAdvice.For(statement, _ => teams).For(statement.MissingIndexes.Single())!;

            var selectivity = found.Findings.Single(f => f.Kind == IndexAdviceKind.Selectivity);
            Assert.IsFalse(selectivity.IsWarning, "not a seek reading most of the table");
            Assert.AreEqual(
                "Reads 12,000 of 12,000 rows (100%) by estimate, but that isn't what a seek on Name would read: it is compared at Nested Loops " +
                "(node 0), above the read, so the read returns every row for the join to check.  Keyed on it, a seek would find about 1 row " +
                "for each row it's joined to, by the join's estimate - which expects 1 row to join.",
                selectivity.Text);
            Assert.IsTrue(found.Findings.Any(f => f.Summary == "Key for a join"), "and the join finding says why the key is for the join");
        }

        /// <summary>The table of <see cref="TestPlans.AccessFilteredIndex"/>, as its script reads.</summary>
        private static TableDefinitionModel Notices() => new("dbo", "Notices",
            [
                new TableColumn { Name = "NoticeID", TypeName = "int", IsNullable = false },
                new TableColumn { Name = "Code", TypeName = "nvarchar", Length = 30 },
                new TableColumn { Name = "Title", TypeName = "nvarchar", Length = 255 },
                new TableColumn { Name = "Body", TypeName = "nvarchar", Length = -1 },
                new TableColumn { Name = "ProjectID", TypeName = "int", IsNullable = false },
                new TableColumn { Name = "Deleted", TypeName = "bit", IsNullable = false },
                new TableColumn { Name = "IsDraft", TypeName = "bit", IsNullable = false },
                new TableColumn { Name = "CreatedAt", TypeName = "datetimeoffset", Scale = 7, IsNullable = false }
            ],
            [
                new TableIndex { Name = "PK_Notices", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("NoticeID")] },
                new TableIndex
                {
                    Name = "UQ_Notices_ProjectID_Code",
                    IsUnique = true,
                    Keys = [new IndexKeyColumn("ProjectID"), new IndexKeyColumn("Code")],
                    Filter = "([Deleted]=(0) AND [IsDraft]=(0))"
                }
            ]);

        [TestMethod]
        public void Advice_AFilteredIndexTheQueryCantMeet_IsTheReason_NotAnIndexToWiden()
        {
            var statement = Statement(TestPlans.AccessFilteredIndex);
            var found = PlanIndexAdvice.For(statement, _ => Notices()).For(statement.MissingIndexes.Single())!;
            var filtered = found.Findings.Single(f => f.Kind == IndexAdviceKind.WidenExisting);

            Assert.IsTrue(filtered.IsWarning);
            Assert.AreEqual("Filter doesn't match UQ_Notices_ProjectID_Code", filtered.Summary);
            Assert.AreEqual(
                "UQ_Notices_ProjectID_Code (ProjectID, Code) already seeks on these columns, but it is filtered on Deleted, IsDraft, and this " +
                "query can't use it: it doesn't filter IsDraft where it reads the table, and filters Deleted only inside an OR or an " +
                "expression, so the filtered index may not hold every row the query wants.  Adding the columns it lacks wouldn't change " +
                "that: the suggestion as a separate index, or a query that always meets the filter, are the choices.",
                filtered.Text);
            Assert.IsNull(filtered.Script);
            Assert.IsFalse(filtered.Text.Contains("=(0)"), "names the filter's columns, never quotes it");
        }

        /// <summary>A Filter on (A = @p OR @p IS NULL), and a Compute Scalar of CASE WHEN B &gt; @q THEN 1 END, both compiled for NULL.</summary>
        private const string OrAndCase =
            "<RelOp NodeId=\"0\" PhysicalOp=\"Filter\" LogicalOp=\"Filter\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\"><OutputList /><Filter StartupExpression=\"0\">" +
            "<RelOp NodeId=\"1\" PhysicalOp=\"Compute Scalar\" LogicalOp=\"Compute Scalar\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\"><OutputList /><ComputeScalar>" +
            "<DefinedValues><DefinedValue><ColumnReference Column=\"Expr1001\" /><ScalarOperator><IF><Condition><ScalarOperator><Compare CompareOp=\"GT\">" +
            "<ScalarOperator><Identifier><ColumnReference Table=\"[T]\" Column=\"B\" /></Identifier></ScalarOperator><ScalarOperator><Identifier><ColumnReference Column=\"@q\" /></Identifier></ScalarOperator>" +
            "</Compare></ScalarOperator></Condition><Then><ScalarOperator><Const ConstValue=\"(1)\" /></ScalarOperator></Then><Else><ScalarOperator><Const ConstValue=\"NULL\" /></ScalarOperator></Else></IF></ScalarOperator></DefinedValue></DefinedValues>" +
            "<RelOp NodeId=\"2\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\"><OutputList /><ConstantScan /></RelOp></ComputeScalar></RelOp>" +
            "<Predicate><ScalarOperator><Logical Operation=\"OR\">" +
            "<ScalarOperator><Compare CompareOp=\"EQ\"><ScalarOperator><Identifier><ColumnReference Table=\"[T]\" Column=\"A\" /></Identifier></ScalarOperator><ScalarOperator><Identifier><ColumnReference Column=\"@p\" /></Identifier></ScalarOperator></Compare></ScalarOperator>" +
            "<ScalarOperator><Compare CompareOp=\"IS\"><ScalarOperator><Identifier><ColumnReference Column=\"@p\" /></Identifier></ScalarOperator><ScalarOperator><Const ConstValue=\"NULL\" /></ScalarOperator></Compare></ScalarOperator>" +
            "</Logical></ScalarOperator></Predicate></Filter></RelOp>" +
            "<ParameterList><ColumnReference Column=\"@p\" ParameterCompiledValue=\"NULL\" /><ColumnReference Column=\"@q\" ParameterCompiledValue=\"NULL\" /></ParameterList>";

        [TestMethod]
        public void Comparison_UnderAnOr_OrInAComputedValue_DecidesNothing()
        {
            var statement = InlinePlan.Parse(OrAndCase);
            Assert.IsTrue(statement.Operators.Single(op => op.NodeId == 0).ColumnUses.All(u => u.Comparison is null),
                "under an OR neither A = @p nor @p IS NULL keeps or drops a row on its own");
            Assert.IsFalse(PlanInsights.AnalysisFor(statement).Any(i => i.Title == PlanInsights.CompiledForNullTitle),
                "a catch-all on @p, and @q only in a computed CASE, filter nothing for NULL to match");
        }

        [TestMethod]
        public void Advice_PutsTheBoundedRangeFirst_OffersTheNearlyCoveringIndex_AndDoubtsAnEstimateCompiledForNull()
        {
            var statement = Statement(TestPlans.AccessRangeOrder);
            var advice = PlanIndexAdvice.For(statement, _ => Jobs());
            var found = advice.For(statement.MissingIndexes.Single())!;
            var script = PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n");

            // The suggestion lists JobCode, a LIKE prefix, before CreatedAt, a range bounded on both sides.
            var range = found.Findings.Single(f => f.Kind == IndexAdviceKind.RangeOrder);
            Assert.IsTrue(range.IsWarning);
            StringAssert.Contains(range.Text, "as written it seeks on JobCode - a LIKE prefix - and checks CreatedAt row by row.  CreatedAt is bounded on both sides here");
            StringAssert.Contains(range.Text, "JobCode is the clustered key");
            StringAssert.Contains(range.Script!, "([BatchID], [IsTemplate], [Archived], [CreatedAt], [JobCode])");
            StringAssert.Contains(script, "/* Instead, the suggestion with the range column that narrows most sought first:\n");

            // The index a column short of covering: what it lacks, why it was passed over, and the compromise scripted.
            var nearly = found.Findings.Single(f => f.Kind == IndexAdviceKind.WidenExisting);
            Assert.AreEqual("Add CreatedAt to IX_Jobs_BatchID_ProjectID_Archived_IsTemplate", nearly.Summary);
            StringAssert.Contains(nearly.Text, "seeks on BatchID and holds every other column this query needs but CreatedAt.");
            StringAssert.Contains(nearly.Text, "every row its seek found would need a lookup to check CreatedAt.");
            StringAssert.Contains(nearly.Text, "still seeks only on BatchID (an IS NULL test here)");
            StringAssert.Contains(nearly.Text, "Seeking on IsTemplate, Archived, CreatedAt too needs a new index: putting them in this one's key ahead of ProjectID would change it");
            StringAssert.Contains(nearly.Script!, "INCLUDE ([StageID], [OwnerID], [CreatedAt])\n    WITH (DROP_EXISTING = ON);");

            // What the rest of the plan does with a column, in one phrase: the Stream Aggregate and the Sort by their nodes.
            Assert.AreEqual(
                "BatchID, IsTemplate, Archived, CreatedAt are filtered by the Index Scan (node 3); JobCode is filtered by the Index Scan (node 3) " +
                "through LIKE; ProjectID, OwnerID, StageID are used at nodes 1, 2 and returned by the statement.",
                found.Findings.Single(f => f.Label == "Columns").Text);

            // Keyed on a bit and holding little else: no starting point, so not said.
            Assert.IsFalse(found.FullText.Contains("IX_Jobs_IsTemplate_ProjectID"));

            // @Now compiled as NULL: the 1-row estimate is of a comparison that matches nothing.
            var selectivity = found.Findings.Single(f => f.Kind == IndexAdviceKind.Selectivity);
            Assert.IsTrue(selectivity.IsWarning);
            Assert.AreEqual("Compiled for NULL", selectivity.Summary);
            StringAssert.Contains(selectivity.Text, "the plan was compiled with @Now as NULL");
            Assert.IsFalse(selectivity.Text.Contains("selective, so"), "not called selective on that estimate");
        }

        [TestMethod]
        public void Insight_ForAParameterCompiledAsNull_ThatIsCompared()
        {
            var statement = Statement(TestPlans.AccessRangeOrder);
            var insight = PlanInsights.AnalysisFor(statement).Single(i => i.Title == PlanInsights.CompiledForNullTitle);
            Assert.AreEqual(PlanWarningSeverity.Warning, insight.Severity);
            StringAssert.StartsWith(insight.Text, "@Now was NULL when the plan was compiled, and is compared on node 3.");
            Assert.AreEqual(3, insight.Operator!.NodeId);

            // A parameter compiled for a value isn't, nor is a plan without parameters.
            Assert.IsFalse(PlanInsights.AnalysisFor(Statement(TestPlans.AccessKeysBehind)).Any(i => i.Title == PlanInsights.CompiledForNullTitle));
        }

        [TestMethod]
        [DataRow("""<Prefix ScanType="EQ"><RangeColumns>{column}</RangeColumns><RangeExpressions><ScalarOperator ScalarString="NULL"><Const ConstValue="NULL" /></ScalarOperator></RangeExpressions></Prefix>""", "IS")]
        [DataRow("""<Prefix ScanType="EQ"><RangeColumns>{column}</RangeColumns><RangeExpressions><ScalarOperator ScalarString="(5)"><Const ConstValue="(5)" /></ScalarOperator></RangeExpressions></Prefix>""", "EQ")]
        [DataRow("<IsNotNull>{column}</IsNotNull>", "IS NOT")]
        public void ASeekForNull_IsTakenForATestRatherThanAComparison(string keys, string comparison)
        {
            const string column = """<ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Orders]" Column="Status" />""";
            var statement = PlanParser.Parse($"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2"><BatchSequence><Batch><Statements>
                  <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="1"><QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1"><OutputList />
                      <IndexScan Ordered="1"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[IX_Status]" />
                        <SeekPredicates><SeekPredicateNew><SeekKeys>{keys.Replace("{column}", column)}</SeekKeys></SeekPredicateNew></SeekPredicates>
                      </IndexScan></RelOp>
                  </QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
                """).Statements.Single();

            var use = PlanAccessPaths.In(statement).Single().Filters.Single().Use;
            Assert.AreEqual(PlanColumnRole.SeekKey, use.Role);
            Assert.AreEqual(comparison, use.Comparison);
        }

        /// <summary>Whether a NULL @p could still match is what decides if a plan compiled for one expected no rows.</summary>
        [TestMethod]
        [DataRow("""<Intrinsic FunctionName="upper">{@p}</Intrinsic>""", true)]
        [DataRow("""<Intrinsic FunctionName="dateadd"><ScalarOperator><Const ConstValue="(4)" /></ScalarOperator><ScalarOperator><Const ConstValue="(-1)" /></ScalarOperator>{@p}</Intrinsic>""", true)]
        [DataRow("""<Intrinsic FunctionName="concat">{@p}<ScalarOperator><Const ConstValue="''" /></ScalarOperator></Intrinsic>""", false)]
        [DataRow("""<Intrinsic FunctionName="isnumeric">{@p}</Intrinsic>""", false)]
        [DataRow("""<IF><Condition><ScalarOperator><Compare CompareOp="EQ">{@p}<ScalarOperator><Const ConstValue="(1)" /></ScalarOperator></Compare></ScalarOperator></Condition><Then><ScalarOperator><Const ConstValue="(2)" /></ScalarOperator></Then><Else><ScalarOperator><Const ConstValue="(3)" /></ScalarOperator></Else></IF>""", false)]
        public void AParameterInAFunctionOrCase_MatchesNothingWhenNull_OnlyWhereTheResultIsNull(string value, bool matchesNothing)
        {
            var expression = value.Replace("{@p}", """<ScalarOperator><Identifier><ColumnReference Column="@p" /></Identifier></ScalarOperator>""");
            var statement = PlanParser.Parse($"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2"><BatchSequence><Batch><Statements>
                  <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="1"><QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1"><OutputList />
                      <IndexScan Ordered="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" />
                        <Predicate><ScalarOperator><Compare CompareOp="EQ">
                          <ScalarOperator><Identifier><ColumnReference Database="[Sales]" Schema="[dbo]" Table="[Orders]" Column="Status" /></Identifier></ScalarOperator>
                          <ScalarOperator>{expression}</ScalarOperator></Compare></ScalarOperator></Predicate>
                      </IndexScan></RelOp>
                    <ParameterList><ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="NULL" /></ParameterList>
                  </QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
                """).Statements.Single();

            Assert.AreEqual(matchesNothing, PlanInsights.AnalysisFor(statement).Any(i => i.Title == PlanInsights.CompiledForNullTitle));
            Assert.AreEqual(matchesNothing, PlanAccessPaths.In(statement).Single().NullCompiledParameters.Count == 1);
        }

        /// <summary>The table of <see cref="TestPlans.AccessKeysBehind"/>, as its script reads.</summary>
        private static TableDefinitionModel Readings() => new("dbo", "Readings",
            new[] { "ReadingID", "SensorID", "SiteID", "BatchID" }.Select(c => new TableColumn { Name = c, TypeName = "int" })
                .Append(new TableColumn { Name = "Valid", TypeName = "bit" })
                .Concat(Enumerable.Range(1, 10).Select(i => new TableColumn { Name = "Value" + i, TypeName = "nvarchar", Length = 200 }))
                .Append(new TableColumn { Name = "RecordedAt", TypeName = "datetime" })
                .ToList(),
            [
                new TableIndex { Name = "PK_Readings", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("ReadingID")] },
                new TableIndex
                {
                    Name = "IX_Readings_SensorID_BatchID_Valid_Value1",
                    Keys = [new IndexKeyColumn("SensorID"), new IndexKeyColumn("BatchID"), new IndexKeyColumn("Valid"), new IndexKeyColumn("Value1")]
                }
            ]);

        [TestMethod]
        public void Advice_ReadsAsItShould_ForEveryColumnSelectedThroughAnIndexKeyedOnSomethingElse()
        {
            var statement = Statement(TestPlans.AccessKeysBehind);
            var advice = PlanIndexAdvice.For(statement, _ => Readings());
            var found = advice.For(statement.MissingIndexes.Single())!;
            var script = PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n");

            // Why the index that looks right is scanned: its key leads with another column.
            StringAssert.Contains(found.FullText,
                "- Existing index: IX_Readings_SensorID_BatchID_Valid_Value1 (SensorID, BatchID, Valid, Value1) " +
                "has BatchID, Valid in its key, but behind SensorID: an index only seeks on its leading columns, so it can't seek on them - " +
                "which is why the plan scans it (node 2).  Re-keying it would change it for every query that seeks on SensorID now, so another index is usually the safer fix.");

            // Warnings first, marked !; columns grouped by what the plan does with them; numbered columns as a run.
            // A copy of the table is one finding, naming the wide columns it copies, leaving the lookup to the narrower option.
            StringAssert.StartsWith(found.FullText,
                "! Width: Holds every one of the table's 16 columns: a second copy of the table, including wide columns (Value1 to Value10 " +
                "are nvarchar(200)) - usually from a query selecting every column.  Selecting fewer columns, or keeping the key and accepting " +
                "a key lookup for the rest, may be the better trade.  The narrower option below weighs that lookup.");
            Assert.AreEqual(1, found.Findings.Count(f => f.Kind == IndexAdviceKind.Width));
            StringAssert.Contains(found.FullText, "- Columns: BatchID, Valid are filtered by the Index Scan (node 2); all 15 of its columns are returned by the statement.");

            // And the other way out of a copy: clustering on the key - BatchID, not the Valid flag - to weigh, never a script.
            var clustering = found.Findings.Single(f => f.Kind == IndexAdviceKind.Clustering);
            Assert.IsNull(clustering.Script);
            Assert.IsFalse(clustering.IsWarning);
            StringAssert.StartsWith(clustering.Text,
                "Or, if most queries on dbo.Readings filter on BatchID, clustering the table on (BatchID, ReadingID) instead would give this " +
                "one a seek that holds every column, with no second copy.  A big change to weigh, not a quick fix: the primary key PK_Readings " +
                "would become nonclustered");
            StringAssert.Contains(found.FullText, "fetching SiteID, Value2 to Value10, RecordedAt - this index holds them, so the lookup goes.");
            Assert.AreEqual("Copies most of the table; Key order of IX_Readings_SensorID_BatchID_Valid_Value1; Removes 100 lookups; Narrower option",
                found.Summary);

            // The notes: the included columns as a run, and the predicate without the names the reader knows already.
            StringAssert.Contains(script, "   Include: SensorID, SiteID, Value1 to Value10, RecordedAt\n");
            StringAssert.Contains(script, "     node 2 predicate: [r].[BatchID]=[@batch] AND [r].[Valid]=(1)\n");
        }

        [TestMethod]
        public void Narrower_OfferedWhenTheSeekFindsFewRows_AndTheIncludedColumnsAreWide()
        {
            var statement = Statement(TestPlans.AccessKeysBehind);
            var advice = PlanIndexAdvice.For(statement, _ => Readings());
            var found = advice.For(statement.MissingIndexes.Single())!;
            var narrower = found.Findings.Single(f => f.Kind == IndexAdviceKind.Narrower);

            Assert.IsFalse(narrower.IsWarning, "an option, not a reason to think again");
            Assert.AreEqual("Narrower option", narrower.Summary);
            Assert.AreEqual(
                "USE [AccessPaths];\nCREATE NONCLUSTERED INDEX [IX_Readings_BatchID_Valid]\n    ON [dbo].[Readings] ([BatchID], [Valid]);",
                narrower.Script);
            StringAssert.StartsWith(narrower.Text, "Keyed alike but with no included columns, the index would be roughly ");
            StringAssert.Contains(narrower.Text, "and keep the lookup for SensorID, SiteID, Value1 to Value10, RecordedAt.  A seek finds about 100 rows, well short of ");
            var tipping = System.Text.RegularExpressions.Regex.Match(narrower.Text,
                @"by rule of thumb around a quarter of the table's pages, here roughly ([\d,]+) from its estimated size");
            Assert.IsTrue(tipping.Success, narrower.Text);
            Assert.IsTrue(tipping.Groups[1].Value.Replace(",", "").TrimEnd('0').Length <= 2,
                $"{tipping.Groups[1].Value} should be rounded to two significant figures");
            StringAssert.Contains(narrower.Text, "At 100 rows that is about ");
            StringAssert.Contains(narrower.Text, "The catch: an index that needs lookups is only chosen while the estimate stays low");

            var script = PlanScripts.MissingIndexes(statement, advice).Replace("\r\n", "\n");
            StringAssert.Contains(script,
                "/* Or narrower - the same key, keeping the lookup: roughly 5.9 MB, against 789.1 MB for the covering index\n" +
                "USE [AccessPaths];\nCREATE NONCLUSTERED INDEX [IX_Readings_BatchID_Valid]\n    ON [dbo].[Readings] ([BatchID], [Valid])\n" +
                "    --WITH (DATA_COMPRESSION = ?) -- NONE, ROW or PAGE\n;\n*/\n");
            Assert.IsFalse(script.Contains("\n--"), "block comments rather than -- lines");
        }

        [TestMethod]
        public void Narrower_NotOffered_WhenWhatItDropsIsCheap_OrTheSeekFindsMuchOfTheTable()
        {
            // Amount is a decimal - nine bytes isn't worth a lookup a row.
            var lookup = Statement(TestPlans.AccessSeekLookup);
            var orders = new TableDefinitionModel("dbo", "Orders",
                [
                    new TableColumn { Name = "OrderID", TypeName = "int" }, new TableColumn { Name = "CustomerID", TypeName = "int" },
                    new TableColumn { Name = "Status", TypeName = "varchar", Length = 20 }, new TableColumn { Name = "Amount", TypeName = "decimal", Precision = 18 },
                    new TableColumn { Name = "Deleted", TypeName = "bit" }, new TableColumn { Name = "Notes", TypeName = "nvarchar", Length = 400 }
                ],
                [new TableIndex { Name = "PK_Orders", IsClustered = true, IsUnique = true, IsPrimaryKey = true, IsConstraint = true, Keys = [new IndexKeyColumn("OrderID")] }]);
            Assert.IsFalse(PlanIndexAdvice.For(lookup, _ => orders).For(lookup.MissingIndexes.Single())!.Findings.Any(f => f.Kind == IndexAdviceKind.Narrower));

            // Deleted = 0 keeps 99% of the table: far past the tipping point, where only a covering index is any use.
            var scan = Statement(TestPlans.AccessHashJoin);
            var wide = new TableDefinitionModel("dbo", "Orders",
                orders.Columns.Concat(Enumerable.Range(1, 5).Select(i => new TableColumn { Name = "Wide" + i, TypeName = "nchar", Length = 200 })).ToList(),
                orders.Indexes);
            Assert.IsFalse(PlanIndexAdvice.For(scan, _ => wide).For(scan.MissingIndexes.Single())!.Findings.Any(f => f.Kind == IndexAdviceKind.Narrower));
        }

        [TestMethod]
        public void ColumnList_ARunOfNumberedColumns_IsOneEntry()
        {
            Assert.AreEqual("Score1 to Score10, Notes", TableIndexAdvisor.ColumnList(Enumerable.Range(1, 10).Select(i => "Score" + i).Append("Notes")));
            Assert.AreEqual("A1, A2, B3", TableIndexAdvisor.ColumnList(["A1", "A2", "B3"]), "two in a row aren't a run worth shortening");
            Assert.AreEqual("Col1, Col3, Col4", TableIndexAdvisor.ColumnList(["Col1", "Col3", "Col4"]));
            Assert.AreEqual("X01, X02, X03", TableIndexAdvisor.ColumnList(["X01", "X02", "X03"]), "a leading zero isn't a plain number");
            Assert.AreEqual("Id, 1, 2, 3", TableIndexAdvisor.ColumnList(["Id", "1", "2", "3"]), "a name that is only a number has nothing to run on");
        }

        [TestMethod]
        public void ShortNames_KeepTheAliasAndOtherTablesNames()
        {
            var orders = new PlanTableInstance("Sales", "dbo", "Orders", null);
            Assert.AreEqual("[Status]='Rare' AND [Customers].[Region]=[@r]",
                PlanScripts.ShortNames("[Sales].[dbo].[Orders].[Status]='Rare' AND [Sales].[dbo].[Customers].[Region]=[@r]", orders));
            Assert.AreEqual("[o].[ParentID]=[p].[OrderID]",
                PlanScripts.ShortNames("[Sales].[dbo].[Orders].[ParentID] as [o].[ParentID]=[Sales].[dbo].[Orders].[OrderID] as [p].[OrderID]", orders));
        }

        [TestMethod]
        public void Advice_TheFindingsQuoteNoLiterals()
        {
            // The findings go to an AI provider as they are: names, types and figures only.  The predicates' values stay
            // in the script's notes, which don't.
            foreach (var name in new[] { TestPlans.AccessSeekLookup, TestPlans.AccessIntersection, TestPlans.AccessImplicitConvert, TestPlans.AccessSelfJoin, TestPlans.AccessHeapRidLookup })
            {
                var (advice, _) = Advise(name);
                foreach (var literal in new[] { "'Rare'", "'Open'", "4000", "C4242", "(42)", "(3)" })
                {
                    Assert.IsFalse(advice.FullText.Contains(literal), $"{name}: {literal} in {advice.FullText}");
                }
            }
        }
    }
}
