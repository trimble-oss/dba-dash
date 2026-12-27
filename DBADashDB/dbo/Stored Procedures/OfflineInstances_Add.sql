CREATE PROC dbo.OfflineInstances_Add(
	@OfflineInstances dbo.OfflineInstances READONLY,
	@CollectAgentID INT,
	@ImportAgentID INT,
	@SnapshotDate DATETIME2
)
AS
SET XACT_ABORT ON
INSERT INTO dbo.ErrorMessage(Message)
SELECT DISTINCT Message
FROM (
	SELECT LEFT(FirstMessage,500) AS Message
	FROM @OfflineInstances
	UNION
	SELECT LEFT(LastMessage,500) AS Message
	FROM @OfflineInstances
) T
WHERE NOT EXISTS(
				SELECT 1 
				FROM dbo.ErrorMessage EM
				WHERE EM.Message=T.Message
				)

/* Add instance if it doesn't exist so we can track new connections that are not working*/
INSERT INTO dbo.Instances(ConnectionID,Instance,IsActive,CollectAgentID,ImportAgentID)
SELECT	T.ConnectionID,
		T.ConnectionID,
		CAST(1 AS BIT),
		@CollectAgentID,
		@ImportAgentID
FROM @OfflineInstances T
WHERE NOT EXISTS(
	SELECT 1 
	FROM dbo.Instances I 
	WHERE T.ConnectionID = I.ConnectionID
	)

BEGIN TRAN

/*
	Another agent was tracking the instance when it went offline, and has stopped since (the service was moved, or has a different name).
	Collections would update the agent, but there are none while it's offline.  Take it over, or the incident stays open and is never updated.
	Not while the other agent is still reporting it: more than one agent can monitor an instance.  Offline instances are reported every minute by default.
	If this agent couldn't connect first (FirstFail is earlier), it continues the same incident.  Otherwise the incident is closed below, and a new one starts.
*/
UPDATE I
	SET I.CollectAgentID = @CollectAgentID,
	I.ImportAgentID = @ImportAgentID
FROM dbo.Instances I
JOIN @OfflineInstances T ON T.ConnectionID = I.ConnectionID
JOIN dbo.OfflineInstances OI ON OI.InstanceID = I.InstanceID
WHERE OI.IsCurrent=1
AND OI.LastFail < DATEADD(mi,-10,@SnapshotDate)
AND (I.CollectAgentID <> @CollectAgentID OR I.CollectAgentID IS NULL)

/*	
	Close offline incidents if instance is collected by this agent and 
	the instance isn't in @OfflineInstances or the instance is in @OfflineInstances but the service has restarted (FirstFail is different)
*/
UPDATE OI
	SET OI.IsCurrent=CAST(0 AS BIT),
	ClosedDate = ISNULL(T.FirstFail,@SnapshotDate)
FROM dbo.OfflineInstances OI
JOIN dbo.Instances I ON OI.InstanceID =I.InstanceID
LEFT JOIN @OfflineInstances T ON T.ConnectionID = I.ConnectionID
WHERE I.CollectAgentID=@CollectAgentID
AND OI.IsCurrent=1
AND (OI.FirstFail < T.FirstFail OR T.FirstFail IS NULL)
	
/* Start tracking new instances that are offline */
INSERT INTO dbo.OfflineInstances(
	InstanceID,
	FirstFail,
	LastFail,
	IsCurrent,
	FirstMessageID,
	LastMessageID,
	FailCount
)
SELECT	I.InstanceID,
		O.FirstFail,
		O.LastFail,
		CAST(1 AS BIT),
		EF.ErrorMessageID,
		EL.ErrorMessageID,
		O.FailCount
FROM @OfflineInstances O
JOIN dbo.Instances I ON O.ConnectionID = I.ConnectionID
LEFT JOIN dbo.ErrorMessage EF ON LEFT(O.FirstMessage,500) = EF.Message
LEFT JOIN dbo.ErrorMessage EL ON LEFT(O.LastMessage,500) = EL.Message
WHERE NOT EXISTS(
				SELECT 1 
				FROM dbo.OfflineInstances OI
				WHERE OI.InstanceID=I.InstanceID 
				/* The same incident could have been closed because of another agent.  It's re-opened below if it needs to be */
				AND (OI.IsCurrent=1 OR OI.FirstFail = O.FirstFail)
				)

/* Update existing offline instances*/
UPDATE OI 
	SET OI.IsCurrent=1,
	OI.LastFail = T.LastFail,
	ClosedDate = NULL,
	LastMessageID = EL.ErrorMessageID,
	FailCount = T.FailCount
FROM @OfflineInstances T 
JOIN dbo.Instances I ON T.ConnectionID = I.ConnectionID
JOIN dbo.OfflineInstances OI ON I.InstanceID = OI.InstanceID
LEFT JOIN dbo.ErrorMessage EL ON LEFT(T.LastMessage,500) = EL.Message
WHERE (	OI.FirstFail = T.FirstFail
		/* The current incident is from another agent, and this one couldn't connect before it started */
		OR (OI.IsCurrent=1 AND OI.FirstFail > T.FirstFail AND I.CollectAgentID = @CollectAgentID)
		)
AND OI.LastFail < T.LastFail
/* Don't re-open an incident that was replaced by a later one, from another agent */
AND NOT EXISTS(
			SELECT 1
			FROM dbo.OfflineInstances C
			WHERE C.InstanceID = OI.InstanceID
			AND C.IsCurrent=1
			AND C.FirstFail > OI.FirstFail
			)
/* or one that was closed as another agent can connect.  It's only offline for this agent, and would be closed again by the other one */
AND (	OI.IsCurrent=1
		OR I.CollectAgentID = @CollectAgentID
		OR NOT EXISTS(
				SELECT 1
				FROM dbo.CollectionDates CD
				WHERE CD.InstanceID = OI.InstanceID
				AND CD.SnapshotDate >= DATEADD(mi,-10,@SnapshotDate)
				)
		)

COMMIT