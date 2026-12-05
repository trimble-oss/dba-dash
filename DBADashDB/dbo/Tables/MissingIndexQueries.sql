/*
    The queries that wanted each missing index suggestion, by query hash and plan hash, as of the latest collection -
    from sys.dm_db_missing_index_group_stats_query, which SQL Server 2019 and later (and Azure) have.  Cumulative since
    the instance started, as the DMV gives them, and replaced for the instance by each collection.  The query hash is
    what links a suggestion to the Query Stats collection's statements, for queries whose plan was never captured.

    The top few queries for each suggestion by estimated benefit - see DBCollector.MissingIndexMaxQueriesPerIndex.
*/
CREATE TABLE dbo.MissingIndexQueries (
    InstanceID INT NOT NULL,
    MissingIndexID INT NOT NULL,
    query_hash BINARY(8) NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    avg_total_user_cost FLOAT NOT NULL,
    avg_user_impact FLOAT NOT NULL,
    last_user_seek DATETIME2(3) NULL,
    last_user_scan DATETIME2(3) NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    CONSTRAINT PK_MissingIndexQueries PRIMARY KEY CLUSTERED (InstanceID, MissingIndexID, query_hash, query_plan_hash),
    CONSTRAINT FK_MissingIndexQueries_MissingIndexes FOREIGN KEY (InstanceID, MissingIndexID) REFERENCES dbo.MissingIndexes (InstanceID, MissingIndexID)
);
