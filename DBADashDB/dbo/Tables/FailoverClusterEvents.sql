/*
	Events around each failover and restart of failover cluster instances, from:
		The cluster's diagnostics log (*_SQLDIAG_*.xel): messages from the SQL Server resource DLL (info_message), and health checks that returned a
		warning or error (component_health_result).
		The Windows System log of each node (System log): network, quorum, storage and server failures.
		The failover cluster Operational log of each node (Operational log): changes to the cluster around the stop, e.g. a role moved.
	See dbo.FailoverClusterReason for how they give the reason.
	Only events around each start are collected - tens of rows.  Kept for as long as the restart - see dbo.PurgeRestartHistory.
*/
CREATE TABLE dbo.FailoverClusterEvents(
	InstanceID INT NOT NULL,
	EventTime DATETIME2(3) NOT NULL, /* UTC */
	EventHash BINARY(32) NOT NULL, /* The log can be read more than once */
	EventName NVARCHAR(60) NOT NULL,
	NodeName NVARCHAR(128) NULL,
	Component NVARCHAR(60) NULL, /* sp_server_diagnostics component, or the source in the System log */
	State NVARCHAR(60) NULL, /* State of the component: warning or error.  Or the level of a Windows event: critical, error or warning */
	Message NVARCHAR(4000) NULL,
	EventID INT NULL, /* Windows event ID, for the System log */
	CONSTRAINT PK_FailoverClusterEvents PRIMARY KEY CLUSTERED(InstanceID,EventTime,EventHash) WITH(DATA_COMPRESSION = PAGE),
	CONSTRAINT FK_FailoverClusterEvents_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
