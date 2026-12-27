/*
	Changes to the status of failover cluster nodes, and nodes added or removed, from comparing FailoverCluster snapshots - see
	dbo.FailoverCluster_Upd.  Nodes found in the first collection of an instance aren't recorded as added.  Purged by dbo.PurgeRestartHistory.
*/
CREATE TABLE dbo.FailoverClusterNodeHistory(
	InstanceID INT NOT NULL,
	NodeName NVARCHAR(128) NOT NULL,
	ChangeType CHAR(1) NOT NULL, /* S=Status, A=Added, R=Removed */
	PreviousStatus INT NULL, /* Status as dbo.FailoverClusterNodes.  NULL if added */
	PreviousStatusDescription VARCHAR(20) NULL,
	NewStatus INT NULL, /* NULL if removed */
	NewStatusDescription VARCHAR(20) NULL,
	/* UTC.  The change happened after ChangedAfter (the last collection before it) and on or before ChangedBefore (the first one after it) */
	ChangedAfter DATETIME2(2) NOT NULL,
	ChangedBefore DATETIME2(2) NOT NULL,
	CONSTRAINT PK_FailoverClusterNodeHistory PRIMARY KEY CLUSTERED(InstanceID,NodeName,ChangedBefore),
	CONSTRAINT CK_FailoverClusterNodeHistory_ChangeType CHECK(ChangeType IN('S','A','R')),
	CONSTRAINT FK_FailoverClusterNodeHistory_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
