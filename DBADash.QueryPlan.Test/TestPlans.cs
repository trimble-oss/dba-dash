using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DBADash.QueryPlan;
using DBADash.QueryPlan.Model;

namespace DBADash.QueryPlan.Test
{
    /// <summary>
    /// Loads the embedded sample plans.
    ///
    /// Embedded rather than copied to the output directory so the tests do not depend on where the
    /// build put them, which is what the deadlock tests do for the same reason.
    /// </summary>
    internal static class TestPlans
    {
        public const string KeyLookupSeek = "KeyLookupSeek";

        public const string ParallelSpill = "ParallelSpill";

        public const string Batch = "Batch";

        /// <summary>
        /// A plan whose compute scalars build one value out of another, and whose filter reports the
        /// same conversion warning five times - what the expression list and the combined card are
        /// for.
        /// </summary>
        public const string Expressions = "Expressions";

        /// <summary>
        /// A predicate on the output of a Concatenation, whose defined value is columns from each
        /// input rather than an expression - the shape a Merge Interval's range seek is fed by.
        /// </summary>
        public const string Concatenation = "Concatenation";

        /// <summary>
        /// A catch-all query - (A = @A OR @A IS NULL) AND (B = @B OR @B IS NULL) - compiled without
        /// OPTION (RECOMPILE), at compatibility level 150.  Constructed rather than captured.
        /// </summary>
        public const string OptionalParameters = "OptionalParameters";

        // The rest are captured from SQL Server 2025 (17.0.1135.8) at compatibility level 170, running
        // procedures over dbo.T (ID, A int NULL, B varchar(50) NULL) with an index on each of A and B.

        /// <summary>
        /// The same query, run with @A = 5 and @B NULL: optional parameter plan optimization compiled
        /// a variant for @A and left the condition on @B in it.
        /// </summary>
        public const string OptionalParametersVariant = "OptionalParametersVariant";

        /// <summary>
        /// The variant above reused from cache for @A = 5, @B = 'b7': compiled with @B NULL, run with
        /// it supplied, so its condition on @B can't seek.
        /// </summary>
        public const string OptionalParametersVariantReused = "OptionalParametersVariantReused";

        /// <summary>A = ISNULL(@A, A) AND B = ISNULL(@B, B), for which no variant is compiled.</summary>
        public const string OptionalParametersIsNull = "OptionalParametersIsNull";

        /// <summary>A = COALESCE(@A, A) AND B = COALESCE(@B, B), for which no variant is compiled.</summary>
        public const string OptionalParametersCoalesce = "OptionalParametersCoalesce";

        /// <summary>The ISNULL query with OPTION (RECOMPILE), @A = 5 and @B NULL: a seek on A, and B = B left.</summary>
        public const string OptionalParametersRecompile = "OptionalParametersRecompile";

        /// <summary>The ISNULL query with OPTION (RECOMPILE), @A = 5 and @B = 'b7': a seek on each.</summary>
        public const string OptionalParametersRecompileSupplied = "OptionalParametersRecompileSupplied";

        // Captured from SQL Server 2022 (16.0.4275.2) against DBADashDB's dbo.CPU, clustered on
        // (InstanceID, EventTime) and partitioned by day on EventTime DATETIME2(3) - 381 partitions.

        /// <summary>EventTime &gt;= CONVERT(datetime, '20260930'): a scan of every partition, with no partition seek.</summary>
        public const string PartitionScanConvert = "PartitionScanConvert";

        /// <summary>EventTime &gt;= @t, @t DATETIME: a scan of every partition, with no partition seek.</summary>
        public const string PartitionScanDatetimeVariable = "PartitionScanDatetimeVariable";

        /// <summary>
        /// EventTime &gt;= @t AND InstanceID = 1, @t DATETIME: a seek on each of the 381 partitions,
        /// from a constant partition range of 1 to 381 and a GetRangeWithMismatchedTypes range on
        /// EventTime.
        /// </summary>
        public const string PartitionSeekDatetimeVariable = "PartitionSeekDatetimeVariable";

        /// <summary>
        /// EventTime &gt;= CONVERT(datetime2(3), '20260930'): a scan whose partition range starts at
        /// RangePartitionNew, reading partitions 367 to 381.
        /// </summary>
        public const string PartitionElimination = "PartitionElimination";

