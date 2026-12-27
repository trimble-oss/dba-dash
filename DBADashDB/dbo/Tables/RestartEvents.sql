/*
	Events from the Windows event logs of the server around each start of SQL Server, for instances that aren't failover cluster instances (those have
	dbo.FailoverClusterEvents):
		System log: Windows starting, being restarted or crashing, updates installed, and the SQL Server service terminating unexpectedly.
		Application log: how SQL Server was stopped, and updates installed for the database engine.
		Logs read / Logs not read: a row at the time SQL Server started, once the event logs have been read or given up on.
	See dbo.RestartReason for how they give the cause.
	Only events that explain a restart are collected - tens of rows.  Kept for as long as the restart - see dbo.PurgeRestartHistory.
*/
CREATE TABLE dbo.RestartEvents(
	InstanceID INT NOT NULL,
	EventTime DATETIME2(3) NOT NULL, /* UTC */
	EventHash BINARY(32) NOT NULL, /* The logs can be read more than once */
	EventName NVARCHAR(60) NOT NULL,
	Component NVARCHAR(60) NULL, /* The source of the event, or Windows Update for a restart to install updates */
	EventID INT NULL,
	State NVARCHAR(60) NULL, /* critical, error or warning */
	Message NVARCHAR(4000) NULL,
	CONSTRAINT PK_RestartEvents PRIMARY KEY CLUSTERED(InstanceID,EventTime,EventHash) WITH(DATA_COMPRESSION = PAGE),
	CONSTRAINT FK_RestartEvents_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
