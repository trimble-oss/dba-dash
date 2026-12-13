CREATE PROC dbo.UnusedIndexes_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    @MinDaysTracked INT = 7,
    @IncludeRarelyUsed BIT = 0,
    /* Unique indexes too - left out by default: they enforce uniqueness without being read, so there is rarely anything to do */
    @IncludeUnique BIT = 0,
    /* The first result only - for dbo.IndexFindings_Get, which reads it with INSERT ... EXEC */
    @FindingsOnly BIT = 0
)
AS
/*
    Nonclustered indexes that aren't read - from the IndexDefinitions collection (the indexes there are) and the IndexUsage
    collection (how each has been used, added up across restarts).  An index is maintained on every write to its table,
    so one that isn't read is all cost.

      Unused      - not read since its usage has been tracked: since the database's usage was first collected without a
                    break (dbo.IndexUsageDatabases.TrackedSince), or since the index was created if later.  Listed once
                    tracked for @MinDaysTracked days.
      Rarely used - @IncludeRarelyUsed only: read fewer times than the days tracked, and written more often than read.

    Primary keys and unique constraints aren't listed, nor are the indexes of memory-optimized tables, whose use the DMV
    doesn't count.  Nor are unique indexes, unless @IncludeUnique - then without a drop
    script: one enforces uniqueness unread, so its not being read is rarely a reason to drop it.  An index created after the IndexDefinitions collection started is tracked from when it was first seen; one
    there before is assumed to be as old as the database's tracking.

    Availability groups: an index read only on a readable secondary is still used.  Usage is added up across the
    replicas of the database (dbo.DatabasesHADR), each instance collected separately, and the database is shown once -
    from the primary where it is in scope.  Tracked from when the last of the replicas collected was; the replicas not
    collected are counted, as their reads aren't known.

    Queries: where the Query Stats collection has captured plans that read an index, they are counted (dbo.IndexPlanUse),
    and an index a captured query names in a hint has no drop script - that query fails once it is gone.

    The second result is how far each database is tracked, or why it isn't listed.
*/
SET NOCOUNT ON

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

/*  The databases in scope with index definitions, their availability group database, and whether this is its primary
    replica */
CREATE TABLE #DB (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    GroupDatabaseID UNIQUEIDENTIFIER NULL,
    IsPrimary BIT NOT NULL,
    IsShown BIT NOT NULL DEFAULT (0),
    DefinitionsFirstSeen DATETIME2(2) NULL,
    UsageSince DATETIME2(2) NULL,
    UsageCollected DATETIME2(2) NULL,
    Replicas INT NULL,
    ReplicasCollected INT NULL,
    PRIMARY KEY (InstanceID, DatabaseID)
);

INSERT INTO #DB (InstanceID, DatabaseID, GroupDatabaseID, IsPrimary)
SELECT DD.InstanceID,
       DD.DatabaseID,
       H.group_database_id,
       ISNULL(H.IsPrimary, 0)
FROM #Scope S
JOIN dbo.IndexDefinitionDatabases DD WITH (FORCESEEK) ON DD.InstanceID = S.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = DD.DatabaseID
OUTER APPLY (SELECT TOP (1) HA.group_database_id,
                    IsPrimary = CASE WHEN HA.is_local = 1 AND HA.is_primary_replica = 1 THEN 1 ELSE 0 END
             FROM dbo.DatabasesHADR HA
             WHERE HA.DatabaseID = DD.DatabaseID
             ORDER BY HA.is_local DESC) H
WHERE D.IsActive = 1
AND (@DatabaseID IS NULL OR DD.DatabaseID = @DatabaseID)
OPTION (RECOMPILE);

/* Each database once: an availability group database from its primary if that is in scope, or the first instance */
WITH Ranked AS (
    SELECT IsShown,
           rnum = ROW_NUMBER() OVER (PARTITION BY GroupDatabaseID,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN InstanceID END,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN DatabaseID END
                                     ORDER BY IsPrimary DESC, InstanceID)
    FROM #DB
)
UPDATE Ranked
    SET IsShown = 1
WHERE rnum = 1;

/* The databases whose usage counts for each shown: itself, and the other replicas of an availability group database */
CREATE TABLE #Member (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    MemberInstanceID INT NOT NULL,
    MemberDatabaseID INT NOT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, MemberDatabaseID)
);

