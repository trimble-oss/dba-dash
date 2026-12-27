/*
	Failovers and restarts of failover cluster instances, from comparing FailoverCluster snapshots - see dbo.FailoverCluster_Upd.
	More than one between two collections is recorded as one, so a failover and failback in that time is a restart.
	A few rows a year for each instance.  Purged by dbo.PurgeRestartHistory.
*/
CREATE TABLE dbo.FailoverClusterHistory(
	InstanceID INT NOT NULL,
	PreviousNode NVARCHAR(128) NOT NULL,
	NewNode NVARCHAR(128) NOT NULL,
	/* UTC.  The change happened after ChangedAfter (the last collection before it) and on or before ChangedBefore (the first one after it) */
	ChangedAfter DATETIME2(2) NOT NULL,
	ChangedBefore DATETIME2(2) NOT NULL,
	sqlserver_start_time_utc DATETIME2(0) NULL, /* When SQL Server started on the new node */
	IsFailover AS CAST(CASE WHEN PreviousNode <> NewNode THEN 1 ELSE 0 END AS BIT),
	CONSTRAINT PK_FailoverClusterHistory PRIMARY KEY CLUSTERED(InstanceID,ChangedBefore),
	CONSTRAINT FK_FailoverClusterHistory_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
