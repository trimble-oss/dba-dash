/*
    The plans behind the query stats: one per statement and plan shape, which is the grain of dbo.QueryStats and
    dbo.QueryStats_60MIN, so a row of either - or of a report over them - finds its plan by its own key.

    A plan here is the cached plan of one plan cache entry: the one that did the most work under the plan shape in
    the interval it was fetched in.  Every entry under one query_plan_hash runs the same operators, so it stands for
    all of them, but its estimates and compiled parameter values are its own - and for an ad hoc shape so are its
    statement text and the literal values in it, which are one variant's among however many the shape ran with.
    It is the plan the optimizer compiled, without the figures of any execution.

    The collector fetches them after the statistics, capped per collection and heaviest first, and sends each plan
    shape's once a day rather than once per interval - see dbo.QueryStats_Upd.  One sent again is the same operators,
    so it replaces the stored plan only once that is a week old, or read by an older version - with its reading, so
    the two are always of the same compile - see dbo.QueryStatsPlans_Upd.  The grid can also fetch a missing one
    from the plan cache on demand, while the plan is still there - see dbo.QueryStatsPlan_Add.

    No foreign key to dbo.QueryStatements, as the fact tables have none: the purge removes a statement's plans along
    with it - see dbo.PurgeQueryStatements.
*/
CREATE TABLE dbo.QueryStatsPlans (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    /* The plan's XML as UTF-16, GZip compressed, as dbo.QueryPlans keeps it: CAST(DECOMPRESS(...) AS NVARCHAR(MAX)) reads it */
    query_plan_compressed VARBINARY(MAX) NOT NULL,
    /*  The snapshot of the collection that sent it, or when it was fetched on demand.  The reading below is of this
        plan, so it is also when the reading's estimates were made. */
    CaptureDate DATETIME2(3) NOT NULL,
    /*
        What the collector read from the plan - see PlanAnalysis in the collector and dbo.QueryStatsPlans_Upd.
        All NULL until it has been read: a plan stored by an older service, which doesn't read plans.  The collector
        sends a plan shape's plan once a day while it runs, so those are replaced by one with a reading then.
    */
    /* The reading's version.  A newer one replaces the plan and its reading. */
    AnalysisVersion TINYINT NULL,
    /* Indexes the optimizer wanted, other than on temp tables and table variables - see dbo.QueryStatsPlanMissingIndexes */
    MissingIndexCount SMALLINT NULL,
    MaxMissingIndexImpact REAL NULL,
    /* An implicit conversion that stopped an index seek */
    HasImplicitConvertSeek BIT NULL,
    HasKeyLookup BIT NULL,
    /* A scalar UDF the optimizer did not inline: run once per row */
    HasScalarUDF BIT NULL,
    HasMultiStatementTVF BIT NULL,
    HasTableVariable BIT NULL,
    HasNoJoinPredicate BIT NULL,
    HasColumnsWithNoStatistics BIT NULL,
    /* UsePlan on the plan, which the USE PLAN hint sets.  A plan guide is PlanGuideName, below. */
    IsForcedPlan BIT NULL,
    /* TimeOut or MemoryLimitExceeded: the optimizer stopped searching and used the best plan it had found */
    EarlyAbortReason VARCHAR(30) NULL,
    NonParallelPlanReason VARCHAR(100) NULL,
    PlanGuideName NVARCHAR(128) NULL,
    CompileCPUms INT NULL,
    CompileTimeMs INT NULL,
    CompileMemoryKB INT NULL,
    /* The optimizer's estimated cost: the figure compared with the cost threshold for parallelism */
    EstimatedCost FLOAT NULL,
    CEVersion SMALLINT NULL,
    CONSTRAINT PK_QueryStatsPlans PRIMARY KEY CLUSTERED (StatementID ASC, query_plan_hash ASC)
);