INSERT INTO #Member (InstanceID, DatabaseID, MemberInstanceID, MemberDatabaseID)
SELECT DB.InstanceID, DB.DatabaseID, DB.InstanceID, DB.DatabaseID
FROM #DB DB
WHERE DB.IsShown = 1
UNION
SELECT DB.InstanceID, DB.DatabaseID, MD.InstanceID, MD.DatabaseID
FROM #DB DB
JOIN dbo.DatabasesHADR HA ON HA.group_database_id = DB.GroupDatabaseID
JOIN dbo.Databases MD ON MD.DatabaseID = HA.DatabaseID
WHERE DB.IsShown = 1
AND MD.IsActive = 1;

/*  Tracked from when the last replica's tracking started, to when the first was last collected: the time every
    replica collected is known for */
UPDATE DB
    SET DB.UsageSince = T.UsageSince,
        DB.UsageCollected = T.UsageCollected,
        DB.Replicas = CASE WHEN G.Replicas > T.Members THEN G.Replicas ELSE T.Members END,
        DB.ReplicasCollected = T.ReplicasCollected
FROM #DB DB
CROSS APPLY (SELECT UsageSince = MAX(UD.TrackedSince),
                    UsageCollected = MIN(UD.SnapshotDate),
                    Members = COUNT(*),
                    ReplicasCollected = COUNT(UD.DatabaseID)
             FROM #Member M
             LEFT JOIN dbo.IndexUsageDatabases UD WITH (FORCESEEK) ON UD.InstanceID = M.MemberInstanceID AND UD.DatabaseID = M.MemberDatabaseID
             WHERE M.InstanceID = DB.InstanceID
             AND M.DatabaseID = DB.DatabaseID) T
/*  The availability group's replicas, from the replica ids the monitored replicas report: a replica that isn't
    monitored is known only from the primary's rows, which carry the primary's DatabaseID, so it isn't a member above */
OUTER APPLY (SELECT Replicas = COUNT(DISTINCT HA.replica_id)
             FROM dbo.DatabasesHADR HA
             JOIN dbo.Databases HD ON HD.DatabaseID = HA.DatabaseID
             WHERE HA.group_database_id = DB.GroupDatabaseID
             AND HD.IsActive = 1
             AND HA.replica_id <> '00000000-0000-0000-0000-000000000000') G
WHERE DB.IsShown = 1;

/* When the IndexDefinitions collection first saw the database's indexes - an index seen later is newer */
UPDATE DB
    SET DB.DefinitionsFirstSeen = F.FirstSeen
FROM #DB DB
CROSS APPLY (SELECT FirstSeen = MIN(I.FirstSeen)
             FROM dbo.IndexDefinitions I WITH (FORCESEEK)
             WHERE I.InstanceID = DB.InstanceID
             AND I.DatabaseID = DB.DatabaseID) F
WHERE DB.IsShown = 1
AND DB.UsageSince IS NOT NULL;

/* The usage of each index, added up across the replicas */
CREATE TABLE #Usage (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    Seeks BIGINT NOT NULL,
    Scans BIGINT NOT NULL,
    Lookups BIGINT NOT NULL,
    Updates BIGINT NOT NULL,
    LastRead DATETIME2(3) NULL,
    LastWrite DATETIME2(3) NULL,
    PRIMARY KEY (InstanceID, DatabaseID, object_id, index_id)
);

INSERT INTO #Usage (InstanceID, DatabaseID, object_id, index_id, Seeks, Scans, Lookups, Updates, LastRead, LastWrite)
SELECT M.InstanceID,
       M.DatabaseID,
       U.object_id,
       U.index_id,
       SUM(U.TotalSeeks),
       SUM(U.TotalScans),
       SUM(U.TotalLookups),
       SUM(U.TotalUpdates),
       MAX(U.LastRead),
       MAX(U.LastWrite)
FROM #DB DB
JOIN #Member M ON M.InstanceID = DB.InstanceID AND M.DatabaseID = DB.DatabaseID
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = M.MemberInstanceID AND U.DatabaseID = M.MemberDatabaseID
WHERE DB.IsShown = 1
AND DB.UsageSince IS NOT NULL
GROUP BY M.InstanceID, M.DatabaseID, U.object_id, U.index_id;

/* The indexes to list, before anything is looked up for them */
SELECT DB.InstanceID,
       DB.DatabaseID,
       I.object_id,
       I.SchemaName,
       I.ObjectName,
       I.IndexName,
       I.type,
       I.KeyColumns,
       I.IncludedColumns,
       I.filter_definition,
       I.is_unique,
       I.used_pages,
       I.row_count,
       R.Reads,
       Seeks = ISNULL(U.Seeks, 0),
       Scans = ISNULL(U.Scans, 0),
       Lookups = ISNULL(U.Lookups, 0),
       R.Writes,
       U.LastRead,
       U.LastWrite,
       TrackedSince = T.Since,
       DaysTracked = T.Days,
       DB.Replicas,
       DB.ReplicasCollected,
       DB.UsageCollected,
       DefinitionsCollected = DD.CollectedDate
