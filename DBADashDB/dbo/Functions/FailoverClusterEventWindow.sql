CREATE FUNCTION dbo.FailoverClusterEventWindow(
	@InstanceID INT,
	@PreviousNode NVARCHAR(128),
	@ChangedAfter DATETIME2(3), /* UTC.  A failover or restart in dbo.FailoverClusterHistory */
	@ChangedBefore DATETIME2(3)
)
RETURNS TABLE
AS
/*
	How long after a failover or restart the previous node can log events that are part of it.  Some are only logged when Windows next starts, which could be days later.

	CrashBy:	A crash of the node.  Up to when Windows next started, or the node recovered without a restart, as dbo.FailoverClusterReason counts it.
	UpdatesBy:	Updates can be logged as installed for a few minutes after Windows starts.
*/
RETURN
SELECT	(	SELECT MIN(X.CrashBy)
			FROM (VALUES(DATEADD(d,7,@ChangedBefore)),(DATEADD(mi,5,NS.NextStart)),(DATEADD(mi,5,RC.RecoveredBy))) X(CrashBy)
			) AS CrashBy,
		(	SELECT MAX(X.UpdatesBy)
			FROM (VALUES(DATEADD(hh,2,@ChangedBefore)),(DATEADD(mi,15,NS.NextStart))) X(UpdatesBy)
			) AS UpdatesBy
/* When Windows next started on the previous node.  NULL if it hasn't */
FROM (	SELECT MIN(E.EventTime) AS NextStart
		FROM dbo.FailoverClusterEvents E
		WHERE E.InstanceID = @InstanceID
		AND E.EventTime > @ChangedAfter
		AND E.EventTime <= DATEADD(d,7,@ChangedBefore)
		AND E.EventName = N'System log'
		AND E.NodeName = @PreviousNode
		AND E.EventID = 6005
		AND E.Component = N'EventLog'
		) NS
/* When the previous node was seen to have recovered: back up in the cluster, or running the instance */
CROSS JOIN(	SELECT MIN(R.ChangedBefore) AS RecoveredBy
			FROM (	SELECT NH.ChangedBefore
					FROM dbo.FailoverClusterNodeHistory NH
					WHERE NH.InstanceID = @InstanceID
					AND NH.NodeName = @PreviousNode
					AND NH.NewStatus IN(0,2)
					AND NH.PreviousStatus NOT IN(0,2)
					AND NH.ChangedBefore > @ChangedBefore
					UNION ALL
					SELECT H.ChangedBefore
					FROM dbo.FailoverClusterHistory H
					WHERE H.InstanceID = @InstanceID
					AND H.NewNode = @PreviousNode
					AND H.ChangedBefore >= @ChangedBefore
					) R
			) RC
