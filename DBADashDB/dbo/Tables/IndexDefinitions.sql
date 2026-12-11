/*
    The indexes of each database the IndexDefinitions collection visits - heaps included (index_id 0) - as last collected.
    Current state only: rewritten for a database when its definitions change, its sizes updated when they are sent again
    unchanged.  See dbo.IndexDefinitionDatabases for when each database was collected.

    KeyColumns, IncludedColumns, KeyColumnCount and LeadingKeyColumn are worked out from dbo.IndexDefinitionColumns by the
    import, for comparing indexes without going back to the columns: key columns in key order, "[a], [b] DESC" - the
    missing index DMV's format - and included columns by name, so two indexes that include the same columns have the same
    list whatever order they were created with.

    is_memory_optimized: an index of a memory-optimized table.  sys.dm_db_index_usage_stats doesn't count their use, and
    they are dropped with ALTER TABLE ... DROP INDEX rather than DROP INDEX.

    FirstSeen: when the index was first collected - reset when an index with the same id has a different name or type,
    which is a different index (its usage is removed then too - see dbo.IndexDefinitions_Upd).  SnapshotDate: when the definition or sizes last changed - see
    dbo.IndexDefinitionDatabases.CollectedDate for when they were last known to be current.  Times are UTC.
*/
CREATE TABLE dbo.IndexDefinitions (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    SchemaName NVARCHAR(128) NOT NULL,
    ObjectName NVARCHAR(128) NOT NULL,
    ObjectType CHAR(2) NOT NULL,
    IndexName NVARCHAR(128) NULL,
    type TINYINT NOT NULL,
    is_unique BIT NOT NULL,
    is_primary_key BIT NOT NULL,
    is_unique_constraint BIT NOT NULL,
    is_disabled BIT NOT NULL,
    is_hypothetical BIT NOT NULL,
    has_filter BIT NOT NULL,
    filter_definition NVARCHAR(MAX) NULL,
    fill_factor TINYINT NULL,
    is_padded BIT NULL,
    allow_row_locks BIT NULL,
    allow_page_locks BIT NULL,
    ignore_dup_key BIT NULL,
    data_compression NVARCHAR(60) NULL,
    partition_count INT NULL,
    row_count BIGINT NULL,
    used_pages BIGINT NULL,
    reserved_pages BIGINT NULL,
    KeyColumns NVARCHAR(MAX) NULL,
    IncludedColumns NVARCHAR(MAX) NULL,
    KeyColumnCount SMALLINT NOT NULL,
    LeadingKeyColumn NVARCHAR(258) NULL,
    FirstSeen DATETIME2(2) NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    is_memory_optimized BIT NOT NULL CONSTRAINT DF_IndexDefinitions_is_memory_optimized DEFAULT(0),
    CONSTRAINT PK_IndexDefinitions PRIMARY KEY CLUSTERED (InstanceID, DatabaseID, object_id, index_id) WITH (DATA_COMPRESSION = PAGE),
    CONSTRAINT FK_IndexDefinitions_IndexDefinitionDatabases FOREIGN KEY (InstanceID, DatabaseID) REFERENCES dbo.IndexDefinitionDatabases (InstanceID, DatabaseID)
);
