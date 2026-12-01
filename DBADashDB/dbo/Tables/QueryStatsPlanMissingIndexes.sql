/*
    The missing indexes in each query stats plan: a row per statement, plan shape and index it wanted, at the grain of
    dbo.QueryStatsPlans.  Impact is the optimizer's estimate of how much cheaper the statement would be with the index,
    as a percentage of its estimated cost - a ranking, not a promise, and only within the one statement.

    Only the suggestions whose database DBA Dash knows: one is stored by database, and a plan can name a database
    the instance has since dropped or renamed.  The plan's own count, dbo.QueryStatsPlans.MissingIndexCount, has them
    all.  None on temp tables or table variables - see PlanAnalysis in the collector.

    Clustered the way it is read: from a suggestion to the plans that wanted it, which is how the queries wanting an
    index on a table are found - one range per suggestion, inside its instance's range, as dbo.MissingIndexes is.
    The other way in, from a plan, is the nonclustered index: narrow, and only used to replace a plan's suggestions
    and to purge a statement's.

    Removed with its plan: dbo.PurgeQueryStatements and dbo.QueryStats_Del delete these rows first, as they do the
    plans.  Replaced as a whole when the plan is replaced - see dbo.QueryStatsPlans_Upd.
*/
CREATE TABLE dbo.QueryStatsPlanMissingIndexes (
    InstanceID INT NOT NULL,
    MissingIndexID INT NOT NULL,
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    Impact REAL NOT NULL,
    CONSTRAINT PK_QueryStatsPlanMissingIndexes PRIMARY KEY CLUSTERED (InstanceID ASC, MissingIndexID ASC, StatementID ASC, query_plan_hash ASC),
    CONSTRAINT FK_QueryStatsPlanMissingIndexes_MissingIndexes FOREIGN KEY (InstanceID, MissingIndexID) REFERENCES dbo.MissingIndexes (InstanceID, MissingIndexID)
);
GO
/* A plan's suggestions.  The clustered key comes with it, so it answers which suggestions without a lookup. */
CREATE UNIQUE NONCLUSTERED INDEX IX_QueryStatsPlanMissingIndexes_StatementID_query_plan_hash
ON dbo.QueryStatsPlanMissingIndexes (StatementID, query_plan_hash, MissingIndexID)
INCLUDE (Impact);
