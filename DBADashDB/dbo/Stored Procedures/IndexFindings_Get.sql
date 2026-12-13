CREATE PROC dbo.IndexFindings_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    /* Unused and rarely used: tracked for at least this long - see dbo.UnusedIndexes_Get */
    @MinDaysTracked INT = 7,
    /*  Too small to matter: unused, rarely used, duplicate, covered and wide indexes smaller than @MinSizeMB are left out
        unless written at least @MinWritesPerDay times a day.  Writes are the IndexUsage collection's, so without it size
        alone decides. */
    @MinSizeMB INT = 100,
    @MinWritesPerDay INT = 1000,
    /* High priority only for an index this big, or written this many times a day - see Priority below */
    @HighSizeMB INT = 10240,
    @HighWritesPerDay INT = 100000,
    /* Missing: wanted at least this many times in the last 7 days, by queries it would make this much cheaper on average */
    @MissingMinUses BIGINT = 100,
    @MissingMinImpact FLOAT = 50,
    /* The most beneficial suggestions considered, before those thresholds - apart from @Top, so the counts don't depend on how many are listed */
    @MissingTop INT = 1000,
    /* Heaps this size or larger */
    @HeapMinMB INT = 100,
    /* Tables with more nonclustered indexes than this */
    @MaxNonclusteredIndexes INT = 10,
    /* Indexes with more key columns than this, or more key and included columns together */
    @MaxKeyColumns INT = 5,
    @MaxColumns INT = 15,
    /*  Clustered indexes whose key is wider than this many bytes - the key is copied into every nonclustered index.  The
        declared size: a variable-length column counts as its maximum.  32 bytes is two GUIDs.  Low priority however wide:
        there can be good reasons for a longer key, and changing it is a rebuild. */
    @MaxClusteredKeyBytes INT = 32,
    /* Indexes this size or larger with a fill factor below @LowFillFactor */
    @LowFillFactor INT = 80,
    @FillFactorMinMB INT = 100,
    /* Only this finding (as named in the Finding column), and only this priority - the summary's drill-down */
    @Finding VARCHAR(50) = NULL,
    @Priority TINYINT = NULL,
    @Top INT = 1000
)
AS
/*
    What is worth looking at in the indexes, in one list across the instances in scope, most important first - a native
    take on sp_BlitzIndex.  From the index collections, each optional: what one doesn't collect isn't found.

      From the other index reports, as they find them (each read with its first result only):
        Missing        - dbo.MissingIndexes_Get: suggestions still made, wanted often enough by queries they would help enough
        Duplicates     - dbo.DuplicateIndexes_Get: exact duplicates, and indexes another covers
        Unused         - dbo.UnusedIndexes_Get: not read since tracked, and rarely used
      From the IndexDefinitions collection here:
        disabled and hypothetical indexes, large heaps, heaps with a nonclustered primary key, tables with many
        indexes, wide clustered keys, wide indexes, non-unique clustered indexes, low fill factors

    Priority: 1 High - a big or busy index (@HighSizeMB, @HighWritesPerDay) costing writes and space for nothing, or a
    table that can't be used.  2 Medium - worth acting on after a look.  3 Low - worth knowing.  Within a priority, the
    largest or most beneficial first.  An unused or duplicate index too small and too rarely written to matter
    (@MinSizeMB, @MinWritesPerDay) isn't listed.  The definitions are the same
    on every availability group replica, so what is found from them is shown once - from the primary where it is in
    scope - as Unused Indexes shows usage.  Missing indexes are each replica's own.

    Scripts only, to review and run - nothing here changes anything.  Two results: how many of each finding there are in
    all, then the findings themselves, the first @Top of them.
*/
SET NOCOUNT ON

/* The temp tables here are named apart from those of the procedures read with INSERT ... EXEC: a procedure called from
   here that makes a #Unused of its own would compile against this one's instead */
CREATE TABLE #FFinding (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NULL,
    Priority TINYINT NOT NULL,
    Finding VARCHAR(50) COLLATE DATABASE_DEFAULT NOT NULL,
    TableName NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    /* A missing index's lists its columns, each list up to 4,000 characters */
    Detail NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    SizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    Reads BIGINT NULL,
    Writes BIGINT NULL,
    WritesPerDay DECIMAL(19, 1) NULL,
    EstimatedBenefit FLOAT NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Script NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    /* The size or benefit the findings of a priority are ordered by */
    Rank FLOAT NOT NULL
);

