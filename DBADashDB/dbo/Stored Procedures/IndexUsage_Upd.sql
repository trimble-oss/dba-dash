CREATE PROC dbo.IndexUsage_Upd (
    @IndexUsageCollection dbo.IndexUsageCollection READONLY,
    @IndexUsageDatabases dbo.IndexUsageDatabases READONLY,
    @IndexUsage dbo.IndexUsage READONLY,
    @InstanceID INT,
    @SnapshotDate DATETIME2(2)
)
AS
/*
    Imports the IndexUsage collection: the cumulative reads and writes of each index from sys.dm_db_index_usage_stats.

    The counters count from the start of the database's epoch - the instance starting, or the database being restored or
    created again - see dbo.IndexUsageDatabases.  Each index's are diffed against the previous ones (dbo.IndexUsageStats):
    the difference is added to the index's totals and to the day's row in dbo.IndexUsageDaily.  They are taken whole
    rather than diffed - counted as all used since the previous collection - when the index is new, or its counters are of
    an earlier epoch or lower than before (reset some other way - an index rebuild, on some versions).

    Only the rows used since the previous collection are sent, except for a database the collector hadn't sent before:
    an index not sent wasn't used, and keeps its figures.  Every row is sent once a day as well, so the use in a
    collection that never got here - lost, or ignored below as older than one imported already - is caught up by the
    cumulative counters within a day.

    A database's first collection is its baseline: its counters become the totals - use since the counters started - and
    nothing is put on a day, as it could be from any time before.  The same for a database collected again after more
    than @MaxGapHours.  When its counters started again more than @MaxGapHours after the previous collection, the use in
    between is lost, so its usage is tracked again from the new start: totals back to zero, TrackedSince moved on.

    A database dbo.Databases doesn't have yet - created since the Databases collection last ran - is left out until it does.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

DECLARE @Ref VARCHAR(30) = 'IndexUsage'
/*  Two days: an hourly or daily schedule that missed a run or two still diffs.  Longer, and the use could be weeks of
    it, all put on one day. */
DECLARE @MaxGapHours INT = 48
DECLARE @Day DATETIME2(2) = CAST(CAST(@SnapshotDate AS DATE) AS DATETIME2(2))
DECLARE @UTCOffset INT, @StartTime DATETIME, @SinceLocal DATETIME

SELECT @UTCOffset = utc_offset,
       @StartTime = sqlserver_start_time,
       @SinceLocal = since_local
FROM @IndexUsageCollection

IF @UTCOffset IS NULL
BEGIN
    RAISERROR('The IndexUsage collection has no collection row', 16, 1)
    RETURN
END

BEGIN TRAN

/*  The previous collection, locked until this one is stored: two imports for the instance at once - a scheduled
    collection and one triggered from the GUI - would otherwise both diff against the same counters. */
DECLARE @PreviousSnapshotDate DATETIME2(2)
SELECT @PreviousSnapshotDate = SnapshotDate
FROM dbo.CollectionDates WITH (UPDLOCK, HOLDLOCK)
WHERE InstanceID = @InstanceID
AND Reference = @Ref

IF @PreviousSnapshotDate >= @SnapshotDate
BEGIN
    /* Already imported, or a newer collection has been */
    COMMIT
    RETURN
END

CREATE TABLE #DB (
    DatabaseID INT NOT NULL PRIMARY KEY,
    name NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    create_date DATETIME NULL,
    all_rows BIT NOT NULL,
    /* When its counters started, UTC: the instance's start, or the database's creation if later */
    EpochStart DATETIME2(2) NULL,
    IsStored BIT NOT NULL DEFAULT (0),
    StoredEpoch INT NULL,
    StoredSnapshotDate DATETIME2(2) NULL,
    /* The counters started again since the previous collection */
    IsNewEpoch BIT NOT NULL DEFAULT (0),
    Epoch INT NULL,
    /* Use since the previous collection can go on a day */
    IsDaily BIT NOT NULL DEFAULT (0),
    /* Use was lost: tracked again from the new start */
    IsReset BIT NOT NULL DEFAULT (0)
);

INSERT INTO #DB (DatabaseID, name, create_date, all_rows, EpochStart)
SELECT D.DatabaseID,
       S.database_name,
       S.create_date,
       S.all_rows,
       DATEADD(mi, @UTCOffset, CASE WHEN S.create_date > @StartTime OR @StartTime IS NULL THEN S.create_date ELSE @StartTime END)
FROM @IndexUsageDatabases S
JOIN dbo.Databases D ON D.InstanceID = @InstanceID AND D.name = S.database_name AND D.IsActive = 1;

