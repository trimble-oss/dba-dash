CREATE PROC dbo.IndexDefinitions_Upd (
    @IndexDefinitionDatabases dbo.IndexDefinitionDatabases READONLY,
    @IndexDefinitions dbo.IndexDefinitions READONLY,
    @IndexDefinitionColumns dbo.IndexDefinitionColumns READONLY,
    @InstanceID INT,
    @SnapshotDate DATETIME2(2)
)
AS
/*
    Imports the IndexDefinitions collection: how each database visited went, and the indexes and columns of the databases
    whose definitions were sent.

    The collector sends a database's definitions when their hash differs from what it last sent, and once a day anyway.
    Here they are compared with the hash stored for the database (dbo.IndexDefinitionDatabases): different, and the
    database's indexes and columns are rewritten; the same - sent again after a day - and only the sizes are updated.  A
    database that wasn't sent - unchanged, skipped, failed - keeps what it has.

    A database dbo.Databases doesn't have yet - created since the Databases collection last ran - is left out until it does.
    A database's visit older than the one stored is ignored.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

DECLARE @Ref VARCHAR(30) = 'IndexDefinitions'

CREATE TABLE #DB (
    DatabaseID INT NOT NULL PRIMARY KEY,
    name NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    Status TINYINT NOT NULL,
    StatusMessage NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexCount INT NULL,
    DefinitionHash BINARY(32) NULL,
    DurationMs INT NULL,
    StoredHash BINARY(32) NULL,
    StoredSnapshotDate DATETIME2(2) NULL,
    StoredCollectedDate DATETIME2(2) NULL,
    IsStored BIT NOT NULL DEFAULT (0),
    /* Collected, and different from what is stored: rewritten */
    IsChanged BIT NOT NULL DEFAULT (0)
);

INSERT INTO #DB (DatabaseID, name, Status, StatusMessage, IndexCount, DefinitionHash, DurationMs)
SELECT D.DatabaseID,
       S.database_name,
       S.status,
       S.status_message,
       S.index_count,
       S.definition_hash,
       S.duration_ms
FROM @IndexDefinitionDatabases S
JOIN dbo.Databases D ON D.InstanceID = @InstanceID AND D.name = S.database_name AND D.IsActive = 1;

BEGIN TRAN

/*  What is stored for them, locked until this is: two imports for the instance at once - a scheduled collection and one
    triggered from the GUI - would otherwise both rewrite a database */
UPDATE DB
    SET DB.StoredHash = S.DefinitionHash,
        DB.StoredSnapshotDate = S.SnapshotDate,
        DB.StoredCollectedDate = S.CollectedDate,
        DB.IsStored = 1
FROM #DB DB
JOIN dbo.IndexDefinitionDatabases S WITH (UPDLOCK, HOLDLOCK, FORCESEEK) ON S.InstanceID = @InstanceID AND S.DatabaseID = DB.DatabaseID;

/* Already imported, or a newer visit has been */
DELETE #DB
WHERE StoredSnapshotDate >= @SnapshotDate;

UPDATE #DB
    SET IsChanged = 1
WHERE Status = 0
AND (StoredHash IS NULL OR DefinitionHash IS NULL OR StoredHash <> DefinitionHash);

/*  An index created in place of one dropped can take its id.  The usage stored for the id is then the old index's:
    removed, so the new one doesn't take on its reads.  The next IndexUsage collection to send the new index takes its
    counters whole - they count from when it was created - whether its usage was imported before this or after.  One
    is new in place of another when the id:
      - is stored with another name or type, or
      - isn't stored, and the database's definitions were current before its usage was first collected: the index then
        wasn't there, so that usage was of one since dropped (kept by dbo.IndexUsage_Del for its retention).
    Before the definitions are changed below: dbo.IndexUsage_Del reads them while removing usage. */
DELETE U
FROM #DB DB
JOIN @IndexDefinitions N ON N.database_name = DB.name
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = @InstanceID AND U.DatabaseID = DB.DatabaseID AND U.object_id = N.object_id AND U.index_id = N.index_id
LEFT JOIN dbo.IndexDefinitions I WITH (FORCESEEK) ON I.InstanceID = @InstanceID AND I.DatabaseID = DB.DatabaseID AND I.object_id = N.object_id AND I.index_id = N.index_id
WHERE DB.IsChanged = 1
AND (   (I.InstanceID IS NOT NULL AND NOT EXISTS (SELECT I.IndexName, I.type INTERSECT SELECT N.index_name, N.type))
     OR (I.InstanceID IS NULL AND U.FirstCollected < DB.StoredCollectedDate));