/* ---------------------------------------------------------------- Missing */
CREATE TABLE #FMissing (
    InstanceID INT NOT NULL,
    MissingIndexID INT NOT NULL,
    DatabaseID INT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    EqualityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    InequalityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    IncludedColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    EstimatedBenefit FLOAT NULL,
    Uses BIGINT NULL,
    UserSeeks BIGINT NULL,
    UserScans BIGINT NULL,
    AvgQueryCost FLOAT NULL,
    AvgImpact FLOAT NULL,
    SinceStartBenefit FLOAT NULL,
    SinceStartUses BIGINT NULL,
    SinceStartAvgQueryCost FLOAT NULL,
    SinceStartAvgImpact FLOAT NULL,
    LastUsed DATETIME2 NULL,
    Status VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    PlanStatements INT NULL,
    DMVQueries INT NULL,
    OtherSuggestionsOnTable INT NULL,
    CreateIndex NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    FirstSeen DATETIME2 NULL,
    FirstCollected DATETIME2 NULL,
    LastCollected DATETIME2 NULL
);

INSERT INTO #FMissing
EXEC dbo.MissingIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @StillSuggested = 1,
                            @Top = @MissingTop, @FindingsOnly = 1;

INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, EstimatedBenefit, Advice, Script, Rank)
SELECT M.InstanceID,
       M.DatabaseID,
       T.object_id,
       2,
       'Missing index',
       M.TableName,
       NULL,
       /* NVARCHAR(MAX) pieces: with only bounded inputs, + and CONCAT stop at 4,000 characters */
       CONCAT(CONVERT(NVARCHAR(MAX), N'On '),
              ISNULL(CONVERT(NVARCHAR(MAX), M.EqualityColumns) + CASE WHEN M.InequalityColumns IS NOT NULL THEN N', ' ELSE N'' END, N''), M.InequalityColumns,
              CONVERT(NVARCHAR(MAX), N' INCLUDE (') + M.IncludedColumns + N')',
              N': wanted ', FORMAT(M.Uses, 'N0'), N' times in 7 days, ', FORMAT(M.AvgImpact, 'N0'), N'% cheaper on average'),
       M.EstimatedBenefit,
       N'SQL Server''s suggestion, from the missing index DMVs.  Weigh it against the indexes the table has - one of them may need only a column added - and against its other suggestions'
       + CASE WHEN M.OtherSuggestionsOnTable > 0 THEN N' (' + CAST(M.OtherSuggestionsOnTable AS NVARCHAR(10)) + N' more)' ELSE N'' END
       + N': one index can often serve several.  Every index added is maintained by every write to the table.',
       M.CreateIndex,
       ISNULL(M.EstimatedBenefit, 0)
FROM #FMissing M
/* The table, for its indexes - by name: the suggestion has no object_id */
OUTER APPLY (SELECT TOP (1) I.object_id
             FROM dbo.IndexDefinitions I
             WHERE I.InstanceID = M.InstanceID
             AND I.DatabaseID = M.DatabaseID
             AND I.SchemaName = M.SchemaName
             AND I.ObjectName = M.ObjectName) T
WHERE M.DatabaseID IS NOT NULL
AND ISNULL(M.Uses, 0) >= @MissingMinUses
AND ISNULL(M.AvgImpact, 0) >= @MissingMinImpact;

/* ---------------------------------------------------------------- Duplicates */
CREATE TABLE #FDuplicate (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Kind VARCHAR(50) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    IndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexUnique BIT NULL,
    IndexConstraint VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexSizeMB DECIMAL(19, 2) NULL,
    OtherIndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexType VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexSizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    PlanQueries INT NULL,
    HintedQueries INT NULL,
    LastHintedRun DATETIME2 NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    DropScript NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFirstSeen DATETIME2 NULL,
    Collected DATETIME2 NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
);

INSERT INTO #FDuplicate
EXEC dbo.DuplicateIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @IncludeOverlapping = 0,
                              @FindingsOnly = 1;

