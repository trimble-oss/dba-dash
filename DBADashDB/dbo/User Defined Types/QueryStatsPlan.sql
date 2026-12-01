/*
    Query stats plans to store, one per statement and plan shape, each with what the collector read from it - see
    dbo.QueryStatsPlans_Upd.  PlanAnalysis is NULL from an older service, which doesn't read plans.
*/
CREATE TYPE dbo.QueryStatsPlan AS TABLE (
    StatementID BIGINT NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    query_plan_compressed VARBINARY(MAX) NOT NULL,
    PlanAnalysis NVARCHAR(MAX) NULL,
    /* The snapshot of the collection that sent it, or when the grid fetched it */
    CaptureDate DATETIME2(3) NOT NULL,
    PRIMARY KEY (StatementID, query_plan_hash)
);
