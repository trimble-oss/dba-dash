/*
    The reads and writes of each index by UTC day: the difference between collections of the DMV's cumulative counters
    (dbo.IndexUsage_Upd), so a window's figures add up however many restarts it spans.  Only days with use have a row.
    Not written for a database's first collection, or one more than two days after the previous: the use could be from
    any time before.
*/
CREATE TABLE dbo.IndexUsageDaily (
    InstanceID INT NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    user_lookups BIGINT NOT NULL,
    user_updates BIGINT NOT NULL,
    CONSTRAINT PK_IndexUsageDaily PRIMARY KEY CLUSTERED (InstanceID, SnapshotDate, DatabaseID, object_id, index_id) WITH (DATA_COMPRESSION = PAGE) ON PS_IndexUsageDaily(SnapshotDate)
) ON PS_IndexUsageDaily(SnapshotDate);
