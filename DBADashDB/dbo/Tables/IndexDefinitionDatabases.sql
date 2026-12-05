/*
    The IndexDefinitions collection's state for each database it visits: how its last visit went, and the hash of the
    definitions stored for it in dbo.IndexDefinitions - the collector only sends a database's definitions when they
    change, and the import only rewrites them then.

    Status: 0 collected, 1 unchanged since last sent, 2 skipped - too many indexes, 3 error (StatusMessage says what).
    SnapshotDate: the last visit.  CollectedDate: when the definitions stored were last known to be current - a visit that
    found them unchanged counts.  ChangedDate: when they last changed.  A database that stops being visited - excluded,
    dropped, the collection disabled - keeps its definitions for the dbo.DataRetention days of this table, then they are
    removed (dbo.IndexDefinitions_Del).  Times are UTC.
*/
CREATE TABLE dbo.IndexDefinitionDatabases (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    Status TINYINT NOT NULL,
    StatusMessage NVARCHAR(MAX) NULL,
    IndexCount INT NULL,
    DefinitionHash BINARY(32) NULL,
    DurationMs INT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    CollectedDate DATETIME2(2) NULL,
    ChangedDate DATETIME2(2) NULL,
    CONSTRAINT PK_IndexDefinitionDatabases PRIMARY KEY CLUSTERED (InstanceID, DatabaseID),
    CONSTRAINT FK_IndexDefinitionDatabases_Databases FOREIGN KEY (DatabaseID) REFERENCES dbo.Databases (DatabaseID)
);
