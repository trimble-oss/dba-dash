CREATE PROC dbo.QueryStats_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    @FromDate DATETIME2(3) = NULL,
    @ToDate DATETIME2(3) = NULL,
    /* Family (one row per query shape), Statement (one row per statement), Plan (one row per plan shape) */
    @GroupBy VARCHAR(20) = 'Family',
    @QueryHash VARCHAR(20) = NULL,
    @StatementID BIGINT = NULL,
    /* The statements that ran under one plan shape, at plan grain - see the drill down comment below */
    @PlanHash VARCHAR(20) = NULL,
    /*
        The series label a chart slice was drilled into: either a qualified object name, or the short label
        the charts report builds from a statement's own text for a statement with no object.  Matched against
        both, so every slice that can be drilled into lands on the rows it counted.
    */
    @ObjectName NVARCHAR(260) = NULL,
    /*
        Leaves out the {Other queries}, {Other variants} and {Other databases} rows.  Off by default, deliberately: with them
        the figures add up to the work the instance did, and without them they are a top N that looks like a
        total.  Worth having when the rollups dominate and you want to read the named detail.
    */
    @ExcludeRollups BIT = 0,
    /*  Only the rows with a plan that wanted an index.  Applied after the ranking's inputs are gathered, so CPU %
        stays a share of everything rather than of the rows with missing indexes. */
    @MissingIndexOnly BIT = 0,
    /*  Only the plans that wanted one missing index suggestion - the Queries link of the third result.  At whichever
        grain was asked for, and a row then counts only those of its plans, so it shows the work the index was wanted
        for rather than all of the query's. */
    @MissingIndexID INT = NULL,
    /*  Only the plans that read one index (dbo.PlanIndexes) - the index reports' Plan Queries link.  As for
        @MissingIndexID, a row then counts only those of its plans. */
    @PlanIndexID INT = NULL,
    @Top INT = 100
)
AS
/*
    Statement level resource usage for a window.

    Three results.  The first is the workload, at whichever of the three grains the caller asked for.  The
    second is what the first cannot tell you on its own: how complete the window is.  The collection keeps
    the top families and rolls the rest up, and a plan cache row seen for the first time with an old compile
    time cannot be attributed to the interval at all - so a caller that shows the grid without the quality
    result is showing a number without its error bars.  The third is the missing indexes the window's plans
    wanted, with the work of the plans that wanted each.

    The rollup rows are returned alongside the detail rather than filtered out.  Their totals are what make
    the returned figures add up to the work the instance actually did, and hiding them would quietly turn a
    complete picture into a top N.

    Rates are calculated against the time the collection actually covered, taken from
    dbo.QueryStatsCollection, rather than against the requested window.  A window half of which the service
    was not collecting for would otherwise halve every rate in it.

    A row that includes an ad hoc shape is shown as the shape's template rather than as any one statement's
    text: the shape's numbers are every literal variant's together, and one variant's values would read as
    though they were what all of them ran with.  Every other row is shown as its own statement.
*/
SET NOCOUNT ON

IF @GroupBy NOT IN ('Family', 'Statement', 'Plan')
BEGIN
    RAISERROR('Invalid @GroupBy value.  Valid options: Family, Statement, Plan', 11, 1);
    RETURN;
END

/*
    A drill down carries its filter rather than its grain, so the grain follows from the filter: asking for
    one family's rows means its statements, and asking for one statement's rows means its plans.  This is
    what lets the grid link straight down the hierarchy with nothing but a column to parameter mapping.  A plan
    hash is a plan shape, so its rows are at plan grain too: a row per statement that ran under it.
*/
IF @StatementID IS NOT NULL OR @PlanHash IS NOT NULL
    SET @GroupBy = 'Plan'
ELSE IF @QueryHash IS NOT NULL
    SET @GroupBy = 'Statement'

SELECT @FromDate = ISNULL(@FromDate, DATEADD(hh, -1, SYSUTCDATETIME())),
       @ToDate = ISNULL(@ToDate, SYSUTCDATETIME())

/*
    Whole hours come from the hourly rollups and only the part hours at either end of the window from the raw
    rows.  An hour in dbo.QueryStats_60MIN is exactly the raw rows whose snapshot falls in it, so the two together
    give the raw rows' figures, for a twelfth of the reading wherever the window spans hours - and reach back as far
    as the rollup is kept rather than only as far as the raw rows.  Where a part hour's raw rows have aged out it is
    missing from the figures and from the covered time alike, so the rates stay right.

    The window is split into three half open ranges: [@FromDate, @HourFrom) and [@HourTo, @ToExclusive) from the
    raw rows, and [@HourFrom, @HourTo) from the rollup.  @HourFrom is the start of the first hour inside the window
    and @HourTo the end of the last.  A window with no whole hour inside it reads its raw rows as the first range,
    and the other two are empty.

    Each range is read on its own, a seek per instance on both columns of the clustered key, so the part hours
    cost their own rows and nothing more.  Each alternative was measured, and each read more:
      - The window with the whole hours excluded by an OR is two seeks only where the optimizer is given the
        values, as OPTION (RECOMPILE) does.  Otherwise it is one seek across the whole window with the OR as a
        residual, reading every raw row the rollup is there to save.
      - The two part hours as rows of a table of ranges leaves the optimizer to scan whole partitions for a range
        of minutes, or to seek on the instance alone and filter on the time afterwards.
    A range that is a pair of variables and an instance from the outer side of the APPLY gives it nothing to choose
    but the seek.  FORCESEEK keeps it from scanning partitions when many instances are in scope; it can always be
    met, since the instance alone is a seek, so it cannot fail the query.
*/
DECLARE @ToExclusive DATETIME2(3) = DATEADD(MILLISECOND, 1, @ToDate)
DECLARE @HourFrom DATETIME2(3), @HourTo DATETIME2(3)

SELECT @HourFrom = HourFrom, @HourTo = HourTo FROM dbo.RollupRanges(@FromDate, @ToExclusive, NULL)

CREATE TABLE #Scope (InstanceID INT NOT NULL PRIMARY KEY);

INSERT INTO #Scope (InstanceID)
SELECT ID
FROM @InstanceIDs
WHERE @InstanceID IS NULL OR ID = @InstanceID;

/* Instance level views pass @InstanceID alone */
IF NOT EXISTS (SELECT 1 FROM #Scope) AND @InstanceID IS NOT NULL
BEGIN
    INSERT INTO #Scope (InstanceID) VALUES (@InstanceID);
END

/*  Scoped to the instances asked for rather than the repository.  One instance collecting must not leave
    another that doesn't showing empty results with nothing to say why. */
IF NOT EXISTS (SELECT 1
               FROM dbo.CollectionDates CD
               JOIN #Scope S ON S.InstanceID = CD.InstanceID
               WHERE CD.Reference = 'QueryStats')
BEGIN
    SELECT 'Set "Query Stats Top N" for the connection in the service config tool to collect statement level query stats.' AS Message,
           'https://dbadash.com/docs/help/query-stats/' AS Url
    RETURN
END

/*
    How much time the collection actually covered, and what it could not account for.  Skipped intervals
    contribute no covered time: the instance was not being watched then, and counting it would understate
    every rate.
*/
CREATE TABLE #Coverage (
    InstanceID INT NOT NULL PRIMARY KEY,
    CoveredMicroseconds BIGINT NOT NULL,
    Collections INT NOT NULL,
    SkippedCollections INT NOT NULL,
    FirstCollections INT NOT NULL,
    UnattributedWorkerTime BIGINT NOT NULL,
    UnattributedExecutions BIGINT NOT NULL,
    BaselineEvictions INT NOT NULL,
    MaxReadDurationMs INT NOT NULL
);

INSERT INTO #Coverage (InstanceID, CoveredMicroseconds, Collections, SkippedCollections, FirstCollections,
                       UnattributedWorkerTime, UnattributedExecutions, BaselineEvictions, MaxReadDurationMs)
SELECT C.InstanceID,
       SUM(C.CoveredTime),
       SUM(C.Collections),
       SUM(C.SkippedCollections),
       SUM(C.FirstCollections),
       SUM(C.UnattributedWorkerTime),
       SUM(C.UnattributedExecutions),
       SUM(C.BaselineEvictions),
       MAX(C.MaxReadDurationMs)
FROM (/* The part hour at the start of the window, from the raw rows */
      SELECT R.*
      FROM #Scope T
      CROSS APPLY (SELECT C.InstanceID, CoveredTime = CASE WHEN C.IsSkipped = 1 THEN 0 ELSE C.PeriodTime END,
                          Collections = 1, SkippedCollections = CONVERT(INT, C.IsSkipped),
                          FirstCollections = CONVERT(INT, C.IsFirstCollection), C.UnattributedWorkerTime,
                          C.UnattributedExecutions, C.BaselineEvictions, MaxReadDurationMs = C.ReadDurationMs
                   FROM dbo.QueryStatsCollection C WITH (FORCESEEK)
                   WHERE C.InstanceID = T.InstanceID
                   AND C.SnapshotDate >= @FromDate
                   AND C.SnapshotDate < @HourFrom) R
      UNION ALL
      /* The whole hours, from the rollup */
      SELECT H.*
      FROM #Scope T
      CROSS APPLY (SELECT C.InstanceID, C.CoveredTime, C.Collections, C.SkippedCollections, C.FirstCollections,
                          C.UnattributedWorkerTime, C.UnattributedExecutions, C.BaselineEvictions, C.MaxReadDurationMs
                   FROM dbo.QueryStatsCollection_60MIN C WITH (FORCESEEK)
                   WHERE C.InstanceID = T.InstanceID
                   AND C.SnapshotDate >= @HourFrom
                   AND C.SnapshotDate < @HourTo) H
      UNION ALL
      /* The part hour at the end */
      SELECT R.*
      FROM #Scope T
      CROSS APPLY (SELECT C.InstanceID, CoveredTime = CASE WHEN C.IsSkipped = 1 THEN 0 ELSE C.PeriodTime END,
                          Collections = 1, SkippedCollections = CONVERT(INT, C.IsSkipped),
                          FirstCollections = CONVERT(INT, C.IsFirstCollection), C.UnattributedWorkerTime,
                          C.UnattributedExecutions, C.BaselineEvictions, MaxReadDurationMs = C.ReadDurationMs
                   FROM dbo.QueryStatsCollection C WITH (FORCESEEK)
                   WHERE C.InstanceID = T.InstanceID
                   AND C.SnapshotDate >= @HourTo
                   AND C.SnapshotDate < @ToExclusive) R) C
GROUP BY C.InstanceID
OPTION (RECOMPILE);

/*
    A family drill-down names its statements by their shape.  Resolved to the statements first, by a seek on the
    shape, so the read below can go straight to their rows rather than reading the whole window and discarding
    every other family's.  The parameter is converted rather than every statement's hash, which would make the
    seek a scan.
*/
CREATE TABLE #FamilyStatements (StatementID BIGINT NOT NULL PRIMARY KEY);

IF @QueryHash IS NOT NULL
BEGIN
    INSERT INTO #FamilyStatements (StatementID)
    SELECT S.StatementID
    FROM dbo.QueryStatements S
    WHERE S.query_hash = CONVERT(BINARY(8), @QueryHash, 1)
    AND EXISTS (SELECT 1 FROM #Scope T WHERE T.InstanceID = S.InstanceID);
END

/*  The plans that wanted one suggestion, by the suggestion's own range of the clustered key - see @MissingIndexID */
CREATE TABLE #IndexPlans (StatementID BIGINT NOT NULL, query_plan_hash BINARY(8) NOT NULL, PRIMARY KEY (StatementID, query_plan_hash));

IF @MissingIndexID IS NOT NULL
BEGIN
    INSERT INTO #IndexPlans (StatementID, query_plan_hash)
    SELECT MI.StatementID, MI.query_plan_hash
    FROM #Scope T
    JOIN dbo.QueryStatsPlanMissingIndexes MI WITH (FORCESEEK) ON MI.InstanceID = T.InstanceID
                                                              AND MI.MissingIndexID = @MissingIndexID;
END

/*  The plans that read one index, by the index's own range of the clustered key - see @PlanIndexID.  With both, the
    plans that do both. */
IF @PlanIndexID IS NOT NULL
BEGIN
    IF @MissingIndexID IS NOT NULL
    BEGIN
        DELETE IP
        FROM #IndexPlans IP
        WHERE NOT EXISTS (SELECT 1
                          FROM dbo.QueryStatsPlanIndexes PI
                          WHERE PI.StatementID = IP.StatementID
                          AND PI.query_plan_hash = IP.query_plan_hash
                          AND PI.PlanIndexID = @PlanIndexID);
    END
    ELSE
    BEGIN
        INSERT INTO #IndexPlans (StatementID, query_plan_hash)
        SELECT PI.StatementID, PI.query_plan_hash
        FROM #Scope T
        JOIN dbo.QueryStatsPlanIndexes PI WITH (FORCESEEK) ON PI.InstanceID = T.InstanceID
                                                          AND PI.PlanIndexID = @PlanIndexID;
    END
END

/*
    One pass over the deltas, aggregated at statement and plan grain before anything is joined to them.  The
    statements, their text and the filters on them then apply to a row per statement and plan rather than to
    every interval the window holds - a statement collected every five minutes for a day is 288 raw rows, or 24
    hourly ones.  Whole hours come from the rollup - see @HourFrom.
*/
SELECT F.InstanceID,
       F.StatementID,
       F.query_plan_hash,
       IsCompile = CONVERT(BIT, MAX(CONVERT(TINYINT, F.IsCompile))),
       Executions = SUM(F.execution_count),
       WorkerTime = SUM(F.total_worker_time),
       ElapsedTime = SUM(F.total_elapsed_time),
       LogicalReads = SUM(F.total_logical_reads),
       LogicalWrites = SUM(F.total_logical_writes),
       PhysicalReads = SUM(F.total_physical_reads),
       Spills = SUM(F.total_spills),
       GrantKB = SUM(F.total_grant_kb),
       UsedGrantKB = SUM(F.total_used_grant_kb),
       Rows = SUM(F.total_rows),
       /*  The most cache entries the plan had behind it in one interval.  One for a statement in a procedure;
           for an ad hoc shape, one per literal variant that ran in the interval. */
       MaxPlanCount = MAX(F.MaxPlanCount),
       /*  The window the row's work was done in: from the start of the first interval it ran in to the end of
           the last.  The start rather than the first snapshot, so the running queries link covers all of it. */
       FirstPeriodStart = MIN(F.FirstPeriodStart),
       LastSnapshotDate = MAX(F.LastSnapshotDate)
INTO #Facts
FROM (/* The part hour at the start of the window, from the raw rows */
      SELECT R.*
      FROM #Scope T
      CROSS APPLY (SELECT Q.InstanceID, Q.StatementID, Q.query_plan_hash, Q.IsCompile, Q.execution_count,
                          Q.total_worker_time, Q.total_elapsed_time, Q.total_logical_reads, Q.total_logical_writes,
                          Q.total_physical_reads, Q.total_spills, Q.total_grant_kb, Q.total_used_grant_kb, Q.total_rows,
                          MaxPlanCount = Q.PlanCount, FirstPeriodStart = Q.PeriodStartTime, LastSnapshotDate = Q.SnapshotDate
                   FROM dbo.QueryStats Q WITH (FORCESEEK)
                   WHERE Q.InstanceID = T.InstanceID
                   AND Q.SnapshotDate >= @FromDate
                   AND Q.SnapshotDate < @HourFrom) R
      UNION ALL
      /* The whole hours, from the rollup */
      SELECT H.*
      FROM #Scope T
      CROSS APPLY (SELECT Q.InstanceID, Q.StatementID, Q.query_plan_hash, Q.IsCompile, Q.execution_count,
                          Q.total_worker_time, Q.total_elapsed_time, Q.total_logical_reads, Q.total_logical_writes,
                          Q.total_physical_reads, Q.total_spills, Q.total_grant_kb, Q.total_used_grant_kb, Q.total_rows,
                          Q.MaxPlanCount, Q.FirstPeriodStart, Q.LastSnapshotDate
                   FROM dbo.QueryStats_60MIN Q WITH (FORCESEEK)
                   WHERE Q.InstanceID = T.InstanceID
                   AND Q.SnapshotDate >= @HourFrom
                   AND Q.SnapshotDate < @HourTo) H
      UNION ALL
      /* The part hour at the end */
      SELECT R.*
      FROM #Scope T
      CROSS APPLY (SELECT Q.InstanceID, Q.StatementID, Q.query_plan_hash, Q.IsCompile, Q.execution_count,
                          Q.total_worker_time, Q.total_elapsed_time, Q.total_logical_reads, Q.total_logical_writes,
                          Q.total_physical_reads, Q.total_spills, Q.total_grant_kb, Q.total_used_grant_kb, Q.total_rows,
                          MaxPlanCount = Q.PlanCount, FirstPeriodStart = Q.PeriodStartTime, LastSnapshotDate = Q.SnapshotDate
                   FROM dbo.QueryStats Q WITH (FORCESEEK)
                   WHERE Q.InstanceID = T.InstanceID
                   AND Q.SnapshotDate >= @HourTo
                   AND Q.SnapshotDate < @ToExclusive) R) F
WHERE (@StatementID IS NULL OR F.StatementID = @StatementID)
AND (@QueryHash IS NULL OR F.StatementID IN (SELECT S.StatementID FROM #FamilyStatements S))
/*  The parameter is converted rather than every row's hash.  Not a seek - the plan hash isn't in the key - but a
    filter on the rows the window reads anyway. */
AND (@PlanHash IS NULL OR F.query_plan_hash = CONVERT(BINARY(8), @PlanHash, 1))
AND ((@MissingIndexID IS NULL AND @PlanIndexID IS NULL) OR EXISTS (SELECT 1
                                                                   FROM #IndexPlans IP
                                                                   WHERE IP.StatementID = F.StatementID
                                                                   AND IP.query_plan_hash = F.query_plan_hash))
GROUP BY F.InstanceID, F.StatementID, F.query_plan_hash
OPTION (RECOMPILE);

/*
    Then rolled to whichever grain was asked for.  The extra step pays for two things an aggregate over the
    group cannot give: a distinct count of plan shapes across a family whose variants share plans, and the
    heaviest statement, which is the one whose text a family row has to show.
*/
SELECT F.InstanceID,
       S.DatabaseID,
       GroupKey = CASE @GroupBy
                      /* A statement with no hash is its own family rather than being lumped in with every
                         other hashless statement */
                      WHEN 'Family' THEN ISNULL(CONVERT(VARCHAR(20), S.query_hash, 1), CONCAT('S', S.StatementID))
                      WHEN 'Statement' THEN CONCAT('S', S.StatementID)
                      ELSE CONCAT('S', S.StatementID, '|', CONVERT(VARCHAR(20), F.query_plan_hash, 1))
                  END,
       S.StatementID,
       /* The plan shape as stored, for the plan's missing indexes in the third result */
       F.query_plan_hash,
       /*  0x0 is the stored sentinel for a row with no plan of its own - a rollup, or the roll-up of the plans
           past the per statement cap - so it is shown as blank rather than as a hash that does not exist. */
       PlanHash = NULLIF(CONVERT(VARCHAR(20), F.query_plan_hash, 1), '0x0000000000000000'),
       QueryHash = CONVERT(VARCHAR(20), S.query_hash, 1),
       /* A real object name wins; the placeholders only label a group that has nothing else */
       QueryName = ISNULL(S.SchemaName + '.' + S.ObjectName,
                          CASE S.StatementType
                              WHEN 0 THEN '{Ad hoc}'
                              WHEN 2 THEN '{Other queries}'
                              WHEN 3 THEN '{Other variants}'
                              WHEN 4 THEN '{Other databases}'
                              WHEN 5 THEN '{Ad hoc}'
                          END),
       ObjectName = S.SchemaName + '.' + S.ObjectName,
       IncludesRollup = CONVERT(BIT, CASE WHEN S.StatementType IN (2, 3, 4) THEN 1 ELSE 0 END),
       IsShape = CONVERT(BIT, CASE WHEN S.StatementType = 5 THEN 1 ELSE 0 END),
       /*  Not for a rollup, whose PlanCount is the statements rolled into it rather than cache entries */
       CacheEntries = CASE WHEN S.StatementType IN (2, 3, 4) THEN NULL ELSE F.MaxPlanCount END,
       F.IsCompile,
       F.Executions,
       F.WorkerTime,
       F.ElapsedTime,
       F.LogicalReads,
       F.LogicalWrites,
       F.PhysicalReads,
       F.Spills,
       F.GrantKB,
       F.UsedGrantKB,
       F.Rows,
       F.FirstPeriodStart,
       F.LastSnapshotDate,
       /*  What the collector read from the plan, where one is stored and has been read - see
           dbo.QueryStatsPlans_Upd.  A plan shape, not a rollup's placeholder, is what can have one. */
       HasPlanShape = CASE WHEN F.query_plan_hash <> 0x0000000000000000 THEN 1 ELSE 0 END,
       IsStored = CASE WHEN P.StatementID IS NOT NULL THEN 1 ELSE 0 END,
       IsAnalysed = CASE WHEN P.AnalysisVersion IS NOT NULL THEN 1 ELSE 0 END,
       HasMissingIndex = CASE WHEN P.MissingIndexCount > 0 THEN 1 ELSE 0 END,
       P.MaxMissingIndexImpact,
       HasImplicitConvertSeek = CONVERT(TINYINT, P.HasImplicitConvertSeek),
       HasKeyLookup = CONVERT(TINYINT, P.HasKeyLookup),
       HasScalarUDF = CONVERT(TINYINT, P.HasScalarUDF),
       HasMultiStatementTVF = CONVERT(TINYINT, P.HasMultiStatementTVF),
       HasTableVariable = CONVERT(TINYINT, P.HasTableVariable),
       HasNoJoinPredicate = CONVERT(TINYINT, P.HasNoJoinPredicate),
       HasColumnsWithNoStatistics = CONVERT(TINYINT, P.HasColumnsWithNoStatistics),
       IsForcedPlan = CONVERT(TINYINT, P.IsForcedPlan),
       HasPlanGuide = CASE WHEN P.PlanGuideName IS NOT NULL THEN 1 ELSE 0 END,
       P.EarlyAbortReason,
       P.NonParallelPlanReason,
       P.CompileCPUms,
       P.EstimatedCost,
       /* When the plan was captured: its estimates, and so its reading, are as of then */
       PlanCaptureDate = P.CaptureDate
INTO #Stmt
FROM #Facts F
JOIN dbo.QueryStatements S ON S.StatementID = F.StatementID
/*  Forced to seek: a scan would read every stored plan, which are mostly in row with the attributes */
LEFT JOIN dbo.QueryStatsPlans P WITH (FORCESEEK)
    ON P.StatementID = F.StatementID
    AND P.query_plan_hash = F.query_plan_hash
/*  -1 means the rows whose database could not be resolved on the source, which is a real group a chart slice
    can stand for.  Without it those rows would have to be drilled into with a null, and a null parameter
    means no filter at all - so clicking "{Unknown}" would have opened every database. */
WHERE (@DatabaseID IS NULL
       OR (@DatabaseID = -1 AND S.DatabaseID IS NULL)
       OR S.DatabaseID = @DatabaseID)
AND (@ExcludeRollups = 0 OR S.StatementType NOT IN (2, 3, 4))
/*  Matched against the object and against the statement label, because a chart series is named by whichever
    of the two it has - see the @ObjectName comment above.  The stored short label, which is the column the chart
    names the series from, so the two cannot disagree about where the label was cut. */
AND (@ObjectName IS NULL
     OR S.SchemaName + '.' + S.ObjectName = @ObjectName
     OR S.StatementLabelShort = @ObjectName)
OPTION (RECOMPILE);

/*
    For a database, whether the grid may be missing some of its work - see dbo.QueryStatsDatabaseNote.  The same
    note as the charts give, as a message for the report to show.  Not for a drill-down, which has read only the
    rows it drilled into, so has no instance figures to set the rollup against.  #Facts is from before the
    database filter, so it has them otherwise.
*/
IF @DatabaseID > 0 AND @StatementID IS NULL AND @QueryHash IS NULL AND @PlanHash IS NULL AND @ObjectName IS NULL AND @MissingIndexID IS NULL AND @PlanIndexID IS NULL
BEGIN
    DECLARE @Note NVARCHAR(500)

    SELECT @Note = dbo.QueryStatsDatabaseNote(
                       /* 0 rather than NULL for a window with no rows at all, which is the empty case the note is for */
                       ISNULL(MAX(CASE WHEN S.DatabaseID = @DatabaseID THEN 1 ELSE 0 END), 0),
                       SUM(CASE WHEN S.StatementType = 4 THEN F.WorkerTime END),
                       SUM(F.WorkerTime))
    FROM #Facts F
    JOIN dbo.QueryStatements S ON S.StatementID = F.StatementID

    /* As an argument rather than the message itself, which RAISERROR would read the % in as a format */
    IF @Note IS NOT NULL
        RAISERROR('%s', 0, 1, @Note) WITH NOWAIT;
END

SELECT InstanceID,
       DatabaseID,
       GroupKey,
       QueryHash = MAX(QueryHash),
       /*  Shown whenever the group ran under one plan shape, not only at the plan grain.  Most statements have
           a single plan, so this is populated in the ordinary case and blank exactly where it would be a lie -
           and blank then means something, because the Plans column says how many there were. */
       PlanHash = CASE WHEN COUNT(DISTINCT PlanHash) = 1 THEN MAX(PlanHash) END,
       /* The heaviest statement in the group.  DENSE_RANK rather than ROW_NUMBER because a statement can
          appear once per plan shape here, and all of its rows have to carry the same rank. */
       StatementID = MIN(CASE WHEN StatementRank = 1 THEN StatementID END),
       /* The heaviest statement with a plan of its own, whose plan stands for the group's where the group ran under
          one plan shape - see PlanHash.  Not the heaviest statement, which can be a rollup with no plan at all. */
       PlanStatementID = MIN(CASE WHEN PlanStatementRank = 1 AND PlanHash IS NOT NULL THEN StatementID END),
       PlanIsShape = CONVERT(BIT, MAX(CASE WHEN PlanStatementRank = 1 AND PlanHash IS NOT NULL THEN CONVERT(TINYINT, IsShape) ELSE 0 END)),
       /* The group's ad hoc shape, where it has one - at most one, since a shape is a family's ad hoc part */
       ShapeStatementID = MAX(CASE WHEN IsShape = 1 THEN StatementID END),
       /* Its busiest plan's most cache entries in one interval: roughly how many texts the row stands for */
       CacheEntries = MAX(CacheEntries),
       /* Only rollups, with no statement in them to look up anywhere else */
       AllRollup = CONVERT(BIT, MIN(CONVERT(TINYINT, IncludesRollup))),
       StatementCount = COUNT(DISTINCT StatementID),
       /* Distinct shapes, not a sum over statements: the variants of one family usually share a plan */
       /*  Real plan shapes only.  A rollup row has no plan of its own, so it neither inflates the count of a
           family it sits in nor claims a plan of its own - it comes back blank, like its hash. */
       PlanCount = NULLIF(COUNT(DISTINCT PlanHash), 0),
       QueryName = ISNULL(MAX(CASE WHEN QueryName NOT LIKE '{%' THEN QueryName END), MIN(QueryName)),
       /*  The object the object execution stats link opens.  Only where the group belongs to one object: a
           shape can be shared by statements in several procedures, and the name shown for it is then just one
           of them, so linking it would open stats for part of the row and present them as the whole. */
       ObjectName = CASE WHEN MIN(ObjectName) = MAX(ObjectName) THEN MAX(ObjectName) END,
       IncludesRollup = CONVERT(BIT, MAX(CONVERT(TINYINT, IncludesRollup))),
       IsCompile = CONVERT(BIT, MAX(CONVERT(TINYINT, IsCompile))),
       Executions = SUM(Executions),
       WorkerTime = SUM(WorkerTime),
       ElapsedTime = SUM(ElapsedTime),
       LogicalReads = SUM(LogicalReads),
       LogicalWrites = SUM(LogicalWrites),
       PhysicalReads = SUM(PhysicalReads),
       Spills = SUM(Spills),
       GrantKB = SUM(GrantKB),
       UsedGrantKB = SUM(UsedGrantKB),
       Rows = SUM(Rows),
       FirstPeriodStart = MIN(FirstPeriodStart),
       LastSnapshotDate = MAX(LastSnapshotDate),
       /*  The plans of the group: a row of #Stmt is one statement under one plan shape, so these count plans as
           the Plans column does at the plan grain, a statement's plan shape each */
       PlanShapes = SUM(HasPlanShape),
       StoredPlans = SUM(IsStored),
       AnalysedPlans = SUM(IsAnalysed),
       MissingIndexPlans = SUM(HasMissingIndex),
       MaxMissingIndexImpact = MAX(MaxMissingIndexImpact),
       /*  The plan the highest impact is from, for the Missing Index % link.  Not the row's plan - see PlanStatementID -
           which can be another statement's compile of the same plan shape, with suggestions of its own, or one of
           several plan shapes. */
       MissingIndexStatementID = MAX(CASE WHEN ImpactRank = 1 AND MaxMissingIndexImpact IS NOT NULL THEN StatementID END),
       MissingIndexPlanHash = MAX(CASE WHEN ImpactRank = 1 AND MaxMissingIndexImpact IS NOT NULL THEN PlanHash END),
       /* Any of the group's plans */
       HasImplicitConvertSeek = MAX(HasImplicitConvertSeek),
       HasKeyLookup = MAX(HasKeyLookup),
       HasScalarUDF = MAX(HasScalarUDF),
       HasMultiStatementTVF = MAX(HasMultiStatementTVF),
       HasTableVariable = MAX(HasTableVariable),
       HasNoJoinPredicate = MAX(HasNoJoinPredicate),
       HasColumnsWithNoStatistics = MAX(HasColumnsWithNoStatistics),
       IsForcedPlan = MAX(IsForcedPlan),
       HasPlanGuide = MAX(HasPlanGuide),
       EarlyAbortReason = MAX(EarlyAbortReason),
       NonParallelPlanReason = MAX(NonParallelPlanReason),
       CompileCPUms = MAX(CompileCPUms),
       EstimatedCost = MAX(EstimatedCost),
       OldestPlanCapture = MIN(PlanCaptureDate)
INTO #Agg
/* Two passes rather than one: a window function cannot be ranked by another window function, so the
   per statement total is materialised first and ranked second. */
FROM (SELECT *,
             StatementRank = DENSE_RANK() OVER (PARTITION BY InstanceID, DatabaseID, GroupKey
                                                ORDER BY StatementWorkerTime DESC, StatementID),
             PlanStatementRank = DENSE_RANK() OVER (PARTITION BY InstanceID, DatabaseID, GroupKey
                                                    ORDER BY CASE WHEN PlanHash IS NULL THEN 1 ELSE 0 END,
                                                             StatementWorkerTime DESC, StatementID),
             /* A row of #Stmt is one plan, so this picks one: the highest impact, and the busier on a tie */
             ImpactRank = ROW_NUMBER() OVER (PARTITION BY InstanceID, DatabaseID, GroupKey
                                             ORDER BY CASE WHEN MaxMissingIndexImpact IS NULL THEN 1 ELSE 0 END,
                                                      MaxMissingIndexImpact DESC, WorkerTime DESC, StatementID, PlanHash)
      FROM (SELECT *,
                   StatementWorkerTime = SUM(WorkerTime) OVER (PARTITION BY InstanceID, DatabaseID, GroupKey, StatementID)
            FROM #Stmt) W) X
GROUP BY InstanceID, DatabaseID, GroupKey
OPTION (RECOMPILE);

SELECT TOP (@Top)
       A.InstanceID,
       I.InstanceDisplayName AS Instance,
       D.name AS [Database],
       A.QueryName,
       A.ObjectName,
       /*
           The statement, carved out of the batch text with the offsets, exactly as the running queries view
           does it - or, where the row includes an ad hoc shape, the shape's template.  That covers a family
           row too: a family is a shape, and its ad hoc part is the part with variants.  A family of statements
           in procedures alone shows its heaviest statement's text.
       */
       ST.StatementText,
       /*  The statement the text is from, for the batch link.  The whole batch is not returned: for a statement
           inside a procedure it is the procedure's definition, and up to a thousand of those is a lot to send
           for the one a reader opens.  The grid fetches it when it is clicked - see
           dbo.QueryStatementBatchText_Get - and says which it is, a batch or a shape's example. */
       TextStatementID = S.StatementID,
       ViewBatch = CASE WHEN S.StatementType IN (2, 3, 4) THEN NULL
                        WHEN S.StatementType = 5 THEN 'Example'
                        ELSE 'View'
                   END,
       /*  The running queries caught with the row's query hash, in the window its work was done in - see the
           Running Queries column.  Not for a row of rollups, which has nothing of its own to match on. */
       RunningQueries = CASE WHEN A.QueryHash IS NOT NULL AND A.AllRollup = 0 THEN 'View' END,
       /*  The plan of the row's plan shape, where it ran under one - see PlanHash.  View where one is stored -
           captured with the statistics, or fetched since - Example where that is an ad hoc shape's, which is one
           variant's, and Find where none is: the grid then asks the monitored instance for it, which finds it for
           as long as it stays cached. */
       ViewPlan = CASE WHEN A.PlanStatementID IS NULL OR A.PlanHash IS NULL THEN NULL
                       WHEN NOT EXISTS (SELECT 1
                                        FROM dbo.QueryStatsPlans P
                                        WHERE P.StatementID = A.PlanStatementID
                                        AND P.query_plan_hash = CONVERT(BINARY(8), A.PlanHash, 1)) THEN 'Find'
                       WHEN A.PlanIsShape = 1 THEN 'Example'
                       ELSE 'View'
                  END,
       A.PlanStatementID,
       A.QueryHash,
       A.PlanHash,
       A.StatementID,
       A.StatementCount,
       A.PlanCount,
       A.CacheEntries,
       A.IncludesRollup,
       A.IsCompile,
       A.Executions,
       CPUms = A.WorkerTime / 1000.0,
       AvgCPUms = A.WorkerTime / 1000.0 / NULLIF(A.Executions, 0),
       DurationMs = A.ElapsedTime / 1000.0,
       AvgDurationMs = A.ElapsedTime / 1000.0 / NULLIF(A.Executions, 0),
       /* Share of the CPU this instance accounted for in the window, rollups included, so the column sums
          to 100 rather than to whatever fraction the top N happens to cover */
       PercentCPU = 100.0 * A.WorkerTime / NULLIF(A.InstanceWorkerTime, 0),
       /*
           Normalised against the time the collection covered rather than against the window, so the figure
           means the same thing whatever window is asked for and whether or not the service was running for
           all of it.  ms/sec is the house convention (see ObjectExecutionStats_Get): 1000 means one core
           fully busy.  Per core divides by the instance's cpu_count, so 100 means the whole box.
       */
       CPUmsPerSec = A.WorkerTime * 1000.0 / NULLIF(C.CoveredMicroseconds, 0),
       CPUmsPerSecPerCore = A.WorkerTime * 1000.0 / NULLIF(C.CoveredMicroseconds, 0) / NULLIF(I.cpu_count, 0),
       DurationMsPerSec = A.ElapsedTime * 1000.0 / NULLIF(C.CoveredMicroseconds, 0),
       ExecutionsPerMin = A.Executions * 60000000.0 / NULLIF(C.CoveredMicroseconds, 0),
       A.LogicalReads,
       A.LogicalWrites,
       A.PhysicalReads,
       A.Spills,
       /*
           Averages rather than totals.  A summed grant is grant size multiplied by how often the query ran, so
           a small grant executed often reads the same as a large one executed once, and says nothing about
           either.  The running totals are diffed, so dividing one by the executions is exact at every grain.
           A max is not offered because it cannot be diffed: max_grant_kb spans the plan's whole life in cache,
           not the window, and for one plan the grant is sized at compile time so the average is usually the
           same figure anyway.
       */
       AvgGrantKB = A.GrantKB * 1.0 / NULLIF(A.Executions, 0),
       AvgUsedGrantKB = A.UsedGrantKB * 1.0 / NULLIF(A.Executions, 0),
       GrantUsedPercent = 100.0 * A.UsedGrantKB / NULLIF(A.GrantKB, 0),
       A.Rows,
       A.FirstPeriodStart,
       A.LastSnapshotDate,
       A.DatabaseID,
       /*
           What the row's plans say about themselves - see dbo.QueryStatsPlans_Upd.  Only for plans the
           collection captured or the grid fetched, and read when they were: the heaviest plans, not every plan.
           The highest impact of any of the row's plans; blank when none of them wanted an index, or none has been
           read - which Plan Warnings tells apart.
       */
       MissingIndexImpact = A.MaxMissingIndexImpact,
       /* The plan that impact is from, which the Missing Index % link opens */
       A.MissingIndexStatementID,
       A.MissingIndexPlanHash,
       /*  {No plan captured}: none of the row's plans is stored - past the collection's cap or threshold - so there
           is nothing to read until one is fetched from the grid.  {Not analysed}: stored, but not read yet. */
       PlanWarnings = CASE WHEN A.PlanShapes > 0 AND A.StoredPlans = 0 THEN '{No plan captured}'
                           WHEN A.StoredPlans > 0 AND A.AnalysedPlans = 0 THEN '{Not analysed}'
                           ELSE NULLIF(STUFF(CONCAT(
                                    CASE WHEN A.MissingIndexPlans > 0 THEN ', Missing index' END,
                                    CASE WHEN A.MissingIndexPlans > 0 AND A.MissingIndexPlans < A.AnalysedPlans
                                         THEN CONCAT(' (', A.MissingIndexPlans, ' of ', A.AnalysedPlans, ' plans)') END,
                                    CASE WHEN A.HasImplicitConvertSeek = 1 THEN ', Implicit conversion prevents seek' END,
                                    CASE WHEN A.HasScalarUDF = 1 THEN ', Scalar UDF' END,
                                    CASE WHEN A.HasMultiStatementTVF = 1 THEN ', Multi-statement TVF' END,
                                    CASE WHEN A.HasTableVariable = 1 THEN ', Table variable' END,
                                    CASE WHEN A.HasNoJoinPredicate = 1 THEN ', No join predicate' END,
                                    CASE WHEN A.HasColumnsWithNoStatistics = 1 THEN ', Columns with no statistics' END,
                                    CASE A.EarlyAbortReason WHEN 'TimeOut' THEN ', Optimizer timeout'
                                                            WHEN 'MemoryLimitExceeded' THEN ', Optimizer memory limit' END,
                                    CASE WHEN A.HasKeyLookup = 1 THEN ', Key lookup' END,
                                    CASE WHEN A.IsForcedPlan = 1 THEN ', Forced plan' END,
                                    CASE WHEN A.HasPlanGuide = 1 THEN ', Plan guide' END), 1, 2, ''), '')
                      END,
       A.NonParallelPlanReason,
       A.CompileCPUms,
       A.EstimatedCost,
       /*  The oldest capture of the row's plans: what they say about themselves is as of then.  A plan shape that still
           runs has its plan replaced, reading and all, once the stored one is a week old - see dbo.QueryStatsPlans_Upd */
       PlanCaptured = A.OldestPlanCapture
FROM (/* The instance's total before the missing index filter, so CPU % stays a share of all its work */
      SELECT *,
             InstanceWorkerTime = SUM(WorkerTime) OVER (PARTITION BY InstanceID)
      FROM #Agg) A
JOIN dbo.Instances I ON I.InstanceID = A.InstanceID
LEFT JOIN dbo.Databases D ON D.DatabaseID = A.DatabaseID
LEFT JOIN #Coverage C ON C.InstanceID = A.InstanceID
/*
    Text is collected separately from the statistics and capped per collection, so a statement can be stored
    for an interval or two before its text arrives.  Outer joins throughout: a row with no text yet is still
    a row worth showing.
*/
LEFT JOIN dbo.QueryStatements S ON S.StatementID = ISNULL(A.ShapeStatementID, A.StatementID)
OUTER APPLY dbo.QueryStatementText(S.sql_handle, S.statement_start_offset, S.statement_end_offset,
                                   S.StatementType, S.StatementTemplate) ST
WHERE (@MissingIndexOnly = 0 OR A.MissingIndexPlans > 0)
ORDER BY A.WorkerTime DESC
OPTION (RECOMPILE);

/*
    Result 2: whether the window above can be trusted, per instance.  Unattributed work is work the
    collection could not diff - a plan seen for the first time with an old compile time - so it is reported as
    a share of the total rather than hidden.  The collector estimates the window's share of it rather than
    sending the plans' whole life in cache, so the share compares like with like.

    Blank for a database: unattributed work is only known for the instance, and as a share of one database's
    work it would be the instance's problem drawn at the size of the database's.
*/
SELECT I.InstanceDisplayName AS Instance,
       C.Collections,
       C.SkippedCollections,
       C.FirstCollections,
       CoveredMinutes = C.CoveredMicroseconds / 60000000.0,
       WindowMinutes = DATEDIFF(second, @FromDate, @ToDate) / 60.0,
       UnattributedCPUms = CASE WHEN @DatabaseID IS NULL THEN C.UnattributedWorkerTime / 1000.0 END,
       UnattributedExecutions = CASE WHEN @DatabaseID IS NULL THEN C.UnattributedExecutions END,
       PercentUnattributed = CASE WHEN @DatabaseID IS NULL
                                  THEN 100.0 * C.UnattributedWorkerTime
                                       / NULLIF(C.UnattributedWorkerTime + ISNULL(A.WorkerTime, 0), 0) END,
       RolledUpCPUms = ISNULL(A.RollupWorkerTime, 0) / 1000.0,
       PercentRolledUp = 100.0 * ISNULL(A.RollupWorkerTime, 0) / NULLIF(A.WorkerTime, 0),
       C.BaselineEvictions,
       C.MaxReadDurationMs
FROM #Coverage C
JOIN dbo.Instances I ON I.InstanceID = C.InstanceID
OUTER APPLY (SELECT SUM(G.WorkerTime) AS WorkerTime,
                    SUM(CASE WHEN G.IncludesRollup = 1 THEN G.WorkerTime ELSE 0 END) AS RollupWorkerTime
             FROM #Agg G
             WHERE G.InstanceID = C.InstanceID) A
ORDER BY I.InstanceDisplayName
OPTION (RECOMPILE);

/*
    Result 3: the missing indexes the window's plans wanted - every plan in it with the filters above, not only the
    top rows of the first result, so an index wanted by many small queries is not hidden behind the big ones.  Each
    with the work of the plans that wanted it: a plan's own figures, not its statement's under other plans.

    Ranked by the estimated benefit, the plans' CPU weighted by the impact each gave: the optimizer's estimate of what
    the index would save, in the units of what was actually spent.  A high impact on a query that hardly ran is
    ranked below a moderate one on the busiest query.  A plan that wanted two indexes counts its work against both,
    so the CPU column does not add up to the instance's.

    From a plan's suggestions by the child table's nonclustered index, then to the suggestion by its clustered key.
    Only the plans that have been read and wanted an index are joined, which is a small part of the window.

    Each with the plan that gave the most of its benefit, for the Plan link: the plan the index would save the most CPU
    in, by the optimizer's estimate.  One that wanted the index, so always one that is stored.
*/
SELECT X.InstanceID,
       X.MissingIndexID,
       Statements = COUNT(DISTINCT X.StatementID),
       Plans = COUNT(*),
       Executions = SUM(X.Executions),
       WorkerTime = SUM(X.WorkerTime),
       BenefitWorkerTime = SUM(X.WorkerTime * X.Impact / 100.0),
       MaxImpact = MAX(X.Impact),
       OldestPlanCapture = MIN(X.PlanCaptureDate),
       TopStatementID = MAX(CASE WHEN X.PlanRank = 1 THEN X.StatementID END),
       TopPlanHash = MAX(CASE WHEN X.PlanRank = 1 THEN X.query_plan_hash END)
INTO #MissingIndex
FROM (SELECT PMI.InstanceID,
             PMI.MissingIndexID,
             St.StatementID,
             St.query_plan_hash,
             St.Executions,
             St.WorkerTime,
             St.PlanCaptureDate,
             PMI.Impact,
             PlanRank = ROW_NUMBER() OVER (PARTITION BY PMI.InstanceID, PMI.MissingIndexID
                                           ORDER BY St.WorkerTime * PMI.Impact DESC, St.StatementID, St.query_plan_hash)
      FROM #Stmt St
      JOIN dbo.QueryStatsPlanMissingIndexes PMI WITH (FORCESEEK) ON PMI.StatementID = St.StatementID
                                                                  AND PMI.query_plan_hash = St.query_plan_hash
      WHERE St.HasMissingIndex = 1) X
GROUP BY X.InstanceID, X.MissingIndexID;

SELECT TOP (@Top)
       M.InstanceID,
       M.MissingIndexID,
       MI.DatabaseID,
       I.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = MI.SchemaName + N'.' + MI.TableName,
       /*  The names apart, unquoted, for the Create Index link: it reads the table's definition, and its other
           suggestions, by them - a name can hold a dot */
       MI.SchemaName,
       ObjectName = MI.TableName,
       MI.EqualityColumns,
       MI.InequalityColumns,
       MI.IncludedColumns,
       M.MaxImpact,
       EstimatedBenefitCPUms = M.BenefitWorkerTime / 1000.0,
       CPUms = M.WorkerTime / 1000.0,
       M.Executions,
       M.Statements,
       M.Plans,
       /*  The plan that gave the most of the benefit - see #MissingIndex.  Example where it is an ad hoc shape's, which is
           one variant's text and values, as the first result labels it. */
       ViewPlan = CASE WHEN TS.StatementType = 5 THEN 'Example' ELSE 'View' END,
       PlanStatementID = M.TopStatementID,
       PlanHash = CONVERT(VARCHAR(20), M.TopPlanHash, 1),
       /*  Other suggestions for the same table in this result, before the top: several on one table are often best
           met by one index rather than each of them */
       OtherSuggestionsOnTable = COUNT(*) OVER (PARTITION BY M.InstanceID, MI.DatabaseID, MI.SchemaName, MI.TableName) - 1,
       /*  The statement, for the cell and an export: equality columns then inequality columns as the key, as
           the optimizer gives them, and the rest included, named after the table and its key columns.  USE comes first, on
           a line of its own, as the grid can list several databases.  The link opens it checked against the
           table's indexes and its other suggestions - see MissingIndexScriptLinkColumnInfo. */
       CreateIndex = CONCAT(N'USE ' + QUOTENAME(D.name) + N';' + NCHAR(13) + NCHAR(10),
                            N'CREATE NONCLUSTERED INDEX ',
                            QUOTENAME(LEFT(N'IX_' + MI.TableName + N'_' + REPLACE(REPLACE(REPLACE(K.KeyColumns, N'[', N''), N']', N''), N', ', N'_'), 128)),
                            N' ON ', QUOTENAME(MI.SchemaName), N'.', QUOTENAME(MI.TableName), N' (', K.KeyColumns, N')',
                            CONVERT(NVARCHAR(MAX), N' INCLUDE (') + MI.IncludedColumns + N')',
                            N';'),
       MI.FirstSeen,
       /* The oldest of the plans that wanted it: the impact is as of then */
       PlanCaptured = M.OldestPlanCapture
FROM #MissingIndex M
JOIN dbo.MissingIndexes MI ON MI.InstanceID = M.InstanceID AND MI.MissingIndexID = M.MissingIndexID
JOIN dbo.Instances I ON I.InstanceID = M.InstanceID
LEFT JOIN dbo.Databases D ON D.DatabaseID = MI.DatabaseID
LEFT JOIN dbo.QueryStatements TS ON TS.StatementID = M.TopStatementID
/*  Not CONCAT_WS, which the repository's oldest supported version lacks.  NVARCHAR(MAX), as are the pieces of CreateIndex:
    with only bounded inputs, + and CONCAT stop at 4,000 characters, and two column lists can be longer */
CROSS APPLY (SELECT KeyColumns = ISNULL(CONVERT(NVARCHAR(MAX), MI.EqualityColumns), N'')
                                 + CASE WHEN MI.EqualityColumns IS NOT NULL AND MI.InequalityColumns IS NOT NULL THEN N', ' ELSE N'' END
                                 + ISNULL(MI.InequalityColumns, N'')) K
ORDER BY M.BenefitWorkerTime DESC, M.MaxImpact DESC
OPTION (RECOMPILE);