/* ---------------------------------------------------------------- Unused */
CREATE TABLE #FUnused (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Kind VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    IndexType VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexUnique BIT NULL,
    IndexSizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    Reads BIGINT NULL,
    Seeks BIGINT NULL,
    Scans BIGINT NULL,
    Lookups BIGINT NULL,
    Writes BIGINT NULL,
    LastRead DATETIME2 NULL,
    LastWrite DATETIME2 NULL,
    TrackedSince DATETIME2 NULL,
    DaysTracked DECIMAL(9, 1) NULL,
    Replicas INT NULL,
    ReplicasCollected INT NULL,
    PlanQueries INT NULL,
    HintedQueries INT NULL,
    LastHintedRun DATETIME2 NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    DropScript NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    UsageCollected DATETIME2 NULL,
    DefinitionsCollected DATETIME2 NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
);

INSERT INTO #FUnused
EXEC dbo.UnusedIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @MinDaysTracked = @MinDaysTracked,
                           @IncludeRarelyUsed = 1, @FindingsOnly = 1;

/* ---------------------------------------------------------------- From the definitions */

CREATE TABLE #FScope (InstanceID INT PRIMARY KEY);

INSERT INTO #FScope (InstanceID)
SELECT ID
FROM @InstanceIDs
WHERE @InstanceID IS NULL OR ID = @InstanceID;

/* Instance level views pass @InstanceID alone */
IF NOT EXISTS (SELECT 1 FROM #FScope) AND @InstanceID IS NOT NULL
BEGIN
    INSERT INTO #FScope (InstanceID) VALUES (@InstanceID);
END;

/* The databases with index definitions, each shown once: an availability group database from its primary if that is in
   scope, as dbo.UnusedIndexes_Get does */
CREATE TABLE #FDB (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    GroupDatabaseID UNIQUEIDENTIFIER NULL,
    IsPrimary BIT NOT NULL,
    IsShown BIT NOT NULL DEFAULT (0),
    PRIMARY KEY (InstanceID, DatabaseID)
);

INSERT INTO #FDB (InstanceID, DatabaseID, GroupDatabaseID, IsPrimary)
SELECT DD.InstanceID,
       DD.DatabaseID,
       H.group_database_id,
       ISNULL(H.IsPrimary, 0)
FROM #FScope S
JOIN dbo.IndexDefinitionDatabases DD WITH (FORCESEEK) ON DD.InstanceID = S.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = DD.DatabaseID
OUTER APPLY (SELECT TOP (1) HA.group_database_id,
                    IsPrimary = CASE WHEN HA.is_local = 1 AND HA.is_primary_replica = 1 THEN 1 ELSE 0 END
             FROM dbo.DatabasesHADR HA
             WHERE HA.DatabaseID = DD.DatabaseID
             ORDER BY HA.is_local DESC) H
WHERE D.IsActive = 1
AND DD.CollectedDate IS NOT NULL
AND (@DatabaseID IS NULL OR DD.DatabaseID = @DatabaseID)
OPTION (RECOMPILE);

WITH Ranked AS (
    SELECT IsShown,
           rnum = ROW_NUMBER() OVER (PARTITION BY GroupDatabaseID,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN InstanceID END,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN DatabaseID END
                                     ORDER BY IsPrimary DESC, InstanceID)
    FROM #FDB
)
UPDATE Ranked
    SET IsShown = 1
WHERE rnum = 1;

/*  How often each index is written - from the IndexUsage collection, on every availability group replica, as writes
    happen on whichever is primary.  The databases whose usage counts for each shown: itself and its other replicas, as
    dbo.UnusedIndexes_Get adds them up. */
CREATE TABLE #FMember (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    MemberInstanceID INT NOT NULL,
    MemberDatabaseID INT NOT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, MemberDatabaseID)
);

INSERT INTO #FMember (InstanceID, DatabaseID, MemberInstanceID, MemberDatabaseID)
SELECT DB.InstanceID, DB.DatabaseID, DB.InstanceID, DB.DatabaseID
FROM #FDB DB
WHERE DB.IsShown = 1
UNION
SELECT DB.InstanceID, DB.DatabaseID, MD.InstanceID, MD.DatabaseID
FROM #FDB DB
JOIN dbo.DatabasesHADR HA ON HA.group_database_id = DB.GroupDatabaseID
JOIN dbo.Databases MD ON MD.DatabaseID = HA.DatabaseID
WHERE DB.IsShown = 1
AND MD.IsActive = 1;

/* Days each database's usage is known for - the longest of its replicas.  None where usage isn't collected. */
SELECT M.InstanceID,
       M.DatabaseID,
       Days = MAX(DATEDIFF(mi, UD.TrackedSince, UD.SnapshotDate)) / 1440.0
