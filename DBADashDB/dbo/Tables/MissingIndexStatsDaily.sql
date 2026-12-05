/*
    What each missing index suggestion was wanted for, by UTC day: the difference between collections of the DMV's
    cumulative figures (dbo.MissingIndexStats_Upd), so a window's figures add up however many restarts it spans.
    Only days with activity have a row.

    total_user_cost and total_user_impact are sums - the optimizer's estimated cost of the queries that wanted the index,
    and the impact % each was given - so they add across days and collections; divided by user_seeks + user_scans they
    are the averages the DMV gives.  estimated_benefit is each interval's cost weighted by its average impact: the
    estimated cost the index would have saved, the figure the suggestions are ranked by.
*/
CREATE TABLE dbo.MissingIndexStatsDaily (
    InstanceID INT NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    MissingIndexID INT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    total_user_cost FLOAT NOT NULL,
    total_user_impact FLOAT NOT NULL,
    estimated_benefit FLOAT NOT NULL,
    CONSTRAINT PK_MissingIndexStatsDaily PRIMARY KEY CLUSTERED (InstanceID, SnapshotDate, MissingIndexID) WITH (DATA_COMPRESSION = PAGE) ON PS_MissingIndexStatsDaily(SnapshotDate),
    CONSTRAINT FK_MissingIndexStatsDaily_MissingIndexes FOREIGN KEY (InstanceID, MissingIndexID) REFERENCES dbo.MissingIndexes (InstanceID, MissingIndexID)
) ON PS_MissingIndexStatsDaily(SnapshotDate);
