CREATE PROC dbo.OfflineInstancesReport_Get(
	@InstanceIDs dbo.IDs READONLY,
	@FromDate DATETIME2,
	@ToDate DATETIME2
)
AS
/* The Offline Instances tab: what's offline now, and the times instances were offline in the period, with failovers */
SET NOCOUNT ON

EXEC dbo.OfflineInstances_Get @InstanceIDs = @InstanceIDs

EXEC dbo.OfflineInstanceTimeline_Get	@FromDate = @FromDate,
										@ToDate = @ToDate,
										@InstanceIDs = @InstanceIDs