INTO #FTracked
FROM #FMember M
JOIN dbo.IndexUsageDatabases UD WITH (FORCESEEK) ON UD.InstanceID = M.MemberInstanceID AND UD.DatabaseID = M.MemberDatabaseID
GROUP BY M.InstanceID, M.DatabaseID;

SELECT M.InstanceID,
       M.DatabaseID,
       U.object_id,
       U.index_id,
       Writes = SUM(U.TotalUpdates)
INTO #FWrites
FROM #FMember M
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = M.MemberInstanceID AND U.DatabaseID = M.MemberDatabaseID
WHERE U.TotalUpdates > 0
GROUP BY M.InstanceID, M.DatabaseID, U.object_id, U.index_id;

/* The indexes of the databases shown, with what the rules below need */
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       I.index_id,
       I.SchemaName,
       I.ObjectName,
       I.IndexName,
       I.type,
       I.is_disabled,
       I.is_hypothetical,
       I.is_unique,
       I.is_primary_key,
       I.is_unique_constraint,
       I.fill_factor,
       I.KeyColumnCount,
       IncludedColumnCount = CASE WHEN I.IncludedColumns IS NULL THEN 0
                                  ELSE (LEN(I.IncludedColumns) - LEN(REPLACE(I.IncludedColumns, N'], [', N''))) / 4 + 1 END,
       I.KeyColumns,
       I.IncludedColumns,
       I.row_count,
       SizeMB = CAST(I.used_pages / 128.0 AS DECIMAL(19, 2)),
       /* NULL where usage isn't collected for the database */
       WritesPerDay = CAST(ISNULL(W.Writes, 0) / NULLIF(T.Days, 0) AS DECIMAL(19, 1)),
       DatabaseName = D.name
INTO #FIx
FROM #FDB DB
JOIN dbo.IndexDefinitions I WITH (FORCESEEK) ON I.InstanceID = DB.InstanceID AND I.DatabaseID = DB.DatabaseID
JOIN dbo.Databases D ON D.DatabaseID = DB.DatabaseID
LEFT JOIN #FTracked T ON T.InstanceID = DB.InstanceID AND T.DatabaseID = DB.DatabaseID
LEFT JOIN #FWrites W ON W.InstanceID = I.InstanceID AND W.DatabaseID = I.DatabaseID AND W.object_id = I.object_id AND W.index_id = I.index_id
WHERE DB.IsShown = 1;

/*  Unused and rarely used, as dbo.UnusedIndexes_Get finds them, with their writes a day there - not unique indexes, which
    enforce something without being read.  Unused: high if big or busy, medium if written, low if not.  Rarely used:
    medium if big or busy. */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, Reads, Writes, WritesPerDay, Advice, Script, Rank)
SELECT U.InstanceID,
       U.DatabaseID,
       U.object_id,
       CASE WHEN U.Kind = 'Unused' AND C.IsBig = 1 THEN 1
            WHEN U.Kind = 'Unused' AND U.Writes > 0 THEN 2
            WHEN U.Kind = 'Unused' THEN 3
            WHEN C.IsBig = 1 THEN 2
            ELSE 3 END,
       CASE WHEN U.Kind = 'Unused' THEN 'Unused index' ELSE 'Rarely used index' END,
       U.TableName,
       U.IndexName,
       CASE WHEN U.Kind = 'Unused'
            THEN CONCAT(N'Not read in ', U.DaysTracked, N' days, written ', FORMAT(U.Writes, 'N0'), N' times')
            ELSE CONCAT(N'Read ', FORMAT(U.Reads, 'N0'), N' and written ', FORMAT(U.Writes, 'N0'), N' times in ', U.DaysTracked, N' days') END
       + CASE WHEN U.HintedQueries > 0 THEN N' - named in a hint' ELSE N'' END,
       U.IndexSizeMB,
       U.Rows,
       U.Reads,
       U.Writes,
       C.WritesPerDay,
       U.Advice,
       U.DropScript,
       /* What it costs: its writes, then its size */
       ISNULL(C.WritesPerDay, 0) * 1000000.0 + ISNULL(U.IndexSizeMB, 0)
