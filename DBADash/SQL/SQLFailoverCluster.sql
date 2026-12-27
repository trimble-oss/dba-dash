SET NOCOUNT ON
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED
/*
	Failover cluster instance (FCI).  Only run where SERVERPROPERTY('IsClustered') = 1.  SQL Server 2012 and later.
	Result sets are imported by position - see FailoverClusterTables.

	The owner is the node SQL Server is running on now.  sqlserver_start_time_ms_ticks is fixed for the life of the process, so a change
	to it is a restart whatever happens to the clock.  sys.dm_os_sys_info has the start time in local time, and the UTC offset now can
	be different to the one when the instance started.  The time from the ticks is only used to see if the clocks have changed by an hour
	since.  It's a second or so out, or a lot more if the server is a VM that has been paused: the ticks stop but the clock doesn't.  The
	same as FailoverClusterNodeEventCollector.StartTimeUtcSql.
*/
SELECT	CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128)) AS OwnerNode,
		CAST(DATEADD(mi,15 * CAST(ROUND(DATEDIFF(s,GETDATE(),GETUTCDATE()) / 900.0,0) AS INT) + CASE WHEN DATEDIFF(s,SI.sqlserver_start_time,DATEADD(s,-(SI.ms_ticks-SI.sqlserver_start_time_ms_ticks)/1000,GETDATE())) BETWEEN 3000 AND 4200 THEN 60 WHEN DATEDIFF(s,SI.sqlserver_start_time,DATEADD(s,-(SI.ms_ticks-SI.sqlserver_start_time_ms_ticks)/1000,GETDATE())) BETWEEN -4200 AND -3000 THEN -60 ELSE 0 END,SI.sqlserver_start_time) AS DATETIME2(0)) AS sqlserver_start_time_utc,
		SI.sqlserver_start_time_ms_ticks,
		P.VerboseLogging,
		P.SqlDumperDumpFlags,
		P.SqlDumperDumpPath,
		P.SqlDumperDumpTimeOut,
		P.FailureConditionLevel,
		P.HealthCheckTimeout
FROM sys.dm_os_sys_info SI
OUTER APPLY(SELECT TOP(1)	CP.VerboseLogging,
							CP.SqlDumperDumpFlags,
							CP.SqlDumperDumpPath,
							CP.SqlDumperDumpTimeOut,
							CP.FailureConditionLevel,
							CP.HealthCheckTimeout
			FROM sys.dm_os_cluster_properties CP
			) P

SELECT	NodeName,
		status,
		status_description,
		is_current_owner
FROM sys.dm_os_cluster_nodes
WHERE NodeName IS NOT NULL

/* SQL Server 2014 and later.  sys.dm_io_cluster_shared_drives is the drive letters only, without the owner or cluster shared volumes */
IF OBJECT_ID('sys.dm_io_cluster_valid_path_names') IS NOT NULL
BEGIN
	EXEC sp_executesql N'
	SELECT	path_name,
			cluster_owner_node,
			is_cluster_shared_volume
	FROM sys.dm_io_cluster_valid_path_names
	WHERE path_name IS NOT NULL'
END
ELSE
BEGIN
	SELECT	CAST(DriveName AS NVARCHAR(256)) AS path_name,
			CAST(NULL AS NVARCHAR(128)) AS cluster_owner_node,
			CAST(NULL AS BIT) AS is_cluster_shared_volume
	FROM sys.dm_io_cluster_shared_drives
	WHERE DriveName IS NOT NULL
END
