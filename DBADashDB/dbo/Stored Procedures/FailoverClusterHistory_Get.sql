CREATE PROC dbo.FailoverClusterHistory_Get(
	@InstanceIDs IDs READONLY,
	@ChangeType VARCHAR(10) = 'All' /* All, Failover or Restart */
)
AS
/*
	All recorded failovers and restarts of failover cluster instances, latest first.  Dates are UTC.
	Cause and Reason are from the logs of the cluster and its nodes - see dbo.FailoverClusterReason.
	UptimeSeconds is how long SQL Server ran after the change: to the next failover or restart (whichever type is shown), or to the latest
	collection if it's still running.
*/
SET NOCOUNT ON

SELECT	H.InstanceID,
		I.InstanceDisplayName,
		CASE WHEN H.IsFailover = 1 THEN 'Failover' ELSE 'Restart' END AS ChangeType,
		CASE WHEN H.IsFailover = 1 THEN 2 ELSE 3 END AS ChangeStatus,
		H.PreviousNode,
		H.NewNode,
		H.ChangedAfter,
		H.sqlserver_start_time_utc,
		H.ChangedBefore,
		CASE WHEN H.sqlserver_start_time_utc >= H.ChangedAfter THEN DATEDIFF(s,H.ChangedAfter,H.sqlserver_start_time_utc) END AS MaxDowntimeSeconds,
		U.UptimeSeconds,
		HD.HumanDuration AS Uptime,
		CAST(CASE WHEN H.NextChange IS NULL THEN 1 ELSE 0 END AS BIT) AS IsCurrent,
		R.Cause,
		R.CauseStatus,
		R.Reason,
		R.FailureTime
FROM (	SELECT	FH.*,
				LEAD(FH.ChangedAfter) OVER(PARTITION BY FH.InstanceID ORDER BY FH.ChangedBefore) AS NextChange /* The last time it was seen running */
		FROM dbo.FailoverClusterHistory FH
		JOIN @InstanceIDs T ON T.ID = FH.InstanceID
		) H
JOIN dbo.Instances I ON I.InstanceID = H.InstanceID
JOIN dbo.FailoverCluster FC ON FC.InstanceID = H.InstanceID
CROSS APPLY(SELECT CAST(DATEDIFF(s,ISNULL(H.sqlserver_start_time_utc,H.ChangedBefore),ISNULL(H.NextChange,FC.SnapshotDate)) AS BIGINT) AS UptimeSeconds) U
CROSS APPLY dbo.SecondsToHumanDuration(U.UptimeSeconds) HD
CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
WHERE (	@ChangeType = 'All'
		OR (@ChangeType = 'Failover' AND H.IsFailover = 1)
		OR (@ChangeType = 'Restart' AND H.IsFailover = 0)
		)
ORDER BY H.ChangedBefore DESC,I.InstanceDisplayName
