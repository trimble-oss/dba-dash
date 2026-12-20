CREATE TYPE dbo.FailoverCluster AS TABLE(
	OwnerNode NVARCHAR(128) NULL,
	sqlserver_start_time_utc DATETIME2(0) NULL,
	sqlserver_start_time_ms_ticks BIGINT NULL,
	VerboseLogging BIGINT NULL,
	SqlDumperDumpFlags BIGINT NULL,
	SqlDumperDumpPath NVARCHAR(260) NULL,
	SqlDumperDumpTimeOut BIGINT NULL,
	FailureConditionLevel BIGINT NULL,
	HealthCheckTimeout BIGINT NULL
)
