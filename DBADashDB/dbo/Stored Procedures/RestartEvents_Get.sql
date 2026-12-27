CREATE PROC dbo.RestartEvents_Get(
	@InstanceIDs IDs READONLY,
	@ChangedAfter DATETIME2(3) = NULL, /* UTC.  A restart in dbo.InstanceRestarts.  NULL for all events */
	@ChangedBefore DATETIME2(3) = NULL
)
AS
/*
	Events collected from the Windows event logs around a restart, including updates installed in the day before it.  Dates are UTC.
	A failover cluster instance's are from its nodes - see dbo.FailoverClusterEvents_Get.
*/
SET NOCOUNT ON

/* The failover or restart of a failover cluster instance.  It's from dbo.FailoverClusterHistory, or the same start in dbo.InstanceRestarts, give or take rounding.
   The node it was on before can log a crash and updates a lot later */
DECLARE @ClusterChanges TABLE(
	InstanceID INT NOT NULL,
	PreviousNode NVARCHAR(128) NOT NULL,
	ChangedAfter DATETIME2(3) NOT NULL,
	CrashBy DATETIME2(3) NULL,
	UpdatesBy DATETIME2(3) NULL
)
INSERT INTO @ClusterChanges(InstanceID,PreviousNode,ChangedAfter,CrashBy,UpdatesBy)
SELECT	H.InstanceID,
		H.PreviousNode,
		H.ChangedAfter,
		W.CrashBy,
		W.UpdatesBy
FROM dbo.FailoverClusterHistory H
JOIN @InstanceIDs T ON T.ID = H.InstanceID
CROSS APPLY dbo.FailoverClusterEventWindow(H.InstanceID,H.PreviousNode,H.ChangedAfter,H.ChangedBefore) W
WHERE H.PreviousNode IS NOT NULL
AND (	(H.ChangedAfter = @ChangedAfter AND H.ChangedBefore = @ChangedBefore)
		OR EXISTS(	SELECT 1
					FROM dbo.InstanceRestarts R
					WHERE R.InstanceID = H.InstanceID
					AND R.ChangedAfter = @ChangedAfter
					AND R.ChangedBefore = @ChangedBefore
					AND H.sqlserver_start_time_utc BETWEEN DATEADD(s,-2,R.StartTimeUtc) AND DATEADD(s,2,R.StartTimeUtc)
					)
		)

SELECT	E.InstanceID,
		I.InstanceDisplayName,
		E.EventTime,
		E.EventName,
		E.Component,
		E.EventID,
		E.State,
		E.Message,
		CASE	WHEN E.EventID IN(41,6008,7031,7034) OR E.State IN(N'error',N'critical') THEN 1
				WHEN E.EventID IN(1074,6006) OR E.State = N'warning' THEN 2
				ELSE 3 END AS EventStatus
FROM (	SELECT	RE.InstanceID,
				RE.EventTime,
				RE.EventName,
				RE.Component,
				RE.EventID,
				RE.State,
				RE.Message,
				CAST(NULL AS NVARCHAR(128)) AS NodeName
		FROM dbo.RestartEvents RE
		UNION ALL
		SELECT	FE.InstanceID,
				FE.EventTime,
				CASE FE.EventName WHEN N'component_health_result' THEN N'Health check' WHEN N'info_message' THEN N'Cluster' ELSE FE.EventName END + ISNULL(N' (' + FE.NodeName + N')',N''),
				FE.Component,
				FE.EventID,
				FE.State,
				FE.Message,
				FE.NodeName
		FROM dbo.FailoverClusterEvents FE
		) E
JOIN @InstanceIDs T ON T.ID = E.InstanceID
JOIN dbo.Instances I ON I.InstanceID = E.InstanceID
WHERE (	(	@ChangedAfter IS NULL
			OR E.EventTime >= DATEADD(mi,-5,@ChangedAfter)
			OR (E.EventID IN(19,1022,6005) AND E.EventTime >= DATEADD(hh,-25,@ChangedAfter))
			)
		AND (	@ChangedBefore IS NULL
				OR E.EventTime <= DATEADD(mi,2,@ChangedBefore)
				OR (E.EventID = 19 AND E.EventTime <= DATEADD(mi,20,@ChangedBefore))
				)
		)
OR EXISTS(	SELECT 1
			FROM @ClusterChanges C
			WHERE C.InstanceID = E.InstanceID
			AND C.PreviousNode = E.NodeName
			AND E.EventTime >= DATEADD(mi,-5,C.ChangedAfter)
			AND (	(E.EventID IN(41,6008,6005) AND E.EventTime <= C.CrashBy)
					OR (E.EventID IN(19,6005) AND E.EventTime <= C.UpdatesBy)
					)
			)
ORDER BY E.EventTime,I.InstanceDisplayName
