/*
    The IndexUsage collection's state for each database it collects: what its counters are counting from, and since when
    its usage is known without a break.

    sys.dm_db_index_usage_stats counts from when the instance started or the database came online, so the counters start
    again on a restart (sqlserver_start_time changes) or when the database is restored or created again (create_date
    changes) - each a new Epoch.  An index's row in dbo.IndexUsageStats is diffed only against counters of the same epoch.

    TrackedSince: usage is known from here to SnapshotDate, so an index with no reads in dbo.IndexUsageStats wasn't read in
    that time.  The start of the counters when the database was first collected - or, if only its changed rows were sent
    then, the time they were changed since.  Moved on when the counters started again more than two days after the
    previous collection: the use in between was lost.  sqlserver_start_time and create_date are as the instance gives them,
    for comparing; the other times are UTC.  A database no longer collected is removed with its usage after the
    dbo.DataRetention days of this table (dbo.IndexUsage_Del).
*/
CREATE TABLE dbo.IndexUsageDatabases (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    sqlserver_start_time DATETIME NULL,
    create_date DATETIME NULL,
    Epoch INT NOT NULL,
    TrackedSince DATETIME2(2) NOT NULL,
    FirstCollected DATETIME2(2) NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    CONSTRAINT PK_IndexUsageDatabases PRIMARY KEY CLUSTERED (InstanceID, DatabaseID),
    CONSTRAINT FK_IndexUsageDatabases_Databases FOREIGN KEY (DatabaseID) REFERENCES dbo.Databases (DatabaseID)
);
