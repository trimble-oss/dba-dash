CREATE VIEW dbo.FailoverClusterInfo
AS
/*
	Failover cluster instances with their status, which is about whether the instance could fail over now:
	1 (Critical)	No other node is up, and at least one of them is down or its status is unknown.
	2 (Warning)		- No other node is up, but they are paused or joining.  Usually deliberate, for maintenance - but easy to forget to undo.
					- There is another node to fail over to, but a node isn't up.
					- The cluster only has one node, or the status of the nodes wasn't returned.
	4 (OK)			All nodes are up.

	Instances where the collection has been disabled are excluded as the data is no longer current, as are those that are no longer clustered.
	Nodes are only included if they were returned by the last collection.  Otherwise the table has the last known ones, which aren't current.
	Dates are UTC.
*/
SELECT	I.InstanceID,
		I.InstanceDisplayName,
		I.ShowInSummary,
		FC.SnapshotDate,
		FC.OwnerNode,
		FC.sqlserver_start_time_utc,
		FC.FailureConditionLevel,
		FC.HealthCheckTimeout,
		FC.VerboseLogging,
		FC.SqlDumperDumpFlags,
		FC.SqlDumperDumpPath,
		FC.SqlDumperDumpTimeOut,
		N.NodeCount,
		N.AvailableNodeCount,
		N.NotUpNodeCount,
		LF.LastFailover,
		LF.LastFailoverFrom,
		S.Status,
		CASE	WHEN N.NodeCount = 0 THEN N'The status of the cluster nodes is not available'
				WHEN N.NodeCount = 1 THEN N'The cluster only has one node'
				WHEN N.AvailableNodeCount = 0 THEN CONCAT(N'No node is available to fail over to: ',NU.NotUpNodes)
				WHEN N.NotUpNodeCount > 0 THEN NU.NotUpNodes
				ELSE N'All nodes are up' END AS StatusDescription
FROM dbo.FailoverCluster FC
JOIN dbo.Instances I ON I.InstanceID = FC.InstanceID
OUTER APPLY(SELECT	COUNT(*) AS NodeCount,
					COUNT(CASE WHEN calc.IsOwner = 0 AND FCN.status = 0 THEN 1 END) AS AvailableNodeCount, /* Nodes the instance could fail over to */
					COUNT(CASE WHEN FCN.status = 0 THEN NULL ELSE 1 END) AS NotUpNodeCount,
					COUNT(CASE WHEN calc.IsOwner = 0 AND ISNULL(FCN.status,-1) NOT IN(0,2,3) THEN 1 END) AS DownNodeCount
			FROM dbo.FailoverClusterNodes FCN
			CROSS APPLY(SELECT CASE WHEN FCN.is_current_owner = 1 OR FCN.NodeName = FC.OwnerNode THEN 1 ELSE 0 END AS IsOwner) calc
			WHERE FCN.InstanceID = FC.InstanceID
			AND ISNULL(FC.NodesSnapshotDate,FC.SnapshotDate) = FC.SnapshotDate
			) N
OUTER APPLY(SELECT STUFF((	SELECT CONCAT(N', ',FCN.NodeName,N' is ',ISNULL(FCN.status_description,N'unknown'))
							FROM dbo.FailoverClusterNodes FCN
							WHERE FCN.InstanceID = FC.InstanceID
							AND ISNULL(FC.NodesSnapshotDate,FC.SnapshotDate) = FC.SnapshotDate
							AND ISNULL(FCN.status,-1) <> 0
							ORDER BY FCN.NodeName
							FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS NotUpNodes
			) NU
OUTER APPLY(SELECT TOP(1)	ISNULL(H.sqlserver_start_time_utc,H.ChangedBefore) AS LastFailover,
							H.PreviousNode AS LastFailoverFrom
			FROM dbo.FailoverClusterHistory H
			WHERE H.InstanceID = FC.InstanceID
			AND H.PreviousNode <> H.NewNode
			ORDER BY H.ChangedBefore DESC
			) LF
CROSS APPLY(SELECT CASE	WHEN N.NodeCount <= 1 THEN 2
						WHEN N.AvailableNodeCount = 0 AND N.DownNodeCount > 0 THEN 1
						WHEN N.NotUpNodeCount > 0 THEN 2
						ELSE 4 END AS Status
			) S
WHERE I.IsActive = 1
AND ISNULL(I.IsClustered,1) = 1
AND NOT EXISTS(	SELECT 1
				FROM dbo.ScheduleInfo SI
				WHERE SI.InstanceID = FC.InstanceID
				AND SI.Reference = 'FailoverCluster'
				AND SI.IsEnabled = 0
				)
