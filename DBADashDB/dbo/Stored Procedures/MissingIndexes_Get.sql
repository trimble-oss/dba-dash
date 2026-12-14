CREATE PROC dbo.MissingIndexes_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    @FromDate DATETIME2(3) = NULL,
    @ToDate DATETIME2(3) = NULL,
    /*  1: only the suggestions in the latest collection.  One that is no longer suggested has usually been dealt with -
        an index was created on the table, which clears its suggestions - or the instance restarted and nothing has
        wanted it since.  0: those too, where they were wanted in the window. */
    @StillSuggested BIT = 1,
    /* One suggestion - its queries */
    @MissingIndexID INT = NULL,
    @Top INT = 100,
    /* The first result only - for dbo.IndexFindings_Get, which reads it with INSERT ... EXEC */
    @FindingsOnly BIT = 0
)
AS
/*
    The missing indexes the MissingIndexes collection has read from the DMVs, ranked by what they would have saved in the
    window.

    Two results.  The first is the suggestions.  Estimated Benefit is the window's: the optimizer's estimated cost of the
    queries that wanted the index, each weighted by the impact it gave - from dbo.MissingIndexStatsDaily, the difference
    between collections, so it covers the window however many restarts it spans, in whole UTC days.  The figures "since
    start" are the DMV's own as last read: everything since the instance started, or since the suggestion was reset.

    The second is the queries that wanted the suggestions in the first, by query hash, where the instance records them -
    SQL Server 2019 and later.  Cumulative since the instance started, as the DMV gives them.  A query hash links to the
    Query Stats collection's statements of the same shape.

    The first result's columns are the ones the Query Stats report's missing index result has, where they mean the same,
    so the Create Index and Table links work on both.
*/
SET NOCOUNT ON

SET @ToDate = ISNULL(@ToDate, SYSUTCDATETIME());
SET @FromDate = ISNULL(@FromDate, DATEADD(d, -7, @ToDate));
/* The history is by day - the days the window touches */
DECLARE @FromDay DATETIME2(2) = CAST(CAST(@FromDate AS DATE) AS DATETIME2(2));
/*  The Plan Queries count reads the window as dbo.QueryStats_Get does, which its link opens: to the millisecond, not by
    day - see dbo.QueryStatsPlanRan */
DECLARE @ToExclusive DATETIME2(3) = DATEADD(MILLISECOND, 1, @ToDate);
DECLARE @HourFrom DATETIME2(3), @HourTo DATETIME2(3);
SELECT @HourFrom = HourFrom, @HourTo = HourTo FROM dbo.RollupRanges(@FromDate, @ToExclusive, NULL);

CREATE TABLE #Scope (InstanceID INT PRIMARY KEY);

INSERT INTO #Scope (InstanceID)
SELECT ID
FROM @InstanceIDs
WHERE @InstanceID IS NULL OR ID = @InstanceID;

/* Instance level views pass @InstanceID alone */
IF NOT EXISTS (SELECT 1 FROM #Scope) AND @InstanceID IS NOT NULL
BEGIN
    INSERT INTO #Scope (InstanceID) VALUES (@InstanceID);
END;

/*  The window's figures for each suggestion wanted in it.  Each instance's days are read with a seek on
    (InstanceID, SnapshotDate): the TOP keeps the range inside the APPLY, where a plain FORCESEEK join can seek on the
    instance alone and read its whole history, and NO_PERFORMANCE_SPOOL stops it being spooled. */
SELECT S.InstanceID,
       D.MissingIndexID,
       user_seeks = SUM(D.user_seeks),
       user_scans = SUM(D.user_scans),
       total_user_cost = SUM(D.total_user_cost),
       total_user_impact = SUM(D.total_user_impact),
       estimated_benefit = SUM(D.estimated_benefit)
INTO #Window
FROM #Scope S
CROSS APPLY (SELECT TOP (2147483647) D.MissingIndexID, D.user_seeks, D.user_scans, D.total_user_cost, D.total_user_impact, D.estimated_benefit
             FROM dbo.MissingIndexStatsDaily D WITH (FORCESEEK (PK_MissingIndexStatsDaily (InstanceID, SnapshotDate)))
             WHERE D.InstanceID = S.InstanceID
             AND D.SnapshotDate >= @FromDay
             AND D.SnapshotDate < @ToDate) D
WHERE (@MissingIndexID IS NULL OR D.MissingIndexID = @MissingIndexID)
GROUP BY S.InstanceID, D.MissingIndexID
OPTION (RECOMPILE, NO_PERFORMANCE_SPOOL);

/*  The suggestions to show: the ones wanted in the window and, as they may not have been yet, the ones in the latest
    collection - a suggestion just read is worth seeing before its first full day.  Ranked before @Top. */
SELECT TOP (@Top)
       MI.InstanceID,
       MI.MissingIndexID,
       MI.DatabaseID,
       MI.SchemaName,
       MI.TableName,
       MI.EqualityColumns,
       MI.InequalityColumns,
       MI.IncludedColumns,
       MI.FirstSeen,
       W.user_seeks,
       W.user_scans,
       W.total_user_cost,
       W.total_user_impact,
       W.estimated_benefit,
       St.IsCurrent,
       St.user_seeks AS since_start_seeks,
       St.user_scans AS since_start_scans,
       St.avg_total_user_cost,
       St.avg_user_impact,
       St.LastUsed,
       St.FirstCollected,
       St.SnapshotDate AS LastCollected,
       SinceStartBenefit = (St.user_seeks + St.user_scans) * St.avg_total_user_cost * St.avg_user_impact / 100.0
INTO #Suggestion
FROM dbo.MissingIndexStats St
JOIN #Scope S ON S.InstanceID = St.InstanceID
JOIN dbo.MissingIndexes MI ON MI.InstanceID = St.InstanceID AND MI.MissingIndexID = St.MissingIndexID
LEFT JOIN #Window W ON W.InstanceID = St.InstanceID AND W.MissingIndexID = St.MissingIndexID
WHERE (St.IsCurrent = 1 OR (@StillSuggested = 0 AND W.MissingIndexID IS NOT NULL))
AND (@DatabaseID IS NULL OR MI.DatabaseID = @DatabaseID)
AND (@MissingIndexID IS NULL OR St.MissingIndexID = @MissingIndexID)
ORDER BY ISNULL(W.estimated_benefit, 0) DESC,
         (St.user_seeks + St.user_scans) * St.avg_total_user_cost * St.avg_user_impact DESC,
         St.MissingIndexID
OPTION (RECOMPILE);

SELECT M.InstanceID,
       M.MissingIndexID,
       M.DatabaseID,
       I.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = M.SchemaName + N'.' + M.TableName,
       /*  The names apart, unquoted, for the Create Index and Table links: they read the table's definition, and its
           other suggestions, by them - a name can hold a dot */
       M.SchemaName,
       ObjectName = M.TableName,
       M.EqualityColumns,
       M.InequalityColumns,
       M.IncludedColumns,
       EstimatedBenefit = M.estimated_benefit,
       Uses = M.user_seeks + M.user_scans,
       UserSeeks = M.user_seeks,
       UserScans = M.user_scans,
       /* The window's averages where it was wanted in the window, and the DMV's otherwise */
       AvgQueryCost = ISNULL(M.total_user_cost / NULLIF(M.user_seeks + M.user_scans, 0), M.avg_total_user_cost),
       AvgImpact = ISNULL(M.total_user_impact / NULLIF(M.user_seeks + M.user_scans, 0), M.avg_user_impact),
       SinceStartBenefit = M.SinceStartBenefit,
       SinceStartUses = M.since_start_seeks + M.since_start_scans,
       SinceStartAvgQueryCost = M.avg_total_user_cost,
       SinceStartAvgImpact = M.avg_user_impact,
       M.LastUsed,
       Status = CASE WHEN M.IsCurrent = 1 THEN 'Suggested' ELSE 'No longer suggested' END,
       PlanStatements = P.Statements,
       DMVQueries = Q.Queries,
       /*  Other suggestions for the same table in this result: several on one table are often best met by one index
           rather than each of them */
       OtherSuggestionsOnTable = COUNT(*) OVER (PARTITION BY M.InstanceID, M.DatabaseID, M.SchemaName, M.TableName) - 1,
       /*  As the Query Stats report's: equality columns then inequality columns as the key, the rest included.  The
           link opens it checked against the table's indexes and its other suggestions - see MissingIndexScriptLinkColumnInfo. */
       CreateIndex = CONCAT(N'USE ' + QUOTENAME(D.name) + N';' + NCHAR(13) + NCHAR(10),
                            N'CREATE NONCLUSTERED INDEX ',
                            QUOTENAME(LEFT(N'IX_' + M.TableName + N'_' + REPLACE(REPLACE(REPLACE(K.KeyColumns, N'[', N''), N']', N''), N', ', N'_'), 128)),
                            N' ON ', QUOTENAME(M.SchemaName), N'.', QUOTENAME(M.TableName), N' (', K.KeyColumns, N')',
                            CONVERT(NVARCHAR(MAX), N' INCLUDE (') + M.IncludedColumns + N')',
                            N';'),
       M.FirstSeen,
       M.FirstCollected,
       M.LastCollected,
       /*  The table among the IndexDefinitions collection's, for the Table link's indexes - by name, as the suggestion has
           no object_id, and by its exact case, as a case-sensitive database can have another that differs only in that.
           None where the collection doesn't have it. */
       T.object_id
FROM #Suggestion M
JOIN dbo.Instances I ON I.InstanceID = M.InstanceID
LEFT JOIN dbo.Databases D ON D.DatabaseID = M.DatabaseID
/*  Statements whose captured plans wanted it - the Query Stats collection's - and that ran under one of those plans in
    the window, in the database asked for: the rows the Plan Queries link lists (dbo.QueryStats_Get @MissingIndexID).
    A plan is kept after it stops running, so counting them all would count queries the link doesn't show. */
OUTER APPLY (SELECT Statements = NULLIF(COUNT(DISTINCT PMI.StatementID), 0)
             FROM dbo.QueryStatsPlanMissingIndexes PMI WITH (FORCESEEK)
             WHERE PMI.InstanceID = M.InstanceID
             AND PMI.MissingIndexID = M.MissingIndexID
             AND EXISTS (SELECT 1
                         FROM dbo.QueryStatsPlanRan(PMI.InstanceID, PMI.StatementID, PMI.query_plan_hash, @FromDate, @HourFrom, @HourTo, @ToExclusive))
             AND (@DatabaseID IS NULL
                  OR EXISTS (SELECT 1
                             FROM dbo.QueryStatements S
                             WHERE S.StatementID = PMI.StatementID
                             AND S.DatabaseID = @DatabaseID))) P
OUTER APPLY (SELECT Queries = NULLIF(COUNT(*), 0)
             FROM dbo.MissingIndexQueries MQ
             WHERE MQ.InstanceID = M.InstanceID
             AND MQ.MissingIndexID = M.MissingIndexID) Q
OUTER APPLY (SELECT TOP (1) ID.object_id
             FROM dbo.IndexDefinitions ID
             WHERE ID.InstanceID = M.InstanceID
             AND ID.DatabaseID = M.DatabaseID
             AND ID.SchemaName = M.SchemaName
             AND ID.ObjectName = M.TableName
             AND ID.SchemaName COLLATE Latin1_General_BIN2 = M.SchemaName COLLATE Latin1_General_BIN2
             AND ID.ObjectName COLLATE Latin1_General_BIN2 = M.TableName COLLATE Latin1_General_BIN2) T
/*  Not CONCAT_WS, which the repository's oldest supported version lacks.  NVARCHAR(MAX), as are the pieces of CreateIndex:
    with only bounded inputs, + and CONCAT stop at 4,000 characters, and two column lists can be longer */
CROSS APPLY (SELECT KeyColumns = ISNULL(CONVERT(NVARCHAR(MAX), M.EqualityColumns), N'')
                                 + CASE WHEN M.EqualityColumns IS NOT NULL AND M.InequalityColumns IS NOT NULL THEN N', ' ELSE N'' END
                                 + ISNULL(M.InequalityColumns, N'')) K
ORDER BY ISNULL(M.estimated_benefit, 0) DESC, M.SinceStartBenefit DESC, M.MissingIndexID;

IF @FindingsOnly = 1
    RETURN;

/*  The queries that wanted them.  An example statement of each query hash from the Query Stats collection, where it has
    one: the first by id - its shape is the same whichever it is. */
SELECT MQ.InstanceID,
       MQ.MissingIndexID,
       M.DatabaseID,
       I.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = M.SchemaName + N'.' + M.TableName,
       QueryHash = CONVERT(VARCHAR(20), MQ.query_hash, 1),
       PlanHash = CONVERT(VARCHAR(20), MQ.query_plan_hash, 1),
       Query = CASE WHEN Ex.StatementType = 1 THEN Ex.SchemaName + N'.' + Ex.ObjectName WHEN Ex.StatementID IS NOT NULL THEN N'{Ad hoc}' END,
       Statement = Ex.StatementLabel,
       EstimatedBenefit = (MQ.user_seeks + MQ.user_scans) * MQ.avg_total_user_cost * MQ.avg_user_impact / 100.0,
       Uses = MQ.user_seeks + MQ.user_scans,
       UserSeeks = MQ.user_seeks,
       UserScans = MQ.user_scans,
       AvgQueryCost = MQ.avg_total_user_cost,
       AvgImpact = MQ.avg_user_impact,
       LastUsed = (SELECT MAX(T.d) FROM (VALUES (MQ.last_user_seek), (MQ.last_user_scan)) T(d))
FROM #Suggestion M
JOIN dbo.MissingIndexQueries MQ ON MQ.InstanceID = M.InstanceID AND MQ.MissingIndexID = M.MissingIndexID
JOIN dbo.Instances I ON I.InstanceID = M.InstanceID
LEFT JOIN dbo.Databases D ON D.DatabaseID = M.DatabaseID
OUTER APPLY (SELECT TOP (1) QS.StatementID, QS.StatementType, QS.SchemaName, QS.ObjectName, QS.StatementLabel
             FROM dbo.QueryStatements QS WITH (FORCESEEK (IX_QueryStatements_InstanceID_query_hash (InstanceID, query_hash)))
             WHERE QS.InstanceID = MQ.InstanceID
             AND QS.query_hash = MQ.query_hash
             AND QS.StatementType IN (1, 5, 0)
             ORDER BY CASE WHEN QS.DatabaseID = M.DatabaseID THEN 0 ELSE 1 END, QS.StatementID) Ex
ORDER BY ISNULL(M.estimated_benefit, 0) DESC, M.SinceStartBenefit DESC, M.MissingIndexID,
         (MQ.user_seeks + MQ.user_scans) * MQ.avg_total_user_cost * MQ.avg_user_impact DESC;
