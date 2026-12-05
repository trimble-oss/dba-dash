CREATE PROC dbo.MissingIndexStats_Upd (
    @MissingIndexStats dbo.MissingIndexStats READONLY,
    @MissingIndexQueries dbo.MissingIndexQueries READONLY,
    @InstanceID INT,
    @SnapshotDate DATETIME2(2)
)
AS
/*
    Imports the MissingIndexes collection: the instance's missing index suggestions with their cumulative statistics, and
    on SQL 2019 and later the queries that wanted them.

    Suggestions are stored in dbo.MissingIndexes, the dimension the suggestions read from query stats plans are stored
    in - the same index on the same table is the same row however it was found, so the two link up.

    The statistics are cumulative since the instance started, or since the suggestion was reset.  Each collection is
    diffed against the previous one (dbo.MissingIndexStats) and the difference added to the day's row in
    dbo.MissingIndexStatsDaily.  A suggestion's figures are taken whole rather than diffed - counted as all done since
    the last collection - when it:
      - is new: not in the previous collection.  Wanted for the first time, or again after a reset.
      - has a different index_handle: an index created or dropped on the table clears the table's suggestions, and the
        optimizer gives one that comes back a new handle.
      - has a different sqlserver_start_time: the instance restarted.
      - has a counter lower than before: reset some other way - a database taken offline, say.
    With no previous collection, or one more than @MaxGapHours ago, nothing is diffed: the figures could be from any
    time since the instance started, and would all be put on this collection's day.  They become the baseline, and the
    days start with the next collection.

    A suggestion on a database dbo.Databases doesn't have yet - created since the Databases collection last ran - is
    left out until it does.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

DECLARE @Ref VARCHAR(30) = 'MissingIndexes'
/*  Two days: an hourly or daily schedule that missed a run or two still diffs.  Longer, and the activity could be
    weeks of it, all put on one day. */
DECLARE @MaxGapHours INT = 48
DECLARE @PreviousSnapshotDate DATETIME2(2)
DECLARE @Day DATETIME2(2) = CAST(CAST(@SnapshotDate AS DATE) AS DATETIME2(2))

BEGIN TRAN

/*  The previous collection, locked until this one is stored: two imports for the instance at once - a scheduled
    collection and one triggered from the GUI, say - would otherwise both diff against the same baseline and count the
    activity twice.  The second waits, then sees this one's snapshot. */
SELECT @PreviousSnapshotDate = SnapshotDate
FROM dbo.CollectionDates WITH (UPDLOCK, HOLDLOCK)
WHERE InstanceID = @InstanceID
AND Reference = @Ref

IF @PreviousSnapshotDate >= @SnapshotDate
BEGIN
    /* Already imported, or a newer snapshot has been */
    COMMIT
    RETURN
END

DECLARE @HasBaseline BIT = CASE WHEN @PreviousSnapshotDate >= DATEADD(hh, -@MaxGapHours, @SnapshotDate) THEN 1 ELSE 0 END

/*  The suggestions as sent, with the database, and the hash dbo.MissingIndexes looks a suggestion up by - computed as
    its ColumnsHash is: the first argument NVARCHAR(MAX), so lists longer than 4,000 characters together aren't cut. */
SELECT D.DatabaseID,
       S.schema_name AS SchemaName,
       S.object_name AS TableName,
       S.equality_columns AS EqualityColumns,
       S.inequality_columns AS InequalityColumns,
       S.included_columns AS IncludedColumns,
       ColumnsHash = CONVERT(BINARY(32), HASHBYTES('SHA2_256', CONCAT(CONVERT(NVARCHAR(MAX), S.equality_columns), N'|', S.inequality_columns, N'|', S.included_columns))),
       S.index_handle,
       S.unique_compiles,
       S.user_seeks,
       S.user_scans,
       S.last_user_seek,
       S.last_user_scan,
       avg_total_user_cost = ISNULL(S.avg_total_user_cost, 0),
       avg_user_impact = ISNULL(S.avg_user_impact, 0),
       S.sqlserver_start_time,
       MissingIndexID = CAST(NULL AS INT)
