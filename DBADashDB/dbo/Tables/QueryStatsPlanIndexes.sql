/*
    The indexes each query stats plan reads: a row per statement, plan shape and index, at the grain of
    dbo.QueryStatsPlans - and how the plan reads it, and whether the query forces it.

    ForcedIndex is an INDEX hint naming the index (or FORCESEEK naming it): the query fails, rather than choosing
    another plan, once the index is gone.  ForceSeek is FORCESEEK, which fails where no other index can be sought.
    A lookup takes neither: the plan marks the lookup a forced seek serves as forced too, though the hint names the
    other index.  See PlanAnalysis in the collector.

    Only the indexes whose database DBA Dash knows, as for dbo.QueryStatsPlanMissingIndexes.  None on temp tables or
    table variables, no heaps, and only the indexes a plan reads - not those it only writes to.

    Clustered the way it is read: from an index to the plans that read it - one range per index, inside its
    instance's range.  The other way in, from a plan, is the nonclustered index, used to replace a plan's indexes
    and to purge a statement's.

    Removed with its plan: dbo.PurgeQueryStatements and dbo.QueryStats_Del delete these rows first, as they do the
    plans.  Replaced as a whole when the plan is replaced - see dbo.QueryStatsPlans_Upd.
*/
CREATE TABLE dbo.QueryStatsPlanIndexes (
    InstanceID INT NOT NULL,
    PlanIndexID INT NOT NULL,
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    IsSeek BIT NOT NULL,
    IsScan BIT NOT NULL,
    IsLookup BIT NOT NULL,
    ForcedIndex BIT NOT NULL,
    ForceSeek BIT NOT NULL,
    ForceScan BIT NOT NULL,
    CONSTRAINT PK_QueryStatsPlanIndexes PRIMARY KEY CLUSTERED (InstanceID ASC, PlanIndexID ASC, StatementID ASC, query_plan_hash ASC),
    CONSTRAINT FK_QueryStatsPlanIndexes_PlanIndexes FOREIGN KEY (InstanceID, PlanIndexID) REFERENCES dbo.PlanIndexes (InstanceID, PlanIndexID)
);
GO
/* A plan's indexes.  The clustered key comes with it, so it answers which indexes without a lookup. */
CREATE UNIQUE NONCLUSTERED INDEX IX_QueryStatsPlanIndexes_StatementID_query_plan_hash
ON dbo.QueryStatsPlanIndexes (StatementID, query_plan_hash, PlanIndexID);
