/*
	Failover cluster instances (FCI): the node the instance is running on and its cluster properties as of the last collection.
	Changes of node and restarts are in dbo.FailoverClusterHistory.
*/
CREATE TABLE dbo.FailoverCluster(
	InstanceID INT NOT NULL,
	SnapshotDate DATETIME2(2) NOT NULL,
	OwnerNode NVARCHAR(128) NULL,
	sqlserver_start_time_utc DATETIME2(0) NULL,
	sqlserver_start_time_ms_ticks BIGINT NULL,
	VerboseLogging BIGINT NULL,
	SqlDumperDumpFlags BIGINT NULL,
	SqlDumperDumpPath NVARCHAR(260) NULL,
	SqlDumperDumpTimeOut BIGINT NULL,
	FailureConditionLevel BIGINT NULL,
	HealthCheckTimeout BIGINT NULL,
	/* The last collection that returned nodes.  dbo.FailoverClusterNodes is as of this date, so it's only current if it matches SnapshotDate */
	NodesSnapshotDate DATETIME2(2) NULL,
	CONSTRAINT PK_FailoverCluster PRIMARY KEY(InstanceID),
	CONSTRAINT FK_FailoverCluster_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