/* The state of each database - first, as the indexes refer to it */
UPDATE S
    SET S.Status = DB.Status,
        S.StatusMessage = DB.StatusMessage,
        S.IndexCount = ISNULL(DB.IndexCount, S.IndexCount),
        S.DurationMs = DB.DurationMs,
        S.SnapshotDate = @SnapshotDate,
        S.DefinitionHash = CASE WHEN DB.Status = 0 THEN DB.DefinitionHash ELSE S.DefinitionHash END,
        /*  Current as of this visit when sent, or found unchanged from what is stored.  Unchanged from what the collector
            last sent but not from what is stored - the repository restored, say - isn't, until they are sent again. */
        S.CollectedDate = CASE WHEN DB.Status = 0 OR (DB.Status = 1 AND DB.DefinitionHash = S.DefinitionHash) THEN @SnapshotDate ELSE S.CollectedDate END,
        S.ChangedDate = CASE WHEN DB.IsChanged = 1 THEN @SnapshotDate ELSE S.ChangedDate END
FROM dbo.IndexDefinitionDatabases S WITH (FORCESEEK)
JOIN #DB DB ON S.InstanceID = @InstanceID AND S.DatabaseID = DB.DatabaseID;

INSERT INTO dbo.IndexDefinitionDatabases (InstanceID, DatabaseID, Status, StatusMessage, IndexCount, DefinitionHash, DurationMs, SnapshotDate,
                                          CollectedDate, ChangedDate)
SELECT @InstanceID,
       DB.DatabaseID,
       DB.Status,
       DB.StatusMessage,
       DB.IndexCount,
       CASE WHEN DB.Status = 0 THEN DB.DefinitionHash END,
       DB.DurationMs,
       @SnapshotDate,
       CASE WHEN DB.Status = 0 THEN @SnapshotDate END,
       CASE WHEN DB.Status = 0 THEN @SnapshotDate END
FROM #DB DB
WHERE DB.IsStored = 0;

/*  The indexes and columns sent, for the databases that were collected - keyed, so the column lists below are worked
    out a seek at a time rather than a scan of the columns for each index */
CREATE TABLE #Ix (
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    IsChanged BIT NOT NULL,
    schema_name NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    object_name NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    object_type CHAR(2) COLLATE DATABASE_DEFAULT NOT NULL,
    index_name NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    type TINYINT NOT NULL,
    is_unique BIT NOT NULL,
    is_primary_key BIT NOT NULL,
    is_unique_constraint BIT NOT NULL,
    is_disabled BIT NOT NULL,
    is_hypothetical BIT NOT NULL,
    is_memory_optimized BIT NOT NULL,
    has_filter BIT NOT NULL,
    filter_definition NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    fill_factor TINYINT NULL,
    is_padded BIT NULL,
    allow_row_locks BIT NULL,
    allow_page_locks BIT NULL,
    ignore_dup_key BIT NULL,
    data_compression NVARCHAR(60) COLLATE DATABASE_DEFAULT NULL,
    partition_count INT NULL,
    row_count BIGINT NULL,
    used_pages BIGINT NULL,
    reserved_pages BIGINT NULL,
    KeyColumns NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IncludedColumns NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    KeyColumnCount SMALLINT NOT NULL DEFAULT (0),
    LeadingKeyColumn NVARCHAR(258) COLLATE DATABASE_DEFAULT NULL,
    PRIMARY KEY (DatabaseID, object_id, index_id)
);

INSERT INTO #Ix (DatabaseID, object_id, index_id, IsChanged, schema_name, object_name, object_type, index_name, type, is_unique, is_primary_key,
                 is_unique_constraint, is_disabled, is_hypothetical, is_memory_optimized, has_filter, filter_definition, fill_factor, is_padded,
                 allow_row_locks, allow_page_locks, ignore_dup_key, data_compression, partition_count, row_count, used_pages, reserved_pages)
SELECT DB.DatabaseID,
       I.object_id,
       I.index_id,
       DB.IsChanged,
       I.schema_name,
       I.object_name,
       I.object_type,
       I.index_name,
       I.type,
       ISNULL(I.is_unique, 0),
       ISNULL(I.is_primary_key, 0),
       ISNULL(I.is_unique_constraint, 0),
       ISNULL(I.is_disabled, 0),
       ISNULL(I.is_hypothetical, 0),
       ISNULL(I.is_memory_optimized, 0),
       ISNULL(I.has_filter, 0),
       I.filter_definition,
       I.fill_factor,
       I.is_padded,
       I.allow_row_locks,
       I.allow_page_locks,
       I.ignore_dup_key,
       I.data_compression,
       I.partition_count,
       I.row_count,
       I.used_pages,
       I.reserved_pages
FROM @IndexDefinitions I
JOIN #DB DB ON DB.name = I.database_name
WHERE DB.Status = 0;

