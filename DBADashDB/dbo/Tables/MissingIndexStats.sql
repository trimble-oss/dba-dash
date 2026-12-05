/*
    The latest statistics of each missing index suggestion the MissingIndexes collection has read from the DMVs, one row
    per suggestion (dbo.MissingIndexes - shared with the suggestions read from query stats plans).

    The DMV's figures are cumulative since the instance started, or since the suggestion was last reset: an index
    created or dropped on the table clears its suggestions, which come back with a new index_handle.  So these are the
    previous collection's figures as they were read, to diff the next one against - see dbo.MissingIndexStats_Upd - and
    what the report shows as "since the instance started".  What was wanted in a window is dbo.MissingIndexStatsDaily.

    IsCurrent: in the latest collection.  A suggestion that is no longer is kept, with when it was last seen, until its
    daily history ages out - see dbo.MissingIndexStats_Del.  LastUsed is the latest seek or scan ever read, so it outlives
    a restart.  LastActivityDate is the latest day it has a dbo.MissingIndexStatsDaily row for, NULL if it has none: the
    days age out oldest first, so when that day's row is gone they all are - checked with one seek rather than a scan of
    the history.  Times are UTC.
*/
CREATE TABLE dbo.MissingIndexStats (
    InstanceID INT NOT NULL,
    MissingIndexID INT NOT NULL,
    index_handle INT NOT NULL,
    sqlserver_start_time DATETIME NULL,
    unique_compiles BIGINT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    avg_total_user_cost FLOAT NOT NULL,
    avg_user_impact FLOAT NOT NULL,
    last_user_seek DATETIME2(3) NULL,
    last_user_scan DATETIME2(3) NULL,
    IsCurrent BIT NOT NULL,
    FirstCollected DATETIME2(2) NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    LastUsed DATETIME2(3) NULL,
    LastActivityDate DATETIME2(2) NULL,
    CONSTRAINT PK_MissingIndexStats PRIMARY KEY CLUSTERED (InstanceID, MissingIndexID),
    CONSTRAINT FK_MissingIndexStats_MissingIndexes FOREIGN KEY (InstanceID, MissingIndexID) REFERENCES dbo.MissingIndexes (InstanceID, MissingIndexID)
);
