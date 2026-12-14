CREATE PROC dbo.TableIndexes_Get (
    @InstanceID INT,
    @DatabaseID INT,
    @object_id INT
)
AS
/*
    The indexes of one table - the heap too - with their sizes, from the IndexDefinitions collection, and how each has
    been used, from the IndexUsage collection where it is enabled: added up across restarts and the database's
    availability group replicas, as dbo.UnusedIndexes_Get does.  Sizes are as last collected; times are UTC.

    And the queries whose plans read each index, from the plans the Query Stats collection captured - see
    dbo.IndexPlanUse: those on this instance, to drill down to, and those on any replica that name it in a hint.
*/
SET NOCOUNT ON

/* The database, and its other availability group replicas, whose usage counts */
CREATE TABLE #Member (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL PRIMARY KEY
);

DECLARE @GroupDatabaseID UNIQUEIDENTIFIER;

SELECT TOP (1) @GroupDatabaseID = HA.group_database_id
FROM dbo.DatabasesHADR HA
WHERE HA.DatabaseID = @DatabaseID
ORDER BY HA.is_local DESC;

INSERT INTO #Member (InstanceID, DatabaseID)
SELECT @InstanceID, @DatabaseID
WHERE @InstanceID IS NOT NULL AND @DatabaseID IS NOT NULL
UNION
SELECT MD.InstanceID, MD.DatabaseID
FROM dbo.DatabasesHADR HA
JOIN dbo.Databases MD ON MD.DatabaseID = HA.DatabaseID
WHERE HA.group_database_id = @GroupDatabaseID
AND MD.IsActive = 1;

DECLARE @Replicas INT,
        @ReplicasCollected INT,
        @UsageSince DATETIME2(2),
        @UsageCollected DATETIME2(2);

SELECT @Replicas = COUNT(*),
       @ReplicasCollected = COUNT(UD.DatabaseID),
       @UsageSince = MAX(UD.TrackedSince),
       @UsageCollected = MIN(UD.SnapshotDate)
FROM #Member M
LEFT JOIN dbo.IndexUsageDatabases UD ON UD.InstanceID = M.InstanceID AND UD.DatabaseID = M.DatabaseID;

/*  The availability group's replicas, from the replica ids the monitored replicas report: a replica that isn't
    monitored is known only from the primary's rows, which carry the primary's DatabaseID, so it isn't a member above.
    As dbo.UnusedIndexes_Get counts them. */
SELECT @Replicas = CASE WHEN COUNT(DISTINCT HA.replica_id) > @Replicas THEN COUNT(DISTINCT HA.replica_id) ELSE @Replicas END
FROM dbo.DatabasesHADR HA
JOIN dbo.Databases HD ON HD.DatabaseID = HA.DatabaseID
WHERE HA.group_database_id = @GroupDatabaseID
AND HD.IsActive = 1
AND HA.replica_id <> '00000000-0000-0000-0000-000000000000';

CREATE TABLE #Usage (
    index_id INT NOT NULL PRIMARY KEY,
    Seeks BIGINT NOT NULL,
    Scans BIGINT NOT NULL,
    Lookups BIGINT NOT NULL,
    Updates BIGINT NOT NULL,
    LastRead DATETIME2(3) NULL,
    LastWrite DATETIME2(3) NULL
);

INSERT INTO #Usage (index_id, Seeks, Scans, Lookups, Updates, LastRead, LastWrite)
SELECT U.index_id,
       SUM(U.TotalSeeks),
       SUM(U.TotalScans),
       SUM(U.TotalLookups),
       SUM(U.TotalUpdates),
       MAX(U.LastRead),
       MAX(U.LastWrite)
FROM #Member M
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = M.InstanceID AND U.DatabaseID = M.DatabaseID AND U.object_id = @object_id
GROUP BY U.index_id;