CREATE TABLE #Col (
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    index_column_id INT NOT NULL,
    key_ordinal TINYINT NOT NULL,
    is_descending_key BIT NOT NULL,
    is_included_column BIT NOT NULL,
    column_name NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    type_name NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    max_length SMALLINT NULL,
    precision TINYINT NULL,
    scale TINYINT NULL,
    is_nullable BIT NULL,
    is_computed BIT NULL,
    PRIMARY KEY (DatabaseID, object_id, index_id, index_column_id)
);

/* Only for the databases that changed - the others' columns are already stored */
INSERT INTO #Col (DatabaseID, object_id, index_id, index_column_id, key_ordinal, is_descending_key, is_included_column, column_name, type_name,
                  max_length, precision, scale, is_nullable, is_computed)
SELECT DB.DatabaseID,
       C.object_id,
       C.index_id,
       C.index_column_id,
       C.key_ordinal,
       ISNULL(C.is_descending_key, 0),
       ISNULL(C.is_included_column, 0),
       C.column_name,
       C.type_name,
       C.max_length,
       C.precision,
       C.scale,
       C.is_nullable,
       C.is_computed
FROM @IndexDefinitionColumns C
JOIN #DB DB ON DB.name = C.database_name
WHERE DB.IsChanged = 1
/* An index the indexes table has - a column sent without one would fail the foreign key */
AND EXISTS (SELECT 1
            FROM #Ix I
            WHERE I.DatabaseID = DB.DatabaseID
            AND I.object_id = C.object_id
            AND I.index_id = C.index_id);

/*  Not STRING_AGG, which the repository's oldest supported version lacks.  Key columns in key order; included columns by
    name, so the same set is the same list. */
UPDATE I
    SET I.KeyColumns = K.KeyColumns,
        I.IncludedColumns = Inc.IncludedColumns,
        I.KeyColumnCount = KC.KeyColumnCount,
        I.LeadingKeyColumn = L.LeadingKeyColumn
