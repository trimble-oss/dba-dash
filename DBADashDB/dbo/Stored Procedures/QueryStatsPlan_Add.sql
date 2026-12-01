/*
    Keep a plan the query stats grid fetched from the plan cache on demand, for a statement and plan shape the
    collection had not captured one for: past its cap, or with plan capture switched off.  Stored as the collection
    stores its own - see dbo.QueryStatsPlans_Upd - so it is there the next time it is wanted, whether or not it is
    still cached, and only for a statement that still exists.

    @PlanAnalysis is what the service read from the plan as it fetched it.  NULL from an older service, which doesn't
    read plans: the plan is kept without it where there is none, and takes one when a service that reads plans sends
    it again.
*/
CREATE PROC dbo.QueryStatsPlan_Add (
    @StatementID BIGINT,
    @query_plan_hash BINARY(8),
    @query_plan_compressed VARBINARY(MAX),
    @PlanAnalysis NVARCHAR(MAX) = NULL
)
AS
SET NOCOUNT ON

DECLARE @InstanceID INT

SELECT @InstanceID = InstanceID
FROM dbo.QueryStatements
WHERE StatementID = @StatementID

IF @InstanceID IS NULL
    RETURN;

DECLARE @Plans dbo.QueryStatsPlan

INSERT INTO @Plans (StatementID, query_plan_hash, query_plan_compressed, PlanAnalysis, CaptureDate)
VALUES (@StatementID, @query_plan_hash, @query_plan_compressed, @PlanAnalysis, SYSUTCDATETIME())

EXEC dbo.QueryStatsPlans_Upd @InstanceID = @InstanceID, @Plans = @Plans