INTO #Unused
FROM #DB DB
JOIN dbo.IndexDefinitionDatabases DD ON DD.InstanceID = DB.InstanceID AND DD.DatabaseID = DB.DatabaseID
JOIN dbo.IndexDefinitions I WITH (FORCESEEK) ON I.InstanceID = DB.InstanceID AND I.DatabaseID = DB.DatabaseID
LEFT JOIN #Usage U ON U.InstanceID = I.InstanceID AND U.DatabaseID = I.DatabaseID AND U.object_id = I.object_id AND U.index_id = I.index_id
CROSS APPLY (SELECT Reads = ISNULL(U.Seeks + U.Scans + U.Lookups, 0),
                    Writes = ISNULL(U.Updates, 0)) R
/* Tracked from when the database was, or from when the index was first seen if it is newer than the collection */
CROSS APPLY (SELECT Since = CASE WHEN I.FirstSeen > DB.DefinitionsFirstSeen AND I.FirstSeen > DB.UsageSince THEN I.FirstSeen ELSE DB.UsageSince END) S
CROSS APPLY (SELECT Since = S.Since,
                    Days = CAST(DATEDIFF(mi, S.Since, DB.UsageCollected) / 1440.0 AS DECIMAL(9, 1))) T
WHERE DB.IsShown = 1
AND DB.UsageSince IS NOT NULL
AND I.type IN (2, 6)
AND I.is_disabled = 0
AND I.is_hypothetical = 0
/* sys.dm_db_index_usage_stats doesn't count the use of a memory-optimized table's indexes: never read, by it */
AND I.is_memory_optimized = 0
AND I.is_primary_key = 0
AND I.is_unique_constraint = 0
AND (@IncludeUnique = 1 OR I.is_unique = 0)
AND T.Days >= @MinDaysTracked
AND (R.Reads = 0
     OR (@IncludeRarelyUsed = 1 AND R.Reads < T.Days AND R.Writes > R.Reads));

/*  With the queries whose captured plans read each, on any replica - see dbo.IndexPlanUse.  One that hints it gets no
    drop script: the query fails once the index is gone.  A plan reading an index its usage says is unread is one
    that ran before the usage was tracked, or on a replica that isn't collected. */
SELECT X.InstanceID,
       X.DatabaseID,
       X.object_id,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = X.SchemaName + N'.' + X.ObjectName,
       Kind = CASE WHEN X.Reads = 0 THEN 'Unused' ELSE 'Rarely used' END,
       IndexName = X.IndexName,
       IndexType = CASE X.type WHEN 2 THEN 'Nonclustered' WHEN 6 THEN 'Nonclustered columnstore' END,
       IndexKeys = X.KeyColumns,
       IndexIncludes = X.IncludedColumns,
       IndexFilter = X.filter_definition,
       IndexUnique = X.is_unique,
       IndexSizeMB = X.used_pages / 128.0,
       Rows = X.row_count,
       X.Reads,
       X.Seeks,
       X.Scans,
       X.Lookups,
       X.Writes,
       X.LastRead,
       X.LastWrite,
       X.TrackedSince,
       X.DaysTracked,
       X.Replicas,
       X.ReplicasCollected,
       PlanQueries = NULLIF(PU.ReplicaQueries, 0),
       HintedQueries = NULLIF(PU.HintedQueries, 0),
       PU.LastHintedRun,
       Advice = CASE WHEN X.Reads = 0 AND X.Writes = 0
                     THEN N'Neither read nor written since its usage has been tracked: it costs only its space.'
                     WHEN X.Reads = 0
                     THEN N'Not read since its usage has been tracked, but maintained by every write to its table.'
                     ELSE N'Read fewer times than the days its usage has been tracked, and written more often than read: does what reads it justify its upkeep?' END
                + CASE WHEN X.ReplicasCollected < X.Replicas
                       THEN N'  ' + CAST(X.Replicas - X.ReplicasCollected AS NVARCHAR(10)) + N' of the database''s availability group replicas aren''t collected: reads there aren''t known.'
                       ELSE N'' END
                + CASE WHEN PU.HintedQueries > 0
                       THEN N'  ' + CAST(PU.HintedQueries AS NVARCHAR(10)) + N' captured ' + CASE WHEN PU.HintedQueries = 1 THEN N'query names' ELSE N'queries name' END
                            + N' it in a hint, so ' + CASE WHEN PU.HintedQueries = 1 THEN N'it fails' ELSE N'they fail' END + N' once it is gone: change ' + CASE WHEN PU.HintedQueries = 1 THEN N'it' ELSE N'them' END + N' first.'
                       WHEN X.Reads = 0 AND PU.ReplicaQueries > 0
                       THEN N'  Yet ' + CAST(PU.ReplicaQueries AS NVARCHAR(10)) + N' captured ' + CASE WHEN PU.ReplicaQueries = 1 THEN N'query has a plan that reads' ELSE N'queries have a plan that reads' END
                            + N' it: one that ran before its usage was tracked, or where reads aren''t collected.'
                       ELSE N'' END
                + CASE WHEN X.is_unique = 1
                       THEN N'  It is unique, so it enforces uniqueness without being read: keep it unless that is enforced some other way.'
                       WHEN PU.HintedQueries > 0
                       THEN N''
                       ELSE N'  Before dropping it, check it isn''t needed by something that runs less often than it has been tracked - a month end, a year end - or named in an index hint by a query the Query Stats collection hasn''t captured.  Script it first: dropping it is only undone by creating it again.' END,
       DropScript = CASE WHEN X.is_unique = 0 AND ISNULL(PU.HintedQueries, 0) = 0
                         THEN CONCAT(N'USE ', QUOTENAME(D.name), N';', NCHAR(13), NCHAR(10),
                                     N'DROP INDEX ', QUOTENAME(X.IndexName), N' ON ', QUOTENAME(X.SchemaName), N'.', QUOTENAME(X.ObjectName), N';') END,
       X.UsageCollected,
       X.DefinitionsCollected,
       /* The table's name in parts, for its definition - TableName joins them */
       X.SchemaName,
       X.ObjectName
