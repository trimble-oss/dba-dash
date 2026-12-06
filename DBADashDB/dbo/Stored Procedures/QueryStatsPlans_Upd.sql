CREATE PROC dbo.QueryStatsPlans_Upd (
    @InstanceID INT,
    @Plans dbo.QueryStatsPlan READONLY
)
AS
/*
    Store query stats plans, each with what the collector read from it: the plan itself and its own columns on
    dbo.QueryStatsPlans, the indexes it wanted in dbo.MissingIndexes and dbo.QueryStatsPlanMissingIndexes, and the
    indexes it reads in dbo.PlanIndexes and dbo.QueryStatsPlanIndexes.  Called by dbo.QueryStats_Upd for the
    collection's plans, and by dbo.QueryStatsPlan_Add for a plan the grid fetched.

    The reading is done in the collector, where the plan's text already is - one forward-only pass, about 0.1 ms for
    a typical plan.  Done here with XQuery over the stored plans it measured around a hundred times that, on the one
    server every instance's import shares.  What arrives is a small document of what was found, cheap to shred.

    A plan and its reading are always stored together, so the reading is of the plan that is kept.  Two compiles of
    one plan shape run the same operators, but their estimates are their own - a missing index's impact among them -
    so a reading kept against a different compile's plan would disagree with the plan it is shown beside.

    The collector sends a plan shape's plan once a day while it runs.  The stored one is replaced, reading and all:
      - when it has no reading, or an older version's: stored by an older service, or before the reading changed
      - when it is more than @RefreshAfterDays older than the one sent.  The optimizer's estimates follow the data,
        so a plan compiled a year ago can want an index far more or far less than the same query does now.
    Otherwise the plan sent again costs a lookup and nothing more.  A plan sent without a reading, by an older service,
    is stored where there is none, and never replaces one: its reading would be lost, or left against another plan.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

/*  A week: no reading is much more than a week behind the plan shape it is of, for a write per plan shape a week */
DECLARE @RefreshAfterDays INT = 7;

CREATE TABLE #Plans (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    query_plan_compressed VARBINARY(MAX) NOT NULL,
    CaptureDate DATETIME2(3) NOT NULL,
    Analysis XML NULL,
    Version TINYINT NULL,
    IsStored BIT NOT NULL,
    PRIMARY KEY (StatementID, query_plan_hash)
);

/*  Forced to seek, for the reason dbo.QueryStats_Upd gives: imports for different instances run in parallel, and
    a scan would wait on another import's locks while holding its own. */
INSERT INTO #Plans (StatementID, query_plan_hash, query_plan_compressed, CaptureDate, Analysis, Version, IsStored)
SELECT A.StatementID,
       A.query_plan_hash,
       A.query_plan_compressed,
       A.CaptureDate,
       /* Only a reading with a version is one: without, it is as though none was sent */
       CASE WHEN V.Version IS NOT NULL THEN X.Analysis END,
       V.Version,
       IsStored = CASE WHEN P.StatementID IS NULL THEN 0 ELSE 1 END
FROM @Plans A
/*  TRY_CONVERT: a reading that isn't XML is left out rather than failing the import it came with, which would
    lose the interval's statistics over an attribute of one plan.  The plan is then as one sent without a reading. */
CROSS APPLY (SELECT TRY_CONVERT(XML, A.PlanAnalysis) AS Analysis) X
CROSS APPLY (SELECT X.Analysis.value('(/PlanAnalysis/@Version)[1]', 'tinyint') AS Version) V
LEFT JOIN dbo.QueryStatsPlans P WITH (FORCESEEK)
    ON P.StatementID = A.StatementID
    AND P.query_plan_hash = A.query_plan_hash
WHERE P.StatementID IS NULL
OR (V.Version IS NOT NULL
    AND (P.AnalysisVersion IS NULL
         OR P.AnalysisVersion < V.Version
         /*  Not by an older version's reading than the one stored, whose service has not been upgraded yet */
         OR (P.AnalysisVersion = V.Version AND P.CaptureDate < DATEADD(d, -@RefreshAfterDays, A.CaptureDate))));

IF @@ROWCOUNT = 0
    RETURN;