INTO #Sent
FROM @MissingIndexStats S
JOIN dbo.Databases D ON D.InstanceID = @InstanceID AND D.name = S.database_name AND D.IsActive = 1
WHERE S.schema_name IS NOT NULL
AND S.object_name IS NOT NULL;

/*
    Suggestions seen for the first time.  Locked while checked, as dbo.QueryStatsPlans_Upd does, so a plan wanting the
    same new index, imported at the same time, stores it once.  The instance leads the key, so the locks never reach
    another instance's suggestions.
*/
INSERT INTO dbo.MissingIndexes (InstanceID, DatabaseID, SchemaName, TableName, EqualityColumns, InequalityColumns,
                                IncludedColumns, FirstSeen)
SELECT @InstanceID,
       S.DatabaseID,
       S.SchemaName,
       S.TableName,
       MAX(S.EqualityColumns),
       MAX(S.InequalityColumns),
       MAX(S.IncludedColumns),
       SYSUTCDATETIME()
FROM #Sent S
WHERE NOT EXISTS (SELECT 1
                  FROM dbo.MissingIndexes M WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                  WHERE M.InstanceID = @InstanceID
                  AND M.DatabaseID = S.DatabaseID
                  AND M.TableName = S.TableName
                  AND M.SchemaName = S.SchemaName
                  AND M.ColumnsHash = S.ColumnsHash)
GROUP BY S.DatabaseID, S.SchemaName, S.TableName, S.ColumnsHash;

UPDATE S
    SET S.MissingIndexID = M.MissingIndexID
FROM #Sent S
JOIN dbo.MissingIndexes M WITH (FORCESEEK)
    ON M.InstanceID = @InstanceID
    AND M.DatabaseID = S.DatabaseID
    AND M.TableName = S.TableName
    AND M.SchemaName = S.SchemaName
    AND M.ColumnsHash = S.ColumnsHash;

/*  One row per suggestion.  The DMV doesn't repeat a suggestion, but should it, the rows are added together - the
    averages weighted by the uses behind them - and the highest handle kept, which is the same one every collection
    while they last. */
SELECT S.MissingIndexID,
       index_handle = MAX(S.index_handle),
       unique_compiles = SUM(S.unique_compiles),
       user_seeks = SUM(S.user_seeks),
       user_scans = SUM(S.user_scans),
       last_user_seek = MAX(S.last_user_seek),
       last_user_scan = MAX(S.last_user_scan),
       avg_total_user_cost = ISNULL(SUM((S.user_seeks + S.user_scans) * S.avg_total_user_cost) / NULLIF(SUM(S.user_seeks + S.user_scans), 0), MAX(S.avg_total_user_cost)),
       avg_user_impact = ISNULL(SUM((S.user_seeks + S.user_scans) * S.avg_user_impact) / NULLIF(SUM(S.user_seeks + S.user_scans), 0), MAX(S.avg_user_impact)),
       sqlserver_start_time = MAX(S.sqlserver_start_time)
INTO #Suggestion
FROM #Sent S
GROUP BY S.MissingIndexID;

/*  What each was wanted for since the previous collection.  The cost and impact sums are the averages times the uses,
    which is what the DMV's averages are of. */
SELECT N.MissingIndexID,
       user_seeks = N.user_seeks - CASE WHEN C.IsDiff = 1 THEN P.user_seeks ELSE 0 END,
       user_scans = N.user_scans - CASE WHEN C.IsDiff = 1 THEN P.user_scans ELSE 0 END,
       total_user_cost = Tot.Cost - CASE WHEN C.IsDiff = 1 THEN PTot.Cost ELSE 0 END,
       total_user_impact = Tot.Impact - CASE WHEN C.IsDiff = 1 THEN PTot.Impact ELSE 0 END