FROM #Unused X
JOIN dbo.Instances Inst ON Inst.InstanceID = X.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = X.DatabaseID
OUTER APPLY dbo.IndexPlanUse(X.InstanceID, X.DatabaseID, X.SchemaName, X.ObjectName, X.IndexName) PU
ORDER BY CASE WHEN X.Reads = 0 THEN 0 ELSE 1 END, X.Writes DESC, X.used_pages DESC, Inst.InstanceDisplayName, D.name, TableName, X.IndexName;

IF @FindingsOnly = 1
    RETURN;

/*  How far each database is tracked: those with index definitions, shown once, and those with usage but no definitions -
    which can't be listed, as there is nothing to say which indexes there are */
SELECT DB.InstanceID,
       DB.DatabaseID,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       Status = CASE WHEN DB.UsageSince IS NULL THEN 'Usage not collected' ELSE 'Tracked' END,
       TrackedSince = DB.UsageSince,
       DaysTracked = CAST(DATEDIFF(mi, DB.UsageSince, DB.UsageCollected) / 1440.0 AS DECIMAL(9, 1)),
       UsageCollected = DB.UsageCollected,
       DefinitionsCollected = DD.CollectedDate,
       DB.Replicas,
       DB.ReplicasCollected
FROM #DB DB
JOIN dbo.Instances Inst ON Inst.InstanceID = DB.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = DB.DatabaseID
JOIN dbo.IndexDefinitionDatabases DD ON DD.InstanceID = DB.InstanceID AND DD.DatabaseID = DB.DatabaseID
WHERE DB.IsShown = 1
UNION ALL
SELECT UD.InstanceID,
       UD.DatabaseID,
       Inst.InstanceDisplayName,
       D.name,
       'Index definitions not collected',
       UD.TrackedSince,
       CAST(DATEDIFF(mi, UD.TrackedSince, UD.SnapshotDate) / 1440.0 AS DECIMAL(9, 1)),
       UD.SnapshotDate,
       NULL,
       NULL,
       NULL
FROM #Scope S
JOIN dbo.IndexUsageDatabases UD WITH (FORCESEEK) ON UD.InstanceID = S.InstanceID
JOIN dbo.Instances Inst ON Inst.InstanceID = UD.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = UD.DatabaseID
WHERE D.IsActive = 1
AND (@DatabaseID IS NULL OR UD.DatabaseID = @DatabaseID)
AND NOT EXISTS (SELECT 1
                FROM dbo.IndexDefinitionDatabases DD
                WHERE DD.InstanceID = UD.InstanceID
                AND DD.DatabaseID = UD.DatabaseID)
ORDER BY Status, Instance, [Database]
OPTION (RECOMPILE);