FROM #FUnused U
CROSS APPLY (SELECT WritesPerDay = CAST(U.Writes / NULLIF(U.DaysTracked, 0) AS DECIMAL(19, 1))) W
CROSS APPLY (SELECT W.WritesPerDay,
                    IsSmall = CASE WHEN ISNULL(U.IndexSizeMB, 0) < @MinSizeMB AND ISNULL(W.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END,
                    IsBig = CASE WHEN U.IndexSizeMB >= @HighSizeMB OR W.WritesPerDay >= @HighWritesPerDay THEN 1 ELSE 0 END) C
WHERE C.IsSmall = 0;

/*  Duplicates, each database once as for the rest from the definitions.  An exact duplicate is high if big or busy, else
    medium; one covered by another index medium if big or busy, else low. */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, WritesPerDay, Advice, Script, Rank)
SELECT D.InstanceID,
       D.DatabaseID,
       D.object_id,
       CASE WHEN D.Kind = 'Covered, but unique' THEN 3
            WHEN D.Kind = 'Exact duplicate' THEN CASE WHEN C.IsBig = 1 THEN 1 ELSE 2 END
            WHEN C.IsBig = 1 THEN 2
            ELSE 3 END,
       CASE D.Kind WHEN 'Exact duplicate' THEN 'Duplicate index'
                   WHEN 'Covered by a wider index' THEN 'Covered index'
                   WHEN 'Same keys as clustered' THEN 'Same keys as clustered'
                   ELSE 'Covered unique index' END,
       D.TableName,
       D.IndexName,
       CONCAT(D.Kind, N': ', D.OtherIndexName, N' (', D.OtherIndexType, N')')
       + CASE WHEN D.HintedQueries > 0 THEN N' - named in a hint' ELSE N'' END,
       D.IndexSizeMB,
       D.Rows,
       C.WritesPerDay,
       D.Advice,
       D.DropScript,
       ISNULL(C.WritesPerDay, 0) * 1000000.0 + ISNULL(D.IndexSizeMB, 0)
FROM #FDuplicate D
JOIN #FDB DB ON DB.InstanceID = D.InstanceID AND DB.DatabaseID = D.DatabaseID AND DB.IsShown = 1
OUTER APPLY (SELECT TOP (1) I.WritesPerDay
             FROM #FIx I
             WHERE I.InstanceID = D.InstanceID AND I.DatabaseID = D.DatabaseID AND I.object_id = D.object_id AND I.IndexName = D.IndexName) I
CROSS APPLY (SELECT I.WritesPerDay,
                    IsSmall = CASE WHEN ISNULL(D.IndexSizeMB, 0) < @MinSizeMB AND ISNULL(I.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END,
                    IsBig = CASE WHEN D.IndexSizeMB >= @HighSizeMB OR I.WritesPerDay >= @HighWritesPerDay THEN 1 ELSE 0 END) C
WHERE C.IsSmall = 0;

/* Each table: whether it is a heap, and how many nonclustered indexes it has */
SELECT InstanceID,
       DatabaseID,
       object_id,
       IsHeap = MAX(CASE WHEN type = 0 THEN 1 ELSE 0 END),
       HeapMB = SUM(CASE WHEN type = 0 THEN SizeMB END),
       NonclusteredIndexes = SUM(CASE WHEN type IN (2, 6) AND is_hypothetical = 0 THEN 1 ELSE 0 END)
INTO #FTable
FROM #FIx
GROUP BY InstanceID, DatabaseID, object_id;

CREATE UNIQUE CLUSTERED INDEX IX_FTable ON #FTable (InstanceID, DatabaseID, object_id);

/* Script helpers: the database, then the index on its table */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, WritesPerDay, Advice, Script, Rank)
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       R.Priority,
       R.Finding,
       I.SchemaName + N'.' + I.ObjectName,
       I.IndexName,
       R.Detail,
       I.SizeMB,
       I.row_count,
       I.WritesPerDay,
       R.Advice,
       CASE WHEN R.Script IS NOT NULL THEN CONCAT(N'USE ', QUOTENAME(I.DatabaseName), N';', NCHAR(13), NCHAR(10), R.Script) END,
       I.SizeMB
