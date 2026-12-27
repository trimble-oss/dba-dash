CREATE PROC dbo.PurgeRestartHistory(
	@BatchSize INT=5000
)
AS
/*
	Remove old restarts, and failovers of failover cluster instances, with the events that explain them.  Called daily by dbo.PurgeData.

	dbo.InstanceRestarts and dbo.FailoverClusterHistory have the retention, and the events and node changes follow it - see dbo.DataRetentionLink.  The cause is
	worked out from the events when it's reported, so they're kept for as long as the restart is.  A retention of 0 or NULL keeps everything.

	The latest restart, failover and status of each node are always kept: they could have been running, or not failed over, for longer than the retention.
*/
SET NOCOUNT ON
DECLARE @RestartsBefore DATETIME2(2),@ClusterBefore DATETIME2(2)

SELECT	@RestartsBefore = MAX(CASE WHEN DR.TableName = 'InstanceRestarts' THEN DATEADD(d,-DR.RetentionDays,SYSUTCDATETIME()) END),
		@ClusterBefore = MAX(CASE WHEN DR.TableName = 'FailoverClusterHistory' THEN DATEADD(d,-DR.RetentionDays,SYSUTCDATETIME()) END)
FROM dbo.DataRetention DR
WHERE DR.SchemaName = 'dbo'
AND DR.TableName IN('InstanceRestarts','FailoverClusterHistory')
AND DR.RetentionDays > 0

WHILE @RestartsBefore IS NOT NULL
BEGIN
	DELETE TOP(@BatchSize) R
	FROM dbo.InstanceRestarts R
	WHERE R.ChangedBefore < @RestartsBefore
	AND EXISTS(	SELECT 1
				FROM dbo.InstanceRestarts N
				WHERE N.InstanceID = R.InstanceID
				AND N.ChangedBefore > R.ChangedBefore
				)

	IF @@ROWCOUNT < @BatchSize
		BREAK
END

/* Events for a restart can be from a day before it was last seen running, so they're kept for longer than the restart by a couple of days.  Then until any restart
   they could be for has gone: it could have been offline for a long time, or be the latest one */
WHILE @RestartsBefore IS NOT NULL
BEGIN
	DELETE TOP(@BatchSize) E
	FROM dbo.RestartEvents E
	WHERE E.EventTime < DATEADD(d,-2,@RestartsBefore)
	AND NOT EXISTS(	SELECT 1
					FROM dbo.InstanceRestarts R
					WHERE R.InstanceID = E.InstanceID
					AND E.EventTime >= DATEADD(d,-2,R.ChangedAfter)
					AND E.EventTime <= DATEADD(d,1,R.ChangedBefore)
					)

	IF @@ROWCOUNT < @BatchSize
		BREAK
END

WHILE @ClusterBefore IS NOT NULL
BEGIN
	DELETE TOP(@BatchSize) H
	FROM dbo.FailoverClusterHistory H
	WHERE H.ChangedBefore < @ClusterBefore
	AND EXISTS(	SELECT 1
				FROM dbo.FailoverClusterHistory N
				WHERE N.InstanceID = H.InstanceID
				AND N.ChangedBefore > H.ChangedBefore
				)
	AND (	H.PreviousNode = H.NewNode
			OR EXISTS(	SELECT 1
						FROM dbo.FailoverClusterHistory N
						WHERE N.InstanceID = H.InstanceID
						AND N.ChangedBefore > H.ChangedBefore
						AND N.PreviousNode <> N.NewNode
						)
			)

	IF @@ROWCOUNT < @BatchSize
		BREAK
END

/* As above.  A crash can be logged up to 7 days after, when the node next starts - see dbo.FailoverClusterEventWindow */
WHILE @ClusterBefore IS NOT NULL
BEGIN
	DELETE TOP(@BatchSize) E
	FROM dbo.FailoverClusterEvents E
	WHERE E.EventTime < DATEADD(d,-2,@ClusterBefore)
	AND NOT EXISTS(	SELECT 1
					FROM dbo.FailoverClusterHistory H
					WHERE H.InstanceID = E.InstanceID
					AND E.EventTime >= DATEADD(d,-2,H.ChangedAfter)
					AND E.EventTime <= DATEADD(d,8,H.ChangedBefore)
					)

	IF @@ROWCOUNT < @BatchSize
		BREAK
END

WHILE @ClusterBefore IS NOT NULL
BEGIN
	DELETE TOP(@BatchSize) NH
	FROM dbo.FailoverClusterNodeHistory NH
	WHERE NH.ChangedBefore < DATEADD(d,-2,@ClusterBefore)
	AND EXISTS(	SELECT 1
				FROM dbo.FailoverClusterNodeHistory N
				WHERE N.InstanceID = NH.InstanceID
				AND N.NodeName = NH.NodeName
				AND N.ChangedBefore > NH.ChangedBefore
				)
	AND NOT EXISTS(	SELECT 1
					FROM dbo.FailoverClusterHistory H
					WHERE H.InstanceID = NH.InstanceID
					AND NH.ChangedBefore >= DATEADD(d,-2,H.ChangedAfter)
					AND NH.ChangedBefore <= DATEADD(d,8,H.ChangedBefore)
					)

	IF @@ROWCOUNT < @BatchSize
		BREAK
END
