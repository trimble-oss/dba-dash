/*
	Restarts of SQL Server, from a change of sqlserver_start_time between OSInfo collections - see dbo.OSInfo_Upd.
	More than one between two collections is recorded as one.
	A few rows a year for most instances.  Purged by dbo.PurgeRestartHistory.
	See dbo.RestartReason for the cause.
*/
CREATE TABLE dbo.InstanceRestarts(
	InstanceID INT NOT NULL,
	/* UTC.  It stopped after ChangedAfter (the last collection before the restart) and had started by ChangedBefore (the first one after it) */
	ChangedAfter DATETIME2(2) NOT NULL,
	ChangedBefore DATETIME2(2) NOT NULL,
	PreviousStartTimeUtc DATETIME2(0) NOT NULL,
	StartTimeUtc DATETIME2(0) NOT NULL,
	CONSTRAINT PK_InstanceRestarts PRIMARY KEY CLUSTERED(InstanceID,ChangedBefore) WITH(DATA_COMPRESSION = PAGE),
	CONSTRAINT FK_InstanceRestarts_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