FROM #FIx I
CROSS APPLY (SELECT OnTable = QUOTENAME(I.IndexName) + N' ON ' + QUOTENAME(I.SchemaName) + N'.' + QUOTENAME(I.ObjectName)) N
JOIN #FTable T ON T.InstanceID = I.InstanceID AND T.DatabaseID = I.DatabaseID AND T.object_id = I.object_id
/* Too small to matter, as for unused and duplicate indexes - for a heap's primary key, the heap's size */
CROSS APPLY (SELECT IsSmall = CASE WHEN (CASE WHEN I.is_primary_key = 1 AND T.IsHeap = 1 THEN T.HeapMB ELSE I.SizeMB END) < @MinSizeMB
                                        AND ISNULL(I.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END) S
/* A clustered key's declared size in bytes, and whether it has a variable-length column, so is up to that size */
OUTER APPLY (SELECT KeyBytes = SUM(C.max_length),
                    IsVariable = MAX(CASE WHEN C.TypeName IN (N'varchar', N'nvarchar', N'varbinary', N'sysname', N'sql_variant') THEN 1 ELSE 0 END)
             FROM dbo.IndexDefinitionColumns C WITH (FORCESEEK)
             WHERE I.type = 1
             AND C.InstanceID = I.InstanceID
             AND C.DatabaseID = I.DatabaseID
             AND C.object_id = I.object_id
             AND C.index_id = I.index_id
             AND C.key_ordinal > 0) K
CROSS APPLY (
    /* A disabled clustered index leaves its table unreadable */
    SELECT 1, 'Disabled clustered index', N'Disabled: the table can''t be read or written until it is rebuilt',
           N'A disabled clustered index takes its table out of use: queries on it fail.  Rebuilding it brings the table back - and its nonclustered indexes, which were disabled with it, are rebuilt only when each is.',
           N'ALTER INDEX ' + N.OnTable + N' REBUILD;'
    WHERE I.is_disabled = 1 AND I.type IN (1, 5)
    UNION ALL
    SELECT 2, 'Disabled index', N'Disabled: kept as a definition, not maintained or used',
           N'A disabled index keeps its definition only.  Rebuild it to use it again, or drop it if it isn''t wanted - left disabled, it is a rebuild away from being maintained again, by anything that rebuilds every index.',
           N'-- Use it again:' + NCHAR(13) + NCHAR(10) + N'-- ALTER INDEX ' + N.OnTable + N' REBUILD;' + NCHAR(13) + NCHAR(10) + N'DROP INDEX ' + N.OnTable + N';'
    WHERE I.is_disabled = 1 AND I.type NOT IN (0, 1, 5) AND I.is_primary_key = 0 AND I.is_unique_constraint = 0
    UNION ALL
    /* A constraint's index can't be dropped with DROP INDEX: rebuilt, or the constraint dropped - a decision about the table */
    SELECT 2, 'Disabled index', CASE WHEN I.is_primary_key = 1 THEN N'Disabled primary key: not enforced, maintained or used' ELSE N'Disabled unique constraint: not enforced, maintained or used' END,
           N'A disabled constraint''s index keeps its definition only, and the constraint isn''t enforced while it is disabled: rows that break it can be added, and rebuilding it then fails.  Rebuild it to enforce the constraint again.  If the constraint isn''t wanted, drop it with ALTER TABLE ... DROP CONSTRAINT - once nothing, such as a foreign key, relies on it.',
           N'ALTER INDEX ' + N.OnTable + N' REBUILD;'
    WHERE I.is_disabled = 1 AND I.type NOT IN (0, 1, 5) AND (I.is_primary_key = 1 OR I.is_unique_constraint = 1)
    UNION ALL
    SELECT 2, 'Hypothetical index', N'Hypothetical: left behind by the Database Engine Tuning Advisor',
           N'A hypothetical index has statistics and no data: the tuning advisor creates them to test ideas and should remove them.  Nothing uses it; its statistics are kept up to date all the same.',
           N'DROP INDEX ' + N.OnTable + N';'
    WHERE I.is_hypothetical = 1
    UNION ALL
    SELECT 3, 'Large heap', CONCAT(N'Heap of ', FORMAT(I.SizeMB, 'N0'), N' MB, ', FORMAT(I.row_count, 'N0'), N' rows', N', ' + CAST(NULLIF(T.NonclusteredIndexes, 0) AS NVARCHAR(10)) + N' nonclustered indexes'),
           N'A table without a clustered index.  Rows updated to be longer move and leave forwarding pointers, which every scan follows, and space freed by deletes is only reused in some cases.  Nonclustered indexes find rows by their physical location.  Most large tables are better with a clustered index - often on what they are most often looked up or ranged by.',
           NULL
    WHERE I.type = 0 AND I.SizeMB >= @HeapMinMB
    UNION ALL
    /* The primary key of a heap, made nonclustered: often by accident, as the clustered index is the usual home for it */
    SELECT 3, 'Heap with nonclustered primary key', CONCAT(N'Heap of ', FORMAT(T.HeapMB, 'N0'), N' MB with its primary key nonclustered, on ', I.KeyColumns),
           N'The table is a heap, though it has a primary key - created nonclustered.  Lookups by the key read the index and then the heap, and the heap has the heap''s problems: forwarded rows and space deletes leave behind.  A clustered primary key is often the better choice; making it so means dropping and recreating the constraint, and any foreign keys that reference it, in a maintenance window.  Keep it a heap where it is written and read in bulk.',
           NULL
    WHERE I.type = 2 AND I.is_primary_key = 1 AND T.IsHeap = 1 AND I.is_disabled = 0 AND S.IsSmall = 0
    UNION ALL
    /* SQL Server makes a non-unique clustered key unique with a hidden uniquifier */
    SELECT 3, 'Non-unique clustered index', CONCAT(N'Clustered on ', I.KeyColumns, N', not unique'),
           N'SQL Server adds a hidden 4-byte uniquifier to each row whose clustered key repeats, and every nonclustered index carries it too.  If the key is unique in practice, declaring it unique saves that and tells the optimizer.  If it isn''t, adding a column that makes it unique - or clustering on something that is - often costs less.  Rebuilding as unique fails where rows repeat.',
           NULL
    WHERE I.type = 1 AND I.is_unique = 0 AND I.is_hypothetical = 0 AND I.is_disabled = 0 AND S.IsSmall = 0
    UNION ALL
    /* The clustered key is in every nonclustered index row */
    SELECT 3, 'Wide clustered key', CONCAT(CASE WHEN K.IsVariable = 1 THEN N'Up to ' END, K.KeyBytes, N' bytes in ', I.KeyColumnCount, CASE WHEN I.KeyColumnCount = 1 THEN N' key column (' ELSE N' key columns (' END, I.KeyColumns, N'), copied into ', T.NonclusteredIndexes, CASE WHEN T.NonclusteredIndexes = 1 THEN N' nonclustered index' ELSE N' nonclustered indexes' END),
           N'Every nonclustered index row holds the clustered key, so a wide key makes each of them larger - more to read, cache and maintain.  A narrow, ever-increasing key (a surrogate such as an identity) keeps them small; the wide one can stay as a unique nonclustered index.  Often it isn''t worth changing: a longer key can be the right one - a link table clustered on both its keys, or a key that range queries read in order - and changing the clustered key rebuilds the table and every index on it.  Worth weighing where the table is big, has many nonclustered indexes and the key is much wider than it needs to be.',
           NULL
    WHERE I.type = 1 AND I.is_hypothetical = 0 AND I.is_disabled = 0 AND K.KeyBytes > @MaxClusteredKeyBytes AND T.NonclusteredIndexes > 0 AND S.IsSmall = 0
    UNION ALL
    SELECT 3, 'Wide index', CONCAT(I.KeyColumnCount, N' key columns', N', ' + CAST(NULLIF(I.IncludedColumnCount, 0) AS NVARCHAR(10)) + N' included'),
           N'A wide index is large to store and to maintain, and often one built for a single query.  Check what uses it - fewer columns, or two narrower indexes, may serve as well.',
           NULL
    WHERE I.type = 2 AND I.is_hypothetical = 0 AND I.is_disabled = 0
    AND (I.KeyColumnCount > @MaxKeyColumns OR I.KeyColumnCount + I.IncludedColumnCount > @MaxColumns)
    AND S.IsSmall = 0
    UNION ALL
    SELECT 3, 'Low fill factor', CONCAT(N'Fill factor ', I.fill_factor, N'%: ', FORMAT(I.SizeMB * (100 - I.fill_factor) / 100.0, 'N0'), N' MB left empty when rebuilt'),
           N'Pages are left partly empty when the index is rebuilt, to make room for inserts in key order.  The space is read by every scan and held in memory.  Unless page splits from inserts in the middle of the key are a problem, 100 (or 0) is usually best.',
           NULL
    WHERE I.type IN (1, 2) AND I.is_hypothetical = 0 AND I.is_disabled = 0
    AND I.fill_factor BETWEEN 1 AND @LowFillFactor - 1 AND I.SizeMB >= @FillFactorMinMB
) R (Priority, Finding, Detail, Advice, Script);

/* Tables with many nonclustered indexes - one finding for the table */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, Advice, Script, Rank)
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       3,
       'Many indexes',
       MAX(I.SchemaName + N'.' + I.ObjectName),
       NULL,
       CONCAT(COUNT(*), N' nonclustered indexes, ', FORMAT(SUM(I.SizeMB), 'N0'), N' MB'),
       SUM(I.SizeMB),
       NULL,
       N'Every write to the table maintains every index on it.  Many indexes on one table often overlap - look for ones another covers or that aren''t read, in Duplicate Indexes and Unused Indexes, or ones that could be merged.',
       NULL,
       COUNT(*) * 1000000.0 + SUM(I.SizeMB)