SELECT I.InstanceID,
       I.DatabaseID,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = I.SchemaName + N'.' + I.ObjectName,
       IndexName = ISNULL(I.IndexName, N'(heap)'),
       IndexType = CASE I.type WHEN 0 THEN 'Heap'
                               WHEN 1 THEN 'Clustered'
                               WHEN 2 THEN 'Nonclustered'
                               WHEN 3 THEN 'XML'
                               WHEN 4 THEN 'Spatial'
                               WHEN 5 THEN 'Clustered columnstore'
                               WHEN 6 THEN 'Nonclustered columnstore'
                               WHEN 7 THEN 'Nonclustered hash'
                               ELSE CAST(I.type AS VARCHAR(10)) END,
       IndexConstraint = CASE WHEN I.is_primary_key = 1 THEN 'Primary key'
                              WHEN I.is_unique_constraint = 1 THEN 'Unique constraint'
                              WHEN I.is_unique = 1 THEN 'Unique' END,
       IndexKeys = I.KeyColumns,
       IndexIncludes = I.IncludedColumns,
       IndexFilter = I.filter_definition,
       I.is_disabled AS IsDisabled,
       Compression = I.data_compression,
       Partitions = I.partition_count,
       [FillFactor] = NULLIF(I.fill_factor, 0),
       Rows = I.row_count,
       Reserved_KB = I.reserved_pages * 8,
       Used_KB = I.used_pages * 8,
       PctOfTable = I.used_pages * 1.0 / NULLIF(SUM(I.used_pages) OVER (), 0),
       /* Blank, not 0, where usage isn't known: the database's isn't collected, or a memory-optimized table's index, which
          sys.dm_db_index_usage_stats doesn't count */
       Reads = CASE WHEN @UsageSince IS NOT NULL AND I.is_memory_optimized = 0 THEN ISNULL(U.Seeks + U.Scans + U.Lookups, 0) END,
       Writes = CASE WHEN @UsageSince IS NOT NULL AND I.is_memory_optimized = 0 THEN ISNULL(U.Updates, 0) END,
       Seeks = CASE WHEN @UsageSince IS NOT NULL AND I.is_memory_optimized = 0 THEN ISNULL(U.Seeks, 0) END,
       Scans = CASE WHEN @UsageSince IS NOT NULL AND I.is_memory_optimized = 0 THEN ISNULL(U.Scans, 0) END,
       Lookups = CASE WHEN @UsageSince IS NOT NULL AND I.is_memory_optimized = 0 THEN ISNULL(U.Lookups, 0) END,
       U.LastRead,
       U.LastWrite,
       UsageTrackedSince = @UsageSince,
       Replicas = @Replicas,
       ReplicasCollected = @ReplicasCollected,
       /* Blank rather than 0 where none: the link would otherwise list every query */
       PlanQueries = NULLIF(PU.Queries, 0),
       PU.PlanIndexID,
       HintedQueries = NULLIF(PU.HintedQueries, 0),
       PU.LastHintedRun,
       I.FirstSeen,
       DefinitionsCollected = DD.CollectedDate,
       /* The names apart, for the table's script beside the grid: a name can hold a dot */
       I.SchemaName,
       I.ObjectName
FROM dbo.IndexDefinitions I
JOIN dbo.IndexDefinitionDatabases DD ON DD.InstanceID = I.InstanceID AND DD.DatabaseID = I.DatabaseID
JOIN dbo.Instances Inst ON Inst.InstanceID = I.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = I.DatabaseID
LEFT JOIN #Usage U ON U.index_id = I.index_id
/* A heap has no name for a plan to read it by */
OUTER APPLY (SELECT P.PlanIndexID, P.Queries, P.HintedQueries, P.LastHintedRun
             FROM dbo.IndexPlanUse(I.InstanceID, I.DatabaseID, I.SchemaName, I.ObjectName, I.IndexName) P
             WHERE I.IndexName IS NOT NULL) PU
WHERE I.InstanceID = @InstanceID
AND I.DatabaseID = @DatabaseID
AND I.object_id = @object_id
ORDER BY I.index_id;
