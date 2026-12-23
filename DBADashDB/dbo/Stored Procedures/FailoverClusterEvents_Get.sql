CREATE PROC dbo.FailoverClusterEvents_Get(
	@InstanceIDs IDs READONLY,
	@ChangedAfter DATETIME2(3) = NULL, /* UTC.  A failover or restart in dbo.FailoverClusterHistory.  NULL for all events */
	@ChangedBefore DATETIME2(3) = NULL,
	@PreviousNode NVARCHAR(128) = NULL /* Includes a crash of this node, which is logged when it next starts, and updates installed on it */
)
AS
/*
	Events collected around a failover or restart of failover cluster instances, from the cluster's diagnostics log and the System and cluster Operational logs of the nodes.
	Dates are UTC.
*/
SET NOCOUNT ON

/* When Windows next started on the previous node.  NULL if it hasn't */
DECLARE @NextStart DATETIME2(3)
SELECT @NextStart = MIN(E.EventTime)
FROM dbo.FailoverClusterEvents E
JOIN @InstanceIDs T ON T.ID = E.InstanceID
WHERE E.EventTime > @ChangedAfter
AND E.EventTime <= DATEADD(d,7,@ChangedBefore)
AND E.EventName = N'System log'
AND E.NodeName = @PreviousNode
AND E.EventID = 6005
AND E.Component = N'EventLog'

/* When the previous node was seen to have recovered: back up in the cluster, or running the instance */
DECLARE @RecoveredBy DATETIME2(3)
SELECT @RecoveredBy = MIN(R.ChangedBefore)
FROM (	SELECT NH.ChangedBefore
		FROM dbo.FailoverClusterNodeHistory NH
		JOIN @InstanceIDs T ON T.ID = NH.InstanceID
		WHERE NH.NodeName = @PreviousNode
		AND NH.NewStatus IN(0,2)
		AND NH.PreviousStatus NOT IN(0,2)
		AND NH.ChangedBefore > @ChangedBefore
		UNION ALL
		SELECT H.ChangedBefore
		FROM dbo.FailoverClusterHistory H
		JOIN @InstanceIDs T ON T.ID = H.InstanceID
		WHERE H.NewNode = @PreviousNode
		AND H.ChangedBefore >= @ChangedBefore
		) R

/* A crash of the previous node is logged when Windows next starts: up to then, or until it recovered, as dbo.FailoverClusterReason counts it */
DECLARE @CrashBy DATETIME2(3)
SELECT @CrashBy = MIN(X.CrashBy)
FROM (VALUES(DATEADD(d,7,@ChangedBefore)),(DATEADD(mi,5,@NextStart)),(DATEADD(mi,5,@RecoveredBy))) X(CrashBy)

/* Updates can be logged as installed for a few minutes after Windows starts, which could be days later */
DECLARE @UpdatesBy DATETIME2(3)
SELECT @UpdatesBy = MAX(X.UpdatesBy)
FROM (VALUES(DATEADD(hh,2,@ChangedBefore)),(DATEADD(mi,15,@NextStart))) X(UpdatesBy)

SELECT	E.InstanceID,
		I.InstanceDisplayName,
		E.EventTime,
		E.NodeName,
		CASE E.EventName WHEN N'component_health_result' THEN 'Health check' WHEN N'info_message' THEN 'Cluster' ELSE E.EventName END AS Source,
		E.Component,
		E.EventID,
		E.State,
		E.Message,
		CASE	WHEN E.State = N'error' OR E.Message LIKE N'Failure detected, %' OR E.Message LIKE N'IsAlive returns FALSE%' THEN 1
				WHEN E.State = N'critical' THEN 1
				WHEN E.EventName = N'System log' AND E.EventID NOT IN(1074,19,6005) THEN 1 /* The others are a restart or shut down by someone, an update installed and Windows started */
				WHEN E.State = N'warning' OR (E.EventName = N'System log' AND E.EventID = 1074) THEN 2
				ELSE 3 END AS EventStatus /* Logs read rows are 3.  Logs not read rows are errors */
FROM dbo.FailoverClusterEvents E
JOIN @InstanceIDs T ON T.ID = E.InstanceID
JOIN dbo.Instances I ON I.InstanceID = E.InstanceID
WHERE (	(@ChangedAfter IS NULL OR E.EventTime >= DATEADD(mi,-5,@ChangedAfter))
		AND (	@ChangedBefore IS NULL
				OR E.EventTime <= DATEADD(mi,2,@ChangedBefore)
				OR (E.EventID IN(41,6008,6005) AND E.EventName = N'System log' AND E.NodeName = @PreviousNode AND E.EventTime <= @CrashBy)
				)
		)
	/* Updates installed and Windows starts on the previous node, which give the updates in the reason for a restart - from up to a day before */
	OR (	E.EventName = N'System log'
		AND E.EventID IN(19,6005)
		AND E.NodeName = @PreviousNode
		AND E.EventTime >= DATEADD(hh,-25,@ChangedAfter)
		AND E.EventTime <= @UpdatesBy
		)
ORDER BY E.EventTime,I.InstanceDisplayName