/*
    The suggestions, by database.  The database is looked up by name on the plan's instance, as the statements'
    are: one DBA Dash doesn't know - dropped or renamed since - has no row to belong to, and is left out here.  The
    plan's own count still has it.
*/
CREATE TABLE #Index (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    DatabaseID INT NOT NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    TableName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    EqualityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    InequalityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    IncludedColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    ColumnsHash BINARY(32) NOT NULL,
    Impact REAL NOT NULL,
    MissingIndexID INT NULL
);

INSERT INTO #Index (StatementID, query_plan_hash, DatabaseID, SchemaName, TableName, EqualityColumns,
                    InequalityColumns, IncludedColumns, ColumnsHash, Impact)
SELECT A.StatementID,
       A.query_plan_hash,
       D.DatabaseID,
       I.SchemaName,
       I.TableName,
       I.EqualityColumns,
       I.InequalityColumns,
       I.IncludedColumns,
       /*  Exactly dbo.MissingIndexes.ColumnsHash, to look a suggestion up by - the first argument as NVARCHAR(MAX) so
           the lists aren't cut at 4,000 characters, as there.  Each NVARCHAR(4000) as the table's columns are, so the
           hash is of the same bytes. */
       CONVERT(BINARY(32), HASHBYTES('SHA2_256', CONCAT(CONVERT(NVARCHAR(MAX), I.EqualityColumns), N'|', I.InequalityColumns, N'|', I.IncludedColumns))),
       I.Impact
FROM #Plans A
CROSS APPLY A.Analysis.nodes('/PlanAnalysis/MissingIndex') N(MI)
CROSS APPLY (SELECT N.MI.value('@Database', 'nvarchar(128)') AS DatabaseName,
                    N.MI.value('@Schema', 'nvarchar(128)') AS SchemaName,
                    N.MI.value('@Table', 'nvarchar(128)') AS TableName,
                    N.MI.value('@Equality', 'nvarchar(4000)') AS EqualityColumns,
                    N.MI.value('@Inequality', 'nvarchar(4000)') AS InequalityColumns,
                    N.MI.value('@Include', 'nvarchar(4000)') AS IncludedColumns,
                    ISNULL(N.MI.value('@Impact', 'float'), 0) AS Impact) I
JOIN dbo.Databases D
    ON D.InstanceID = @InstanceID
    AND D.name = I.DatabaseName
    AND D.IsActive = 1
WHERE A.Version IS NOT NULL
AND I.SchemaName IS NOT NULL
AND I.TableName IS NOT NULL
AND (I.EqualityColumns IS NOT NULL OR I.InequalityColumns IS NOT NULL);

/*  The indexes each plan reads (version 3 on), by database as the suggestions are.  A plan reads each once - the
    collector lists every index once with every way it is read - so this is a row per plan and index. */
CREATE TABLE #PlanIndex (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    DatabaseID INT NOT NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    TableName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    IsSeek BIT NOT NULL,
    IsScan BIT NOT NULL,
    IsLookup BIT NOT NULL,
    ForcedIndex BIT NOT NULL,
    ForceSeek BIT NOT NULL,
    ForceScan BIT NOT NULL,
    PlanIndexID INT NULL
);

INSERT INTO #PlanIndex (StatementID, query_plan_hash, DatabaseID, SchemaName, TableName, IndexName, IsSeek, IsScan,
                        IsLookup, ForcedIndex, ForceSeek, ForceScan)
SELECT A.StatementID,
       A.query_plan_hash,
       D.DatabaseID,
       I.SchemaName,
       I.TableName,
       I.IndexName,
       ISNULL(N.X.value('@Seek', 'bit'), 0),
       ISNULL(N.X.value('@Scan', 'bit'), 0),
       ISNULL(N.X.value('@Lookup', 'bit'), 0),
       ISNULL(N.X.value('@ForcedIndex', 'bit'), 0),
       ISNULL(N.X.value('@ForceSeek', 'bit'), 0),
       ISNULL(N.X.value('@ForceScan', 'bit'), 0)
FROM #Plans A
CROSS APPLY A.Analysis.nodes('/PlanAnalysis/Index') N(X)
CROSS APPLY (SELECT N.X.value('@Database', 'nvarchar(128)') AS DatabaseName,
                    N.X.value('@Schema', 'nvarchar(128)') AS SchemaName,
                    N.X.value('@Table', 'nvarchar(128)') AS TableName,
                    N.X.value('@Name', 'nvarchar(128)') AS IndexName) I