INTO #Delta
FROM #Suggestion N
LEFT JOIN dbo.MissingIndexStats P WITH (FORCESEEK) ON P.InstanceID = @InstanceID AND P.MissingIndexID = N.MissingIndexID
CROSS APPLY (SELECT Cost = (N.user_seeks + N.user_scans) * N.avg_total_user_cost,
                    Impact = (N.user_seeks + N.user_scans) * N.avg_user_impact) Tot
CROSS APPLY (SELECT Cost = (P.user_seeks + P.user_scans) * P.avg_total_user_cost,
                    Impact = (P.user_seeks + P.user_scans) * P.avg_user_impact) PTot
CROSS APPLY (SELECT IsDiff = CASE WHEN P.MissingIndexID IS NOT NULL
                                  AND P.IsCurrent = 1
                                  AND P.index_handle = N.index_handle
                                  AND (P.sqlserver_start_time = N.sqlserver_start_time OR (P.sqlserver_start_time IS NULL AND N.sqlserver_start_time IS NULL))
                                  AND N.user_seeks >= P.user_seeks
                                  AND N.user_scans >= P.user_scans
                                  AND N.unique_compiles >= P.unique_compiles
                                  THEN 1 ELSE 0 END) C
WHERE @HasBaseline = 1;

/*  The sums are rebuilt from averages, so a suggestion that wasn't used can come out a hair either side of zero -
    only uses count as activity, and a sum is never taken below zero. */
DELETE #Delta
WHERE user_seeks + user_scans <= 0;

UPDATE #Delta
    SET total_user_cost = CASE WHEN total_user_cost < 0 THEN 0 ELSE total_user_cost END,
        total_user_impact = CASE WHEN total_user_impact < 0 THEN 0 ELSE total_user_impact END;

/*  Benefit is the interval's cost weighted by its average impact.  Added to the day's row where there is one -
    collected more than once a day - and a new one otherwise. */
UPDATE Dly
    SET Dly.user_seeks += D.user_seeks,
        Dly.user_scans += D.user_scans,
        Dly.total_user_cost += D.total_user_cost,
        Dly.total_user_impact += D.total_user_impact,
        Dly.estimated_benefit += B.estimated_benefit
FROM dbo.MissingIndexStatsDaily Dly WITH (FORCESEEK)
JOIN #Delta D ON Dly.InstanceID = @InstanceID AND Dly.SnapshotDate = @Day AND Dly.MissingIndexID = D.MissingIndexID
CROSS APPLY (SELECT estimated_benefit = D.total_user_cost * D.total_user_impact / (D.user_seeks + D.user_scans) / 100.0) B;

INSERT INTO dbo.MissingIndexStatsDaily (InstanceID, SnapshotDate, MissingIndexID, user_seeks, user_scans, total_user_cost,
                                        total_user_impact, estimated_benefit)
SELECT @InstanceID,
       @Day,
       D.MissingIndexID,
       D.user_seeks,
       D.user_scans,
       D.total_user_cost,
       D.total_user_impact,
       D.total_user_cost * D.total_user_impact / (D.user_seeks + D.user_scans) / 100.0
FROM #Delta D
WHERE NOT EXISTS (SELECT 1
                  FROM dbo.MissingIndexStatsDaily Dly WITH (FORCESEEK)
                  WHERE Dly.InstanceID = @InstanceID
                  AND Dly.SnapshotDate = @Day
                  AND Dly.MissingIndexID = D.MissingIndexID);

/* The figures to diff the next collection against */
UPDATE P
    SET P.index_handle = N.index_handle,
        P.sqlserver_start_time = N.sqlserver_start_time,
        P.unique_compiles = N.unique_compiles,
        P.user_seeks = N.user_seeks,
        P.user_scans = N.user_scans,
        P.avg_total_user_cost = N.avg_total_user_cost,
        P.avg_user_impact = N.avg_user_impact,
        P.last_user_seek = N.last_user_seek,
        P.last_user_scan = N.last_user_scan,
        P.IsCurrent = 1,
        P.SnapshotDate = @SnapshotDate,
        P.LastUsed = (SELECT MAX(T.d) FROM (VALUES (P.LastUsed), (N.last_user_seek), (N.last_user_scan)) T(d)),
        /* The day's row written above - see dbo.MissingIndexStats_Del */
        P.LastActivityDate = CASE WHEN D.MissingIndexID IS NOT NULL THEN @Day ELSE P.LastActivityDate END
