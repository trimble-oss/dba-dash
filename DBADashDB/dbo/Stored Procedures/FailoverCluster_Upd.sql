CREATE PROC dbo.FailoverCluster_Upd(
	@FailoverCluster dbo.FailoverCluster READONLY,
	@FailoverClusterNodes dbo.FailoverClusterNodes READONLY,
	@FailoverClusterDisks dbo.FailoverClusterDisks READONLY,
	@InstanceID INT,
	@SnapshotDate DATETIME2(2)
)
AS
/*
	Import the FailoverCluster collection: replaces the current state of the instance, and records a failover (the node changed) or a
	restart (a new SQL Server process on the same node) since the previous snapshot.  Changes to the nodes are recorded too.
	If no nodes are returned, the last known ones are kept so that the next collection to return them is compared with those.
	NodesSnapshotDate is left as it was, so that they aren't reported as current - see dbo.FailoverClusterInfo.
*/
SET NOCOUNT ON
SET XACT_ABORT ON
DECLARE @Ref VARCHAR(30) = 'FailoverCluster'

BEGIN TRAN

/*
	The previous collection, locked until this one is stored.  Two imports for the instance at once - a scheduled collection and one triggered
	from the GUI - would otherwise both be compared with the same state, and the older one could replace the newer.
*/
DECLARE @PreviousSnapshotDate DATETIME2(2)

SELECT @PreviousSnapshotDate = SnapshotDate
FROM dbo.CollectionDates WITH(UPDLOCK,HOLDLOCK)
WHERE InstanceID = @InstanceID
AND Reference = @Ref

IF @PreviousSnapshotDate >= @SnapshotDate
BEGIN
	/* Already imported, or a newer collection has been */
	COMMIT
	RETURN
END

/* When the nodes we have were collected.  This collection if it returned any */
DECLARE @PreviousNodesSnapshotDate DATETIME2(2)
DECLARE @NodesSnapshotDate DATETIME2(2)

SELECT @PreviousNodesSnapshotDate = ISNULL(NodesSnapshotDate,SnapshotDate)
FROM dbo.FailoverCluster
WHERE InstanceID = @InstanceID

SET @NodesSnapshotDate = CASE WHEN EXISTS(SELECT 1 FROM @FailoverClusterNodes) THEN @SnapshotDate ELSE @PreviousNodesSnapshotDate END

INSERT INTO dbo.FailoverClusterHistory(
	InstanceID,
	PreviousNode,
	NewNode,
	ChangedAfter,
	ChangedBefore,
	sqlserver_start_time_utc
)
SELECT	@InstanceID,
		Old.OwnerNode,
		New.OwnerNode,
		Old.SnapshotDate,
		@SnapshotDate,
		New.sqlserver_start_time_utc
FROM dbo.FailoverCluster Old
CROSS JOIN @FailoverCluster New
WHERE Old.InstanceID = @InstanceID
AND (	Old.OwnerNode <> New.OwnerNode
		OR (	Old.OwnerNode = New.OwnerNode
				AND Old.sqlserver_start_time_ms_ticks <> New.sqlserver_start_time_ms_ticks
			)
	)

/*
	Node status changes, and nodes added or removed.  Only added or removed if both snapshots have nodes - otherwise it's the first
	collection, or the nodes couldn't be read.
*/
INSERT INTO dbo.FailoverClusterNodeHistory(
	InstanceID,
	NodeName,
	ChangeType,
	PreviousStatus,
	PreviousStatusDescription,
	NewStatus,
	NewStatusDescription,
	ChangedAfter,
	ChangedBefore
)
SELECT	@InstanceID,
		ISNULL(New.NodeName,Old.NodeName),
		CASE WHEN Old.NodeName IS NULL THEN 'A' WHEN New.NodeName IS NULL THEN 'R' ELSE 'S' END,
		Old.status,
		Old.status_description,
		New.status,
		New.status_description,
		@PreviousNodesSnapshotDate,
		@SnapshotDate
FROM (	SELECT NodeName,status,status_description
		FROM dbo.FailoverClusterNodes
		WHERE InstanceID = @InstanceID
		) Old
FULL JOIN @FailoverClusterNodes New ON New.NodeName = Old.NodeName
WHERE @PreviousNodesSnapshotDate IS NOT NULL
AND EXISTS(SELECT Old.NodeName,Old.status EXCEPT SELECT New.NodeName,New.status)
AND EXISTS(SELECT 1 FROM @FailoverClusterNodes)
AND EXISTS(SELECT 1 FROM dbo.FailoverClusterNodes WHERE InstanceID = @InstanceID)

DELETE dbo.FailoverCluster
WHERE InstanceID = @InstanceID

INSERT INTO dbo.FailoverCluster(
	InstanceID,
	SnapshotDate,
	OwnerNode,
	sqlserver_start_time_utc,
	sqlserver_start_time_ms_ticks,
	VerboseLogging,
	SqlDumperDumpFlags,
	SqlDumperDumpPath,
	SqlDumperDumpTimeOut,
	FailureConditionLevel,
	HealthCheckTimeout,
	NodesSnapshotDate
)
SELECT	@InstanceID,
		@SnapshotDate,
		OwnerNode,
		sqlserver_start_time_utc,
		sqlserver_start_time_ms_ticks,
		VerboseLogging,
		SqlDumperDumpFlags,
		SqlDumperDumpPath,
		SqlDumperDumpTimeOut,
		FailureConditionLevel,
		HealthCheckTimeout,
		@NodesSnapshotDate
FROM @FailoverCluster

DELETE N
FROM dbo.FailoverClusterNodes N
WHERE N.InstanceID = @InstanceID
AND EXISTS(SELECT 1 FROM @FailoverClusterNodes)
AND NOT EXISTS(	SELECT 1
				FROM @FailoverClusterNodes New
				WHERE New.NodeName = N.NodeName
				)

UPDATE N
	SET N.StatusChangedDate = CASE WHEN EXISTS(SELECT N.status EXCEPT SELECT New.status) THEN @SnapshotDate ELSE N.StatusChangedDate END,
		N.status = New.status,
		N.status_description = New.status_description,
		N.is_current_owner = New.is_current_owner
FROM dbo.FailoverClusterNodes N
JOIN @FailoverClusterNodes New ON New.NodeName = N.NodeName
WHERE N.InstanceID = @InstanceID

INSERT INTO dbo.FailoverClusterNodes(
	InstanceID,
	NodeName,
	status,
	status_description,
	is_current_owner
)
SELECT	@InstanceID,
		New.NodeName,
		New.status,
		New.status_description,
		New.is_current_owner
FROM @FailoverClusterNodes New
WHERE NOT EXISTS(	SELECT 1
					FROM dbo.FailoverClusterNodes N
					WHERE N.InstanceID = @InstanceID
					AND N.NodeName = New.NodeName
					)

DELETE dbo.FailoverClusterDisks
WHERE InstanceID = @InstanceID

/* Grouped as the DMV doesn't say a path is only listed once */
INSERT INTO dbo.FailoverClusterDisks(
	InstanceID,
	path_name,
	cluster_owner_node,
	is_cluster_shared_volume
)
SELECT	@InstanceID,
		path_name,
		MAX(cluster_owner_node),
		CAST(MAX(CAST(is_cluster_shared_volume AS INT)) AS BIT)
FROM @FailoverClusterDisks
GROUP BY path_name

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
							@Reference = @Ref,
							@SnapshotDate = @SnapshotDate

COMMIT