UPDATE DB
    SET DB.IsStored = 1,
        DB.StoredEpoch = S.Epoch,
        DB.StoredSnapshotDate = S.SnapshotDate,
        DB.IsNewEpoch = CASE WHEN EXISTS (SELECT S.sqlserver_start_time, S.create_date INTERSECT SELECT @StartTime, DB.create_date) THEN 0 ELSE 1 END
FROM #DB DB
/* Locked before their indexes, as dbo.IndexUsage_Del locks them */
JOIN dbo.IndexUsageDatabases S WITH (UPDLOCK, HOLDLOCK, FORCESEEK) ON S.InstanceID = @InstanceID AND S.DatabaseID = DB.DatabaseID;

UPDATE #DB
    SET Epoch = CASE WHEN IsStored = 0 THEN 1 WHEN IsNewEpoch = 1 THEN StoredEpoch + 1 ELSE StoredEpoch END,
        IsDaily = CASE WHEN IsStored = 1 AND StoredSnapshotDate >= DATEADD(hh, -@MaxGapHours, @SnapshotDate) THEN 1 ELSE 0 END,
        IsReset = CASE WHEN IsNewEpoch = 1 AND EpochStart > DATEADD(hh, @MaxGapHours, StoredSnapshotDate) THEN 1 ELSE 0 END;

/*  Tracked again from the new start: the use between the previous collection and the counters starting again is lost.
    Every index of the database, sent or not. */
UPDATE U
    SET U.TotalSeeks = 0,
        U.TotalScans = 0,
        U.TotalLookups = 0,
        U.TotalUpdates = 0
FROM #DB DB
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = @InstanceID AND U.DatabaseID = DB.DatabaseID
WHERE DB.IsReset = 1;

/* The rows sent, with what is stored for them and what each adds */
CREATE TABLE #U (
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    user_lookups BIGINT NOT NULL,
    user_updates BIGINT NOT NULL,
    LastRead DATETIME2(3) NULL,
    LastWrite DATETIME2(3) NULL,
    IsStored BIT NOT NULL DEFAULT (0),
    seeks BIGINT NULL,
    scans BIGINT NULL,
    lookups BIGINT NULL,
    updates BIGINT NULL,
    PRIMARY KEY (DatabaseID, object_id, index_id)
);

INSERT INTO #U (DatabaseID, object_id, index_id, user_seeks, user_scans, user_lookups, user_updates, LastRead, LastWrite)
SELECT DB.DatabaseID,
       S.object_id,
       S.index_id,
       S.user_seeks,
       S.user_scans,
       S.user_lookups,
       S.user_updates,
       DATEADD(mi, @UTCOffset, (SELECT MAX(T.d) FROM (VALUES (S.last_user_seek), (S.last_user_scan), (S.last_user_lookup)) T(d))),
       DATEADD(mi, @UTCOffset, S.last_user_update)
FROM @IndexUsage S
JOIN #DB DB ON DB.name = S.database_name;

/*  What each adds: the difference from the counters stored, when they are of the same epoch and none went down - or the
    counters whole */
UPDATE N
    SET N.IsStored = CASE WHEN P.InstanceID IS NULL THEN 0 ELSE 1 END,
        N.seeks = N.user_seeks - CASE WHEN C.IsDiff = 1 THEN P.user_seeks ELSE 0 END,
        N.scans = N.user_scans - CASE WHEN C.IsDiff = 1 THEN P.user_scans ELSE 0 END,
        N.lookups = N.user_lookups - CASE WHEN C.IsDiff = 1 THEN P.user_lookups ELSE 0 END,
        N.updates = N.user_updates - CASE WHEN C.IsDiff = 1 THEN P.user_updates ELSE 0 END
FROM #U N
JOIN #DB DB ON DB.DatabaseID = N.DatabaseID
LEFT JOIN dbo.IndexUsageStats P WITH (FORCESEEK) ON P.InstanceID = @InstanceID
                                                AND P.DatabaseID = N.DatabaseID
                                                AND P.object_id = N.object_id
                                                AND P.index_id = N.index_id
CROSS APPLY (SELECT IsDiff = CASE WHEN P.Epoch = DB.Epoch
                                  AND N.user_seeks >= P.user_seeks
                                  AND N.user_scans >= P.user_scans
                                  AND N.user_lookups >= P.user_lookups
                                  AND N.user_updates >= P.user_updates
                                  THEN 1 ELSE 0 END) C;

/* The day's use, added to the day's row where there is one - collected more than once a day */
UPDATE Dly
    SET Dly.user_seeks += N.seeks,
        Dly.user_scans += N.scans,
        Dly.user_lookups += N.lookups,
        Dly.user_updates += N.updates
FROM #U N
JOIN #DB DB ON DB.DatabaseID = N.DatabaseID
JOIN dbo.IndexUsageDaily Dly WITH (FORCESEEK) ON Dly.InstanceID = @InstanceID
                                              AND Dly.SnapshotDate = @Day
                                              AND Dly.DatabaseID = N.DatabaseID
                                              AND Dly.object_id = N.object_id
                                              AND Dly.index_id = N.index_id