FROM dbo.MissingIndexStats P WITH (FORCESEEK)
JOIN #Suggestion N ON P.InstanceID = @InstanceID AND P.MissingIndexID = N.MissingIndexID
LEFT JOIN #Delta D ON D.MissingIndexID = N.MissingIndexID;

INSERT INTO dbo.MissingIndexStats (InstanceID, MissingIndexID, index_handle, sqlserver_start_time, unique_compiles, user_seeks,
                                   user_scans, avg_total_user_cost, avg_user_impact, last_user_seek, last_user_scan, IsCurrent,
                                   FirstCollected, SnapshotDate, LastUsed, LastActivityDate)
SELECT @InstanceID,
       N.MissingIndexID,
       N.index_handle,
       N.sqlserver_start_time,
       N.unique_compiles,
       N.user_seeks,
       N.user_scans,
       N.avg_total_user_cost,
       N.avg_user_impact,
       N.last_user_seek,
       N.last_user_scan,
       1,
       @SnapshotDate,
       @SnapshotDate,
       (SELECT MAX(T.d) FROM (VALUES (N.last_user_seek), (N.last_user_scan)) T(d)),
       CASE WHEN D.MissingIndexID IS NOT NULL THEN @Day END
FROM #Suggestion N
LEFT JOIN #Delta D ON D.MissingIndexID = N.MissingIndexID
WHERE NOT EXISTS (SELECT 1
                  FROM dbo.MissingIndexStats P WITH (FORCESEEK)
                  WHERE P.InstanceID = @InstanceID
                  AND P.MissingIndexID = N.MissingIndexID);

/* No longer suggested: an index was created or dropped on the table, the instance restarted, or it's filtered out now */
UPDATE P
    SET P.IsCurrent = 0
FROM dbo.MissingIndexStats P WITH (FORCESEEK)
WHERE P.InstanceID = @InstanceID
AND P.IsCurrent = 1
AND NOT EXISTS (SELECT 1
                FROM #Suggestion N
                WHERE N.MissingIndexID = P.MissingIndexID);

/*  The queries, replaced for the instance.  Matched to the suggestion by the handle it was sent with.  Grouped as the
    suggestions are, should a suggestion be repeated. */
DELETE Q
FROM dbo.MissingIndexQueries Q WITH (FORCESEEK)
WHERE Q.InstanceID = @InstanceID;

INSERT INTO dbo.MissingIndexQueries (InstanceID, MissingIndexID, query_hash, query_plan_hash, user_seeks, user_scans,
                                     avg_total_user_cost, avg_user_impact, last_user_seek, last_user_scan, SnapshotDate)
SELECT @InstanceID,
       S.MissingIndexID,
       Q.query_hash,
       Q.query_plan_hash,
       SUM(Q.user_seeks),
       SUM(Q.user_scans),
       ISNULL(SUM((Q.user_seeks + Q.user_scans) * ISNULL(Q.avg_total_user_cost, 0)) / NULLIF(SUM(Q.user_seeks + Q.user_scans), 0), 0),
       ISNULL(SUM((Q.user_seeks + Q.user_scans) * ISNULL(Q.avg_user_impact, 0)) / NULLIF(SUM(Q.user_seeks + Q.user_scans), 0), 0),
       MAX(Q.last_user_seek),
       MAX(Q.last_user_scan),
       @SnapshotDate
FROM @MissingIndexQueries Q
JOIN #Sent S ON S.index_handle = Q.index_handle
WHERE S.MissingIndexID IS NOT NULL
GROUP BY S.MissingIndexID, Q.query_hash, Q.query_plan_hash;

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
                             @Reference = @Ref,
                             @SnapshotDate = @SnapshotDate

COMMIT