        /// <summary>
        /// SELECT INTO where EventTime &lt; a DATETIME2(3) 100 days ago: a scan whose partition range ends at
        /// RangePartitionNew, reading partitions 1 to 267 - from the first, and still eliminating.
        /// </summary>
        public const string PartitionEliminationLessThan = "PartitionEliminationLessThan";

        /// <summary>The query above as an estimated plan, with no partitions accessed to go by.</summary>
        public const string PartitionEliminationLessThanEstimated = "PartitionEliminationLessThanEstimated";

        // Captured from SQL Server 2025 (17.0.4025.3, Express) on LocalDB, over dbo.Nums (N int primary
        // key, Grp int, Pad char(200)) holding 200,000 rows.  @t is (N int primary key, Grp int), filled
        // with the 50,000 rows N <= 50000, and the query reads Grp = 5 (486 rows) joined back to Nums.
        // dbo.MSTVF(@Max) is a multi-statement function returning the same rows N <= @Max.

        /// <summary>The read of @t at compatibility level 170: deferred compilation knew it held 50,000 rows.</summary>
        public const string TableVariableDeferred = "TableVariableDeferred";

        /// <summary>The same read at compatibility level 140: compiled while @t was empty, so costed for one row.</summary>
        public const string TableVariableCompiledEmpty = "TableVariableCompiledEmpty";

        /// <summary>INSERT @t SELECT ...: serial, with the table variable non-parallel reason.</summary>
        public const string TableVariableInsert = "TableVariableInsert";

        /// <summary>The DECLARE, INSERT and SELECT batch as an estimated plan at level 170: the read is costed for one row.</summary>
        public const string TableVariableEstimated = "TableVariableEstimated";

        /// <summary>dbo.MSTVF(50000) joined to Nums at level 170: interleaved execution ran it first.</summary>
        public const string FunctionInterleaved = "FunctionInterleaved";

        /// <summary>The same query run again from cache: still flagged as interleaved, still compiled for 50,000 rows.</summary>
        public const string FunctionInterleavedReused = "FunctionInterleavedReused";

        /// <summary>
        /// dbo.MSTVF(40000) grouped, at level 170, read from the plan cache: interleaved when it was
        /// compiled, so estimated at 40,000 rows, with no run figures and nothing else to say so.
        /// </summary>
        public const string FunctionCachedInterleaved = "FunctionCachedInterleaved";

        /// <summary>The same query at level 130: no interleaved execution, so the fixed guess of 100 rows.</summary>
        public const string FunctionFixedGuess = "FunctionFixedGuess";

        /// <summary>The same query as an estimated plan at level 170, with the function body's statements.</summary>
        public const string FunctionEstimated = "FunctionEstimated";

        /// <summary>
        /// (VALUES (1000), (2000)) CROSS APPLY dbo.MSTVF(v.m) at level 170: a lone Table-valued function
        /// operator run once per outer row, not interleaved.
        /// </summary>
        public const string FunctionCrossApply = "FunctionCrossApply";

        /// <summary>
        /// STRING_SPLIT('1,2,3,4,5', ',') joined to Nums: a built-in table-valued function, estimated
        /// at its fixed guess of 50 rows, returning 5.
        /// </summary>
        public const string StringSplit = "StringSplit";

        /// <summary>
        /// sys.dm_exec_requests CROSS APPLY sys.dm_exec_sql_text: two DMVs, SYSREQUESTS returning its
        /// estimated 77 rows, and FNGETSQL run once for each, at a row a call, returning 1 row in all.
        /// </summary>
        public const string BuiltInFunctions = "BuiltInFunctions";

        // Access paths: actual plans captured from SQL Server 2019 (15.0.4382.1, Express) on LocalDB.  dbo.Orders (OrderID int
        // primary key, ParentID, CustomerID, Status varchar(20), Code varchar(20) COLLATE Latin1_General_CI_AS, Amount
        // decimal(18,2), Deleted bit, Notes) holds 2,000,000 rows: CustomerID = N % 50000, Status 'Rare' for N % 1000 = 0, else
        // 'Open' for N % 3 = 0, else 'Closed'; Deleted for N % 100 = 0.  IX_Orders_Customer (CustomerID), IX_Orders_Status
        // (Status).  dbo.Customers (CustomerID primary key, Region 'North' for CustomerID % 50 = 0, Name) holds 50,000.
        // dbo.Events is a heap of 200,000 rows (Kind = N % 100, Source = N % 7, Payload char(100)) with IX_Events_Kind and
        // IX_Events_Source.

