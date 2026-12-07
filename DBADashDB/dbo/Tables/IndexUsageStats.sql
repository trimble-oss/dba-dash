/*
    The usage of each index the IndexUsage collection has seen, one row per index - current state.

    user_seeks, user_scans, user_lookups and user_updates are the DMV's cumulative counters as last read, in the database's
    Epoch (dbo.IndexUsageDatabases), to diff the next collection against - see dbo.IndexUsage_Upd.  The Total columns are
    the reads and writes since the database's TrackedSince, added up across restarts.  LastRead and LastWrite are the
    latest ever read, so they outlive a restart.  SnapshotDate: when the row was last sent - rows used since the previous
    collection are, and every row the DMV still has once a day, so a row not sent for days is an index the DMV no longer
    has: dropped, or its database gone.  Times are UTC.
*/
CREATE TABLE dbo.IndexUsageStats (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    Epoch INT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    user_lookups BIGINT NOT NULL,
    user_updates BIGINT NOT NULL,
    TotalSeeks BIGINT NOT NULL,
    TotalScans BIGINT NOT NULL,
    TotalLookups BIGINT NOT NULL,
    TotalUpdates BIGINT NOT NULL,
    LastRead DATETIME2(3) NULL,
    LastWrite DATETIME2(3) NULL,
    FirstCollected DATETIME2(2) NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    CONSTRAINT PK_IndexUsageStats PRIMARY KEY CLUSTERED (InstanceID, DatabaseID, object_id, index_id) WITH (DATA_COMPRESSION = PAGE),
    CONSTRAINT FK_IndexUsageStats_IndexUsageDatabases FOREIGN KEY (InstanceID, DatabaseID) REFERENCES dbo.IndexUsageDatabases (InstanceID, DatabaseID)
);