FROM #FIx I
WHERE I.type IN (2, 6)
AND I.is_hypothetical = 0
GROUP BY I.InstanceID, I.DatabaseID, I.object_id
HAVING COUNT(*) > @MaxNonclusteredIndexes;

/* What each finding is, for the summary */
CREATE TABLE #FKind (
    Finding VARCHAR(50) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
    SortOrder INT NOT NULL,
    Description NVARCHAR(400) COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #FKind (Finding, SortOrder, Description)
VALUES ('Disabled clustered index', 1, N'A disabled clustered index: the table can''t be used until it is rebuilt.'),
       ('Unused index', 2, N'Not read since its usage has been tracked.  High where it is big or busy - maintained for nothing; medium where it is written, low where it isn''t.'),
       ('Duplicate index', 3, N'The same keys, filter and columns as another index on the table.  High where it is big or busy.'),
       ('Missing index', 4, N'An index SQL Server said queries wanted, often enough and with enough benefit.'),
       ('Covered index', 5, N'Another index on the table serves every seek it does.'),
       ('Same keys as clustered', 6, N'A nonclustered index keyed as the clustered index.'),
       ('Rarely used index', 7, N'Read fewer times than the days tracked, and written more often than read.'),
       ('Disabled index', 8, N'A disabled nonclustered index: a definition only.'),
       ('Hypothetical index', 9, N'Left behind by the Database Engine Tuning Advisor.'),
       ('Covered unique index', 10, N'Covered by another index, but unique - it enforces something the other doesn''t.'),
       ('Large heap', 11, N'A large table without a clustered index.'),
       ('Heap with nonclustered primary key', 12, N'A heap whose primary key is a nonclustered index.'),
       ('Many indexes', 13, N'A table with many nonclustered indexes.'),
       ('Wide clustered key', 14, N'A clustered index with a wide key, in declared bytes, copied into every nonclustered index.'),
       ('Wide index', 15, N'A nonclustered index with many key or included columns.'),
       ('Non-unique clustered index', 16, N'A clustered index that isn''t unique: repeated keys get a hidden uniquifier.'),
       ('Low fill factor', 17, N'A large index rebuilt with pages left partly empty.');