        /// <summary>
        /// CustomerID BETWEEN 4000 AND 4400 AND Status = 'Rare', forced through IX_Orders_Customer: a seek of 16,040 rows and
        /// a key lookup for each, filtering Status and fetching Amount, keeping 40.
        /// </summary>
        public const string AccessSeekLookup = "AccessSeekLookup";

        /// <summary>The same range with Status = 'Open' through both indexes: two seeks, a sort and a merge join on OrderID, and a lookup for Amount.</summary>
        public const string AccessIntersection = "AccessIntersection";

        /// <summary>dbo.Events WHERE Kind = 42 AND Source = 3 through IX_Events_Kind: a seek on the heap and a RID lookup filtering Source.</summary>
        public const string AccessHeapRidLookup = "AccessHeapRidLookup";

        /// <summary>Customers c (Region = 'North') hash joined to Orders o (Deleted = 0) on CustomerID: Orders scanned, CustomerID joined above it.</summary>
        public const string AccessHashJoin = "AccessHashJoin";

        /// <summary>Orders o (Code = 'C4242') joined to its parent Orders p on p.OrderID = o.ParentID: the same table under two aliases.</summary>
        public const string AccessSelfJoin = "AccessSelfJoin";

        /// <summary>Code = @code with @code nvarchar(20): the varchar column compared through CONVERT_IMPLICIT.</summary>
        public const string AccessImplicitConvert = "AccessImplicitConvert";

        /// <summary>
        /// Customers c (Region = 'North') loop joined to Orders o on CustomerID with o.Status = 'Open': a seek of Orders for
        /// each of the 1,000 customers, and a lookup filtering Status - a nested loops join to Customers between them.
        /// </summary>
        public const string AccessLoopJoinLookup = "AccessLoopJoinLookup";

        /// <summary>Code = 'C4242' AND Amount > (SELECT AVG(Amount) ... WHERE Code = 'C4243'): Orders read twice with no alias.</summary>
        public const string AccessSameTableTwice = "AccessSameTableTwice";

        /// <summary>TOP (5) ... WHERE Deleted = 1 AND Status = 'Rare': a seek and lookup under a row goal, stopping after 5 rows.</summary>
        public const string AccessRowGoal = "AccessRowGoal";

        /// <summary>
        /// dbo.Readings (ReadingID primary key, SensorID, SiteID, BatchID, Valid bit, Value1 to Value10 nvarchar(200),
        /// RecordedAt), 300,000 rows, with IX_Readings_SensorID_BatchID_Valid_Value1 keyed (SensorID, BatchID, Valid, Value1).
        /// Every column WHERE BatchID = @batch AND Valid = 1: the index scanned - its key leads with SensorID - and a lookup.
        /// </summary>
        public const string AccessKeysBehind = "AccessKeysBehind";

        /// <summary>
        /// An estimated plan for dbo.RecentJobs @Now datetime = NULL, compiled for NULL, over dbo.Jobs (JobCode nvarchar(20)
        /// clustered key, ProjectID, OwnerID, Notes, CreatedAt, BatchID, IsTemplate bit, StageID, Archived bit, Details),
        /// 300,000 rows, BatchID NULL in nine of ten.  WHERE IsTemplate = 0 AND BatchID IS NULL AND Archived = 0 AND
        /// JobCode LIKE N'J%' AND CreatedAt &gt;= DATEADD(DAY, -1, @Now) AND CreatedAt &lt; @Now: estimated at 1 row, a scan
        /// of IX_Jobs_StageID_IsTemplate_Archived (which includes everything), and a suggestion on (BatchID, IsTemplate,
        /// Archived) with JobCode listed before CreatedAt.  IX_Jobs_BatchID_ProjectID_Archived_IsTemplate lacks only CreatedAt.
        /// </summary>
        public const string AccessRangeOrder = "AccessRangeOrder";