JOIN dbo.Databases D
    ON D.InstanceID = @InstanceID
    AND D.name = I.DatabaseName
    AND D.IsActive = 1
WHERE A.Version IS NOT NULL
AND I.SchemaName IS NOT NULL
AND I.TableName IS NOT NULL
AND I.IndexName IS NOT NULL;

/* The plans written, new or replaced: only those take the reading they came with */
CREATE TABLE #Written (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    PRIMARY KEY (StatementID, query_plan_hash)
);

BEGIN TRAN;

/*  Locked while checked, so a plan the grid fetches as the collection sends it is stored once rather than one of them
    failing on the key.  One stored in between by the other is left as it is, with its own reading. */
INSERT INTO dbo.QueryStatsPlans (StatementID, query_plan_hash, query_plan_compressed, CaptureDate)
OUTPUT inserted.StatementID, inserted.query_plan_hash INTO #Written (StatementID, query_plan_hash)
SELECT N.StatementID,
       N.query_plan_hash,
       N.query_plan_compressed,
       N.CaptureDate
FROM #Plans N
WHERE N.IsStored = 0
AND NOT EXISTS (SELECT 1
                FROM dbo.QueryStatsPlans P WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                WHERE P.StatementID = N.StatementID
                AND P.query_plan_hash = N.query_plan_hash);

/*  The stored plan replaced by the one its reading is of - see the header.  The reading is replaced below, in the
    same transaction, so the two are never seen apart.

    The test that chose it is made again here, against the row as it is now: #Plans was filled without holding a
    lock, so another call - an import and the grid's fetch of the same plan - can have replaced it since, with a
    newer reading or a later plan, and that must stand.  The update's lock on the row makes it wait for the other to
    commit, and the test then reads what it committed.  A row that no longer qualifies isn't written, so it doesn't
    take this reading either. */
UPDATE P
    SET P.query_plan_compressed = N.query_plan_compressed,
        P.CaptureDate = N.CaptureDate
OUTPUT inserted.StatementID, inserted.query_plan_hash INTO #Written (StatementID, query_plan_hash)
FROM dbo.QueryStatsPlans P WITH (FORCESEEK)
JOIN #Plans N
    ON N.StatementID = P.StatementID
    AND N.query_plan_hash = P.query_plan_hash
WHERE N.IsStored = 1
AND (P.AnalysisVersion IS NULL
     OR P.AnalysisVersion < N.Version
     OR (P.AnalysisVersion = N.Version AND P.CaptureDate < DATEADD(d, -@RefreshAfterDays, N.CaptureDate)));

/*
    Suggestions seen for the first time.  Locked while checked, so two imports wanting the same new index - two
    plans on one instance's database, imported at once - store it once rather than one of them failing on the
    unique index.  The instance leads the key, so the locks never reach another instance's suggestions.
*/
INSERT INTO dbo.MissingIndexes (InstanceID, DatabaseID, SchemaName, TableName, EqualityColumns, InequalityColumns,
                                IncludedColumns, FirstSeen)
SELECT @InstanceID,
       I.DatabaseID,
       I.SchemaName,
       I.TableName,
       MAX(I.EqualityColumns),
       MAX(I.InequalityColumns),
       MAX(I.IncludedColumns),
       SYSUTCDATETIME()
FROM #Index I
WHERE EXISTS (SELECT 1
              FROM #Written W
              WHERE W.StatementID = I.StatementID
              AND W.query_plan_hash = I.query_plan_hash)
AND NOT EXISTS (SELECT 1
                FROM dbo.MissingIndexes M WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                WHERE M.InstanceID = @InstanceID
                AND M.DatabaseID = I.DatabaseID
                AND M.TableName = I.TableName
                AND M.SchemaName = I.SchemaName
                AND M.ColumnsHash = I.ColumnsHash)
GROUP BY I.DatabaseID, I.SchemaName, I.TableName, I.ColumnsHash;

UPDATE I
    SET I.MissingIndexID = M.MissingIndexID
FROM #Index I
JOIN dbo.MissingIndexes M WITH (FORCESEEK)
    ON M.InstanceID = @InstanceID
    AND M.DatabaseID = I.DatabaseID
    AND M.TableName = I.TableName
    AND M.SchemaName = I.SchemaName
    AND M.ColumnsHash = I.ColumnsHash;