SELECT F.Priority,
       PriorityName = CASE F.Priority WHEN 1 THEN 'High' WHEN 2 THEN 'Medium' ELSE 'Low' END,
       F.Finding,
       Findings = COUNT(*),
       Instances = COUNT(DISTINCT F.InstanceID),
       Databases = COUNT(DISTINCT F.DatabaseID),
       SizeMB = SUM(F.SizeMB),
       K.Description
FROM #FFinding F
JOIN #FKind K ON K.Finding = F.Finding
WHERE (F.Finding = @Finding OR @Finding IS NULL)
AND (F.Priority = @Priority OR @Priority IS NULL)
GROUP BY F.Priority, F.Finding, K.Description, K.SortOrder
ORDER BY F.Priority, K.SortOrder;

SELECT TOP (@Top)
       F.InstanceID,
       F.DatabaseID,
       F.object_id,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       F.Priority,
       PriorityName = CASE F.Priority WHEN 1 THEN 'High' WHEN 2 THEN 'Medium' ELSE 'Low' END,
       F.Finding,
       F.TableName,
       F.IndexName,
       F.Detail,
       F.SizeMB,
       F.Rows,
       F.Reads,
       F.Writes,
       F.WritesPerDay,
       F.EstimatedBenefit,
       F.Advice,
       F.Script
FROM #FFinding F
JOIN dbo.Instances Inst ON Inst.InstanceID = F.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = F.DatabaseID
JOIN #FKind K ON K.Finding = F.Finding
WHERE (F.Finding = @Finding OR @Finding IS NULL)
AND (F.Priority = @Priority OR @Priority IS NULL)
ORDER BY F.Priority, K.SortOrder, F.Rank DESC, Inst.InstanceDisplayName, D.name, F.TableName, F.IndexName;