        /// <summary>
        /// dbo.Notices (NoticeID identity clustered key, Code, Title, Body nvarchar(max), ProjectID, Deleted bit, IsDraft bit,
        /// CreatedAt), 70,000 rows over 40 projects, with UQ_Notices_ProjectID_Code unique on (ProjectID, Code) WHERE
        /// (Deleted = 0 AND IsDraft = 0).  Every column WHERE ProjectID = 7 AND (Deleted = 0 OR ISNULL(@ShowDeleted, 0) = 1):
        /// the filter can't be met - Deleted only inside an OR, IsDraft not at all - so the clustered index is scanned and a
        /// suggestion on ProjectID asks for every column.  An actual plan.
        /// </summary>
        public const string AccessFilteredIndex = "AccessFilteredIndex";

        /// <summary>
        /// dbo.Tickets (TicketID identity clustered key, ProjectID, KindID, StageID, OwnerID, PlaceID, Title nvarchar(255),
        /// Body and Notes nvarchar(max), CreatedAt, TeamID), 60,000 rows over 50 projects and 250 teams.  Every column WHERE ProjectID = 7, with
        /// KindID, StageID, OwnerID and PlaceID each joined to a lookup table: the clustered index scanned, and a suggestion on
        /// ProjectID asking for every column - a second copy of the table.  An actual plan.
        /// </summary>
        public const string AccessCopiesTable = "AccessCopiesTable";

        /// <summary>
        /// The same table, every column and its kind's name WHERE TeamID = 7 AND (StageID &lt;&gt; 3 OR @all = 1): a few hundred rows, well
        /// under the scan's tipping point though not a tenth of it, StageID checked by the scan's residual predicate and KindID
        /// joined above it, and a suggestion on TeamID asking for every column.  An actual plan.
        /// </summary>
        public const string AccessCopiesTableFewRows = "AccessCopiesTableFewRows";

        /// <summary>
        /// The same table with IX_Tickets_TeamID, IX_Tickets_OwnerID and IX_Tickets_PlaceID added.  Every column WHERE
        /// TeamID = 7 AND (StageID &lt;&gt; 3 OR @all = 1): a seek on IX_Tickets_TeamID and a key lookup whose residual
        /// predicate checks StageID.  An actual plan - the optimizer asks for no index for it, already seeking, so the
        /// suggestion (TeamID, including every other column) was added by hand to test the advice on a lookup's predicate.
        /// </summary>
        public const string AccessLookupResidual = "AccessLookupResidual";

        /// <summary>
        /// As <see cref="AccessLookupResidual"/>, WHERE OwnerID BETWEEN 8 AND 12 AND PlaceID BETWEEN 8 AND 30 AND
        /// (StageID &lt;&gt; 3 OR @all = 1): seeks on IX_Tickets_OwnerID and IX_Tickets_PlaceID intersected by a hash join, then
        /// a key lookup whose residual predicate checks StageID.  The suggestion (OwnerID, PlaceID as ranges, including every
        /// other column) was added by hand.
        /// </summary>
        public const string AccessIntersectionResidual = "AccessIntersectionResidual";

        /// <summary>
        /// dbo.Settings (one row) LEFT OUTER JOIN dbo.Teams (TeamID clustered key, Name nvarchar(100), Region; 12,000 rows)
        /// ON s.DefaultTeamName = t.Name: a nested loops join whose own predicate compares Name, over a scan of every team,
        /// and a suggestion keyed on Name.  An actual plan.
        /// </summary>
        public const string AccessJoinPredicate = "AccessJoinPredicate";

        public static string Xml(string name)
        {
            var assembly = Assembly.GetExecutingAssembly();

            var resource = assembly.GetManifestResourceNames()
                               .FirstOrDefault(n => n.EndsWith("." + name + ".sqlplan", StringComparison.Ordinal))
                           ?? throw new InvalidOperationException(
                               $"The sample plan '{name}' is not embedded.  Available: " +
                               string.Join(", ", assembly.GetManifestResourceNames()));

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public static ExecutionPlan Load(string name) => PlanParser.Parse(Xml(name));

        /// <summary>The statement the viewer would open on, which is what most tests are about.</summary>
        public static PlanStatement Statement(string name) =>
            Load(name).PrimaryStatement ?? throw new InvalidOperationException("No statement in " + name);

        /// <summary>The operator with a given node id, so a test can name the one it means.</summary>
        public static PlanOperator Operator(PlanStatement statement, int nodeId) =>
            statement.Operators.FirstOrDefault(o => o.NodeId == nodeId)
            ?? throw new InvalidOperationException($"No operator with node id {nodeId}.");
    }
}