/* The replaced plan's suggestions - by the plan, the nonclustered index */
DELETE C
FROM dbo.QueryStatsPlanMissingIndexes C WITH (FORCESEEK)
JOIN #Written W
    ON W.StatementID = C.StatementID
    AND W.query_plan_hash = C.query_plan_hash;

/*  Grouped because one plan can want the same index twice - two statements of a conditional - and the impact
    kept is the larger. */
INSERT INTO dbo.QueryStatsPlanMissingIndexes (InstanceID, MissingIndexID, StatementID, query_plan_hash, Impact)
SELECT @InstanceID,
       I.MissingIndexID,
       I.StatementID,
       I.query_plan_hash,
       MAX(I.Impact)
FROM #Index I
JOIN #Written W
    ON W.StatementID = I.StatementID
    AND W.query_plan_hash = I.query_plan_hash
WHERE I.MissingIndexID IS NOT NULL
GROUP BY I.StatementID, I.query_plan_hash, I.MissingIndexID;

/*  Indexes read for the first time, locked while checked for the reason the suggestions are: two imports of plans
    reading the same new index store it once */
INSERT INTO dbo.PlanIndexes (InstanceID, DatabaseID, SchemaName, TableName, IndexName, FirstSeen)
SELECT DISTINCT @InstanceID,
       I.DatabaseID,
       I.SchemaName,
       I.TableName,
       I.IndexName,
       SYSUTCDATETIME()
FROM #PlanIndex I
WHERE EXISTS (SELECT 1
              FROM #Written W
              WHERE W.StatementID = I.StatementID
              AND W.query_plan_hash = I.query_plan_hash)
AND NOT EXISTS (SELECT 1
                FROM dbo.PlanIndexes P WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                WHERE P.InstanceID = @InstanceID
                AND P.DatabaseID = I.DatabaseID
                AND P.TableName = I.TableName
                AND P.SchemaName = I.SchemaName
                AND P.IndexName = I.IndexName);

UPDATE I
    SET I.PlanIndexID = P.PlanIndexID
FROM #PlanIndex I
JOIN dbo.PlanIndexes P WITH (FORCESEEK)
    ON P.InstanceID = @InstanceID
    AND P.DatabaseID = I.DatabaseID
    AND P.TableName = I.TableName
    AND P.SchemaName = I.SchemaName
    AND P.IndexName = I.IndexName;

/* The replaced plan's indexes - by the plan, the nonclustered index */
DELETE C
FROM dbo.QueryStatsPlanIndexes C WITH (FORCESEEK)
JOIN #Written W
    ON W.StatementID = C.StatementID
    AND W.query_plan_hash = C.query_plan_hash;

/*  Grouped all the same: names the collector kept apart can be one index here - a database's name in another case,
    on a case insensitive repository */
INSERT INTO dbo.QueryStatsPlanIndexes (InstanceID, PlanIndexID, StatementID, query_plan_hash, IsSeek, IsScan, IsLookup,
                                       ForcedIndex, ForceSeek, ForceScan)
SELECT @InstanceID,
       I.PlanIndexID,
       I.StatementID,
       I.query_plan_hash,
       MAX(CONVERT(TINYINT, I.IsSeek)),
       MAX(CONVERT(TINYINT, I.IsScan)),
       MAX(CONVERT(TINYINT, I.IsLookup)),
       MAX(CONVERT(TINYINT, I.ForcedIndex)),
       MAX(CONVERT(TINYINT, I.ForceSeek)),
       MAX(CONVERT(TINYINT, I.ForceScan))
FROM #PlanIndex I
JOIN #Written W
    ON W.StatementID = I.StatementID
    AND W.query_plan_hash = I.query_plan_hash
WHERE I.PlanIndexID IS NOT NULL
GROUP BY I.StatementID, I.query_plan_hash, I.PlanIndexID;

/*  Every plan written takes its reading's columns - NULL throughout for one sent without a reading, which is then
    read the next time a service that reads plans sends it. */
