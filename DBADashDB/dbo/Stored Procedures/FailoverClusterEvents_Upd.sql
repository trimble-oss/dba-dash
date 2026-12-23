CREATE PROC dbo.FailoverClusterEvents_Upd(
	@FailoverClusterEvents dbo.FailoverClusterEvents READONLY,
	@InstanceID INT,
	@Reference VARCHAR(30) = NULL, /* Set for a collection with its own collection date */
	@SnapshotDate DATETIME2(2) = NULL
)
AS
/*
	Events from the diagnostics log of a failover cluster instance, or the System log of its nodes.  They're read a few times after SQL Server starts, so events
	already held are ignored.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

INSERT INTO dbo.FailoverClusterEvents(
	InstanceID,
	EventTime,
	EventHash,
	EventName,
	NodeName,
	Component,
	State,
	Message,
	EventID
)
SELECT	@InstanceID,
		E.EventTime,
		E.EventHash,
		E.EventName,
		E.NodeName,
		E.Component,
		E.State,
		E.Message,
		E.EventID
FROM @FailoverClusterEvents E
WHERE NOT EXISTS(	SELECT 1
					FROM dbo.FailoverClusterEvents X WITH(UPDLOCK,HOLDLOCK)
					WHERE X.InstanceID = @InstanceID
					AND X.EventTime = E.EventTime
					AND X.EventHash = E.EventHash
					)

IF @Reference IS NOT NULL
BEGIN
	EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
								@Reference = @Reference,
								@SnapshotDate = @SnapshotDate
END
