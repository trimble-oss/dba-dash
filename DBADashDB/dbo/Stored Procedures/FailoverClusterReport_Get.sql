CREATE PROC dbo.FailoverClusterReport_Get(
	@InstanceIDs IDs READONLY,
	@HistoryDays INT = 90 /* NULL for all */
)
AS
/*
	Failover cluster instances.  Dates are UTC.
	0  Instances - the node each is running on, status, last failover and cluster properties
	1  Nodes
	2  Failovers and restarts in the last @HistoryDays days
	3  Shared disks
*/
SET NOCOUNT ON

/* 0 - Instances */
SELECT	FC.InstanceID,
		FC.InstanceDisplayName,
		FC.OwnerNode,
		FC.Status,
		FC.StatusDescription,
		FC.NodeCount,
		FC.AvailableNodeCount,
		FC.sqlserver_start_time_utc,
		FC.LastFailover,
		FC.LastFailoverFrom,
		ISNULL(H.FailoverCount,0) AS FailoverCount,
		ISNULL(H.RestartCount,0) AS RestartCount,
		FC.FailureConditionLevel,
		CASE WHEN FC.FailureConditionLevel = 3 OR FC.FailureConditionLevel IS NULL THEN 3 ELSE 2 END AS FailureConditionLevelStatus,
		FC.HealthCheckTimeout,
		CASE WHEN FC.HealthCheckTimeout = 60000 OR FC.HealthCheckTimeout IS NULL THEN 3 ELSE 2 END AS HealthCheckTimeoutStatus,
		FC.VerboseLogging,
		FC.SqlDumperDumpFlags,
		FC.SqlDumperDumpPath,
		FC.SqlDumperDumpTimeOut,
		FC.SnapshotDate,
		ISNULL(CDS.Status,3) AS SnapshotStatus
FROM dbo.FailoverClusterInfo FC
JOIN @InstanceIDs T ON T.ID = FC.InstanceID
LEFT JOIN dbo.CollectionDatesStatus CDS ON CDS.InstanceID = FC.InstanceID AND CDS.Reference = 'FailoverCluster'
OUTER APPLY(SELECT	COUNT(CASE WHEN H.IsFailover = 1 THEN 1 END) AS FailoverCount,
					COUNT(CASE WHEN H.IsFailover = 0 THEN 1 END) AS RestartCount
			FROM dbo.FailoverClusterHistory H
			WHERE H.InstanceID = FC.InstanceID
			AND (@HistoryDays IS NULL OR H.ChangedBefore >= DATEADD(d,-@HistoryDays,SYSUTCDATETIME()))
			) H
ORDER BY FC.Status,FC.InstanceDisplayName

/* 1 - Nodes */
SELECT	FC.InstanceID,
		FC.InstanceDisplayName,
		N.NodeName,
		CAST(CASE WHEN N.is_current_owner = 1 OR N.NodeName = FC.OwnerNode THEN 1 ELSE 0 END AS BIT) AS IsOwner,
		N.status_description,
		CASE N.status WHEN 0 THEN 4 WHEN 2 THEN 2 WHEN 3 THEN 2 ELSE 1 END AS NodeStatus,
		N.StatusChangedDate,
		FC.SnapshotDate
FROM dbo.FailoverClusterInfo FC
JOIN @InstanceIDs T ON T.ID = FC.InstanceID
JOIN dbo.FailoverClusterNodes N ON N.InstanceID = FC.InstanceID
WHERE FC.NodeCount > 0 /* The nodes are the last known ones if the last collection didn't return any */
ORDER BY FC.InstanceDisplayName,N.NodeName

/* 2 - Failovers and restarts */
SELECT	FC.InstanceID,
		FC.InstanceDisplayName,
		CASE WHEN H.IsFailover = 1 THEN 'Failover' ELSE 'Restart' END AS ChangeType,
		CASE WHEN H.IsFailover = 1 THEN 2 ELSE 3 END AS ChangeStatus,
		H.PreviousNode,
		H.NewNode,
		H.ChangedAfter,
		H.sqlserver_start_time_utc,
		H.ChangedBefore,
		CASE WHEN H.sqlserver_start_time_utc >= H.ChangedAfter THEN DATEDIFF(s,H.ChangedAfter,H.sqlserver_start_time_utc) END AS MaxDowntimeSeconds,
		R.Cause,
		R.CauseStatus,
		R.Reason,
		R.FailureTime
FROM dbo.FailoverClusterInfo FC
JOIN @InstanceIDs T ON T.ID = FC.InstanceID
JOIN dbo.FailoverClusterHistory H ON H.InstanceID = FC.InstanceID
CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
WHERE (@HistoryDays IS NULL OR H.ChangedBefore >= DATEADD(d,-@HistoryDays,SYSUTCDATETIME()))
ORDER BY H.ChangedBefore DESC,FC.InstanceDisplayName

/*
	3 - Shared disks.  Size and free space are from the Drives collection, which runs less often.  NULL if it doesn't have the volume: without WMI
	it only has those with database files.  Drive names always end with a backslash, e.g. S:\, so the path is put in the
	same format.
*/
SELECT	FC.InstanceID,
		FC.InstanceDisplayName,
		D.path_name,
		D.cluster_owner_node,
		D.is_cluster_shared_volume,
		DS.Label,
		DS.TotalGB,
		DS.FreeGB,
		DS.PctFreeSpace,
		ISNULL(DS.Status,3) AS DriveStatus,
		DS.SnapshotDate AS DriveSnapshotDate,
		ISNULL(DS.SnapshotStatus,3) AS DriveSnapshotStatus,
		FC.SnapshotDate
FROM dbo.FailoverClusterInfo FC
JOIN @InstanceIDs T ON T.ID = FC.InstanceID
JOIN dbo.FailoverClusterDisks D ON D.InstanceID = FC.InstanceID
CROSS APPLY(SELECT RTRIM(D.path_name) + CASE WHEN RIGHT(D.path_name,1) = '\' THEN '' WHEN LEN(D.path_name) = 1 THEN ':\' ELSE '\' END AS Name) P
LEFT JOIN dbo.DriveStatus DS ON DS.InstanceID = D.InstanceID AND DS.Name = P.Name
ORDER BY FC.InstanceDisplayName,D.path_name
