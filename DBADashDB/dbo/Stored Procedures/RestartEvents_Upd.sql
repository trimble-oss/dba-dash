CREATE PROC dbo.RestartEvents_Upd(
	@RestartEvents dbo.RestartEvents READONLY,
	@InstanceID INT,
	@SnapshotDate DATETIME2(2)
)
AS
/*
	Events around the last start of SQL Server.  The event logs can be read more than once for a start, and go back past the start before, so events already held
	are ignored.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

INSERT INTO dbo.RestartEvents(
	InstanceID,
	EventTime,
	EventHash,
	EventName,
	Component,
	EventID,
	State,
	Message
)
SELECT	@InstanceID,
		E.EventTime,
		E.EventHash,
		E.EventName,
		E.Component,
		E.EventID,
		E.State,
		E.Message
FROM @RestartEvents E
WHERE NOT EXISTS(	SELECT 1
					FROM dbo.RestartEvents X WITH(UPDLOCK,HOLDLOCK)
					WHERE X.InstanceID = @InstanceID
					AND X.EventTime = E.EventTime
					AND X.EventHash = E.EventHash
					)

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
							@Reference = 'RestartEvents',
							@SnapshotDate = @SnapshotDate