UPDATE P
    SET P.AnalysisVersion = A.Version,
        P.MissingIndexCount = R.MissingIndexCount,
        P.MaxMissingIndexImpact = R.MaxMissingIndexImpact,
        P.HasImplicitConvertSeek = R.HasImplicitConvertSeek,
        P.HasKeyLookup = R.HasKeyLookup,
        P.HasScalarUDF = R.HasScalarUDF,
        P.HasMultiStatementTVF = R.HasMultiStatementTVF,
        P.HasTableVariable = R.HasTableVariable,
        P.HasNoJoinPredicate = R.HasNoJoinPredicate,
        P.HasColumnsWithNoStatistics = R.HasColumnsWithNoStatistics,
        P.IsForcedPlan = R.IsForcedPlan,
        P.EarlyAbortReason = R.EarlyAbortReason,
        P.NonParallelPlanReason = R.NonParallelPlanReason,
        P.PlanGuideName = R.PlanGuideName,
        P.CompileCPUms = R.CompileCPUms,
        P.CompileTimeMs = R.CompileTimeMs,
        P.CompileMemoryKB = R.CompileMemoryKB,
        P.EstimatedCost = R.EstimatedCost,
        P.CEVersion = R.CEVersion
FROM dbo.QueryStatsPlans P WITH (FORCESEEK)
JOIN #Written W
    ON W.StatementID = P.StatementID
    AND W.query_plan_hash = P.query_plan_hash
JOIN #Plans A
    ON A.StatementID = W.StatementID
    AND A.query_plan_hash = W.query_plan_hash
/*  A missing flag is a plan without the thing it flags; the whole reading is missing only where there is none */
CROSS APPLY (SELECT MissingIndexCount = A.Analysis.value('count(/PlanAnalysis/MissingIndex)', 'smallint'),
                    MaxMissingIndexImpact = A.Analysis.value('max(/PlanAnalysis/MissingIndex/@Impact)', 'float'),
                    HasImplicitConvertSeek = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@ImplicitConvertSeek)[1]', 'tinyint'), 0),
                    HasKeyLookup = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@KeyLookup)[1]', 'tinyint'), 0),
                    HasScalarUDF = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@ScalarUDF)[1]', 'tinyint'), 0),
                    HasMultiStatementTVF = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@MultiStatementTVF)[1]', 'tinyint'), 0),
                    HasTableVariable = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@TableVariable)[1]', 'tinyint'), 0),
                    HasNoJoinPredicate = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@NoJoinPredicate)[1]', 'tinyint'), 0),
                    HasColumnsWithNoStatistics = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@ColumnsWithNoStatistics)[1]', 'tinyint'), 0),
                    IsForcedPlan = F.Flag * ISNULL(A.Analysis.value('(/PlanAnalysis/@ForcedPlan)[1]', 'tinyint'), 0),
                    EarlyAbortReason = A.Analysis.value('(/PlanAnalysis/@EarlyAbortReason)[1]', 'varchar(30)'),
                    NonParallelPlanReason = A.Analysis.value('(/PlanAnalysis/@NonParallelPlanReason)[1]', 'varchar(100)'),
                    PlanGuideName = A.Analysis.value('(/PlanAnalysis/@PlanGuideName)[1]', 'nvarchar(128)'),
                    /*  Capped rather than read as int, which would fail the whole import on one value too large */
                    CompileCPUms = CONVERT(INT, CASE WHEN C.CompileCPU > 2147483647 THEN 2147483647 ELSE C.CompileCPU END),
                    CompileTimeMs = CONVERT(INT, CASE WHEN C.CompileTime > 2147483647 THEN 2147483647 ELSE C.CompileTime END),
                    CompileMemoryKB = CONVERT(INT, CASE WHEN C.CompileMemory > 2147483647 THEN 2147483647 ELSE C.CompileMemory END),
                    EstimatedCost = A.Analysis.value('(/PlanAnalysis/@EstimatedCost)[1]', 'float'),
                    CEVersion = A.Analysis.value('(/PlanAnalysis/@CEVersion)[1]', 'smallint')
             FROM (SELECT CompileCPU = A.Analysis.value('(/PlanAnalysis/@CompileCPU)[1]', 'float'),
                          CompileTime = A.Analysis.value('(/PlanAnalysis/@CompileTime)[1]', 'float'),
                          CompileMemory = A.Analysis.value('(/PlanAnalysis/@CompileMemory)[1]', 'float')) C
             /*  1 where there is a reading, NULL where there is none, so the flags are NULL rather than 0 without one */
             CROSS APPLY (SELECT Flag = CASE WHEN A.Version IS NOT NULL THEN 1 END) F) R;

COMMIT;