FROM #Ix I
OUTER APPLY (SELECT KeyColumns = STUFF((SELECT N', ' + QUOTENAME(C.column_name) + CASE WHEN C.is_descending_key = 1 THEN N' DESC' ELSE N'' END
                                        FROM #Col C
                                        WHERE C.DatabaseID = I.DatabaseID
                                        AND C.object_id = I.object_id
                                        AND C.index_id = I.index_id
                                        AND C.key_ordinal > 0
                                        ORDER BY C.key_ordinal
                                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'')) K
OUTER APPLY (SELECT IncludedColumns = STUFF((SELECT N', ' + QUOTENAME(C.column_name)
                                             FROM #Col C
                                             WHERE C.DatabaseID = I.DatabaseID
                                             AND C.object_id = I.object_id
                                             AND C.index_id = I.index_id
                                             AND C.is_included_column = 1
                                             ORDER BY C.column_name
                                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'')) Inc
OUTER APPLY (SELECT KeyColumnCount = COUNT(*)
             FROM #Col C
             WHERE C.DatabaseID = I.DatabaseID
             AND C.object_id = I.object_id
             AND C.index_id = I.index_id
             AND C.key_ordinal > 0) KC
OUTER APPLY (SELECT TOP (1) LeadingKeyColumn = QUOTENAME(C.column_name)
             FROM #Col C
             WHERE C.DatabaseID = I.DatabaseID
             AND C.object_id = I.object_id
             AND C.index_id = I.index_id
             AND C.key_ordinal = 1) L
WHERE I.IsChanged = 1;

/*  The databases that changed: columns replaced; indexes no longer there removed, the rest updated, new ones added */
DELETE C
FROM dbo.IndexDefinitionColumns C WITH (FORCESEEK)
JOIN #DB DB ON C.InstanceID = @InstanceID AND C.DatabaseID = DB.DatabaseID
WHERE DB.IsChanged = 1;

DELETE I
FROM dbo.IndexDefinitions I WITH (FORCESEEK)
JOIN #DB DB ON I.InstanceID = @InstanceID AND I.DatabaseID = DB.DatabaseID
WHERE DB.IsChanged = 1
AND NOT EXISTS (SELECT 1
                FROM #Ix N
                WHERE N.DatabaseID = I.DatabaseID
                AND N.object_id = I.object_id
                AND N.index_id = I.index_id);

UPDATE I
    SET I.SchemaName = N.schema_name,
        I.ObjectName = N.object_name,
        I.ObjectType = N.object_type,
        I.IndexName = N.index_name,
        I.type = N.type,
        I.is_unique = N.is_unique,
        I.is_primary_key = N.is_primary_key,
        I.is_unique_constraint = N.is_unique_constraint,
        I.is_disabled = N.is_disabled,
        I.is_hypothetical = N.is_hypothetical,
        I.is_memory_optimized = N.is_memory_optimized,
        I.has_filter = N.has_filter,
        I.filter_definition = N.filter_definition,
        I.fill_factor = N.fill_factor,
        I.is_padded = N.is_padded,
        I.allow_row_locks = N.allow_row_locks,
        I.allow_page_locks = N.allow_page_locks,
        I.ignore_dup_key = N.ignore_dup_key,
        I.data_compression = N.data_compression,
        I.partition_count = N.partition_count,
        I.row_count = N.row_count,
        I.used_pages = N.used_pages,
        I.reserved_pages = N.reserved_pages,
        I.KeyColumns = N.KeyColumns,
        I.IncludedColumns = N.IncludedColumns,
        I.KeyColumnCount = N.KeyColumnCount,
        I.LeadingKeyColumn = N.LeadingKeyColumn,
        /* The same id with another name or type is another index */
        I.FirstSeen = CASE WHEN EXISTS (SELECT I.IndexName, I.type INTERSECT SELECT N.index_name, N.type) THEN I.FirstSeen ELSE @SnapshotDate END,
        I.SnapshotDate = @SnapshotDate
FROM dbo.IndexDefinitions I WITH (FORCESEEK)
JOIN #Ix N ON I.InstanceID = @InstanceID AND I.DatabaseID = N.DatabaseID AND I.object_id = N.object_id AND I.index_id = N.index_id
WHERE N.IsChanged = 1;

INSERT INTO dbo.IndexDefinitions (InstanceID, DatabaseID, object_id, index_id, SchemaName, ObjectName, ObjectType, IndexName, type, is_unique,
                                  is_primary_key, is_unique_constraint, is_disabled, is_hypothetical, is_memory_optimized, has_filter,
                                  filter_definition, fill_factor, is_padded, allow_row_locks, allow_page_locks, ignore_dup_key, data_compression,
                                  partition_count, row_count, used_pages, reserved_pages, KeyColumns, IncludedColumns, KeyColumnCount,
                                  LeadingKeyColumn, FirstSeen, SnapshotDate)
SELECT @InstanceID,
       N.DatabaseID,
       N.object_id,
       N.index_id,
       N.schema_name,
       N.object_name,
       N.object_type,
       N.index_name,
       N.type,
       N.is_unique,
       N.is_primary_key,
       N.is_unique_constraint,
       N.is_disabled,
       N.is_hypothetical,
       N.is_memory_optimized,
       N.has_filter,
       N.filter_definition,
       N.fill_factor,
       N.is_padded,
       N.allow_row_locks,
       N.allow_page_locks,
       N.ignore_dup_key,
       N.data_compression,
       N.partition_count,
       N.row_count,
       N.used_pages,
       N.reserved_pages,
       N.KeyColumns,
       N.IncludedColumns,
       N.KeyColumnCount,
       N.LeadingKeyColumn,
       @SnapshotDate,
       @SnapshotDate
FROM #Ix N
WHERE N.IsChanged = 1
AND NOT EXISTS (SELECT 1
                FROM dbo.IndexDefinitions I WITH (FORCESEEK)
                WHERE I.InstanceID = @InstanceID
                AND I.DatabaseID = N.DatabaseID
                AND I.object_id = N.object_id
                AND I.index_id = N.index_id);

INSERT INTO dbo.IndexDefinitionColumns (InstanceID, DatabaseID, object_id, index_id, index_column_id, key_ordinal, is_descending_key,
                                        is_included_column, ColumnName, TypeName, max_length, precision, scale, is_nullable, is_computed)
SELECT @InstanceID,
       C.DatabaseID,
       C.object_id,
       C.index_id,
       C.index_column_id,
       C.key_ordinal,
       C.is_descending_key,
       C.is_included_column,
       C.column_name,
       C.type_name,
       C.max_length,
       C.precision,
       C.scale,
       C.is_nullable,
       C.is_computed
FROM #Col C;

/*  Sent again unchanged, after a day: only the sizes.  Rows only where they changed. */
UPDATE I
    SET I.row_count = N.row_count,
        I.used_pages = N.used_pages,
        I.reserved_pages = N.reserved_pages,
        I.partition_count = N.partition_count,
        I.SnapshotDate = @SnapshotDate
FROM dbo.IndexDefinitions I WITH (FORCESEEK)
JOIN #Ix N ON I.InstanceID = @InstanceID AND I.DatabaseID = N.DatabaseID AND I.object_id = N.object_id AND I.index_id = N.index_id
WHERE N.IsChanged = 0
AND NOT EXISTS (SELECT I.row_count, I.used_pages, I.reserved_pages, I.partition_count
                INTERSECT
                SELECT N.row_count, N.used_pages, N.reserved_pages, N.partition_count);

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
                             @Reference = @Ref,
                             @SnapshotDate = @SnapshotDate

COMMIT