WHERE DB.IsDaily = 1
AND N.seeks + N.scans + N.lookups + N.updates > 0;

INSERT INTO dbo.IndexUsageDaily (InstanceID, SnapshotDate, DatabaseID, object_id, index_id, user_seeks, user_scans, user_lookups, user_updates)
SELECT @InstanceID,
       @Day,
       N.DatabaseID,
       N.object_id,
       N.index_id,
       N.seeks,
       N.scans,
       N.lookups,
       N.updates
FROM #U N
JOIN #DB DB ON DB.DatabaseID = N.DatabaseID
WHERE DB.IsDaily = 1
AND N.seeks + N.scans + N.lookups + N.updates > 0
AND NOT EXISTS (SELECT 1
                FROM dbo.IndexUsageDaily Dly WITH (FORCESEEK)
                WHERE Dly.InstanceID = @InstanceID
                AND Dly.SnapshotDate = @Day
                AND Dly.DatabaseID = N.DatabaseID
                AND Dly.object_id = N.object_id
                AND Dly.index_id = N.index_id);

/* The state of each database - first, as the indexes refer to it */
UPDATE S
    SET S.sqlserver_start_time = @StartTime,
        S.create_date = DB.create_date,
        S.Epoch = DB.Epoch,
        S.TrackedSince = CASE WHEN DB.IsReset = 1 THEN DB.EpochStart ELSE S.TrackedSince END,
        S.SnapshotDate = @SnapshotDate
FROM dbo.IndexUsageDatabases S WITH (FORCESEEK)
JOIN #DB DB ON S.InstanceID = @InstanceID AND S.DatabaseID = DB.DatabaseID;

/*  Tracked from when its counters started - or, when only the rows changed since a time were sent, from that time: an
    index used before it and not since wasn't sent, so its use isn't known. */
INSERT INTO dbo.IndexUsageDatabases (InstanceID, DatabaseID, sqlserver_start_time, create_date, Epoch, TrackedSince, FirstCollected, SnapshotDate)
SELECT @InstanceID,
       DB.DatabaseID,
       @StartTime,
       DB.create_date,
       DB.Epoch,
       COALESCE(CASE WHEN DB.all_rows = 0 AND DATEADD(mi, @UTCOffset, @SinceLocal) > DB.EpochStart THEN DATEADD(mi, @UTCOffset, @SinceLocal) END, DB.EpochStart, @SnapshotDate),
       @SnapshotDate,
       @SnapshotDate
FROM #DB DB
WHERE DB.IsStored = 0;

UPDATE P
    SET P.Epoch = DB.Epoch,
        P.user_seeks = N.user_seeks,
        P.user_scans = N.user_scans,
        P.user_lookups = N.user_lookups,
        P.user_updates = N.user_updates,
        P.TotalSeeks += N.seeks,
        P.TotalScans += N.scans,
        P.TotalLookups += N.lookups,
        P.TotalUpdates += N.updates,
        P.LastRead = CASE WHEN N.LastRead > P.LastRead OR P.LastRead IS NULL THEN N.LastRead ELSE P.LastRead END,
        P.LastWrite = CASE WHEN N.LastWrite > P.LastWrite OR P.LastWrite IS NULL THEN N.LastWrite ELSE P.LastWrite END,
        P.SnapshotDate = @SnapshotDate
FROM dbo.IndexUsageStats P WITH (FORCESEEK)
JOIN #U N ON P.InstanceID = @InstanceID AND P.DatabaseID = N.DatabaseID AND P.object_id = N.object_id AND P.index_id = N.index_id
JOIN #DB DB ON DB.DatabaseID = N.DatabaseID
WHERE N.IsStored = 1;

INSERT INTO dbo.IndexUsageStats (InstanceID, DatabaseID, object_id, index_id, Epoch, user_seeks, user_scans, user_lookups, user_updates,
                                 TotalSeeks, TotalScans, TotalLookups, TotalUpdates, LastRead, LastWrite, FirstCollected, SnapshotDate)
SELECT @InstanceID,
       N.DatabaseID,
       N.object_id,
       N.index_id,
       DB.Epoch,
       N.user_seeks,
       N.user_scans,
       N.user_lookups,
       N.user_updates,
       N.seeks,
       N.scans,
       N.lookups,
       N.updates,
       N.LastRead,
       N.LastWrite,
       @SnapshotDate,
       @SnapshotDate
FROM #U N
JOIN #DB DB ON DB.DatabaseID = N.DatabaseID
WHERE N.IsStored = 0;

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
                             @Reference = @Ref,
                             @SnapshotDate = @SnapshotDate

COMMIT
