CREATE PROC dbo.FailoverClusterNodeHistory_Get(
	@InstanceIDs IDs READONLY,
	@NodeName NVARCHAR(128) = NULL /* NULL for all */
)
AS
/*
	All recorded status changes of failover cluster nodes, latest first.  Dates are UTC.
	DurationSeconds is how long the node had the new status: to its next change, or the latest collection with nodes if it's the current status.
*/
SET NOCOUNT ON

SELECT	H.InstanceID,
		I.InstanceDisplayName,
		H.NodeName,
		CASE H.ChangeType WHEN 'A' THEN 'Added' WHEN 'R' THEN 'Removed' ELSE 'Status' END AS ChangeType,
		H.PreviousStatusDescription,
		CASE WHEN H.ChangeType = 'A' THEN 3 WHEN H.PreviousStatus = 0 THEN 4 WHEN H.PreviousStatus IN(2,3) THEN 2 ELSE 1 END AS PreviousNodeStatus,
		H.NewStatusDescription,
		CASE WHEN H.ChangeType = 'R' THEN 3 WHEN H.NewStatus = 0 THEN 4 WHEN H.NewStatus IN(2,3) THEN 2 ELSE 1 END AS NewNodeStatus,
		H.ChangedBefore,
		H.ChangedAfter,
		D.DurationSeconds,
		HD.HumanDuration AS Duration,
		CAST(CASE WHEN H.NextChange IS NULL AND H.ChangeType <> 'R' THEN 1 ELSE 0 END AS BIT) AS IsCurrent
FROM (	SELECT	NH.*,
				LEAD(NH.ChangedBefore) OVER(PARTITION BY NH.InstanceID,NH.NodeName ORDER BY NH.ChangedBefore) AS NextChange
		FROM dbo.FailoverClusterNodeHistory NH
		JOIN @InstanceIDs T ON T.ID = NH.InstanceID
		WHERE (NH.NodeName = @NodeName OR @NodeName IS NULL)
		) H
JOIN dbo.Instances I ON I.InstanceID = H.InstanceID
JOIN dbo.FailoverCluster FC ON FC.InstanceID = H.InstanceID
CROSS APPLY(SELECT CAST(CASE WHEN H.ChangeType <> 'R' THEN DATEDIFF(s,H.ChangedBefore,ISNULL(H.NextChange,ISNULL(FC.NodesSnapshotDate,FC.SnapshotDate))) END AS BIGINT) AS DurationSeconds) D
CROSS APPLY dbo.SecondsToHumanDuration(D.DurationSeconds) HD
ORDER BY H.ChangedBefore DESC,I.InstanceDisplayName,H.NodeName
