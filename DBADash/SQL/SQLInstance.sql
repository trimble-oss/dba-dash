DECLARE @ContainedAGName SYSNAME
DECLARE @ContainedAGID UNIQUEIDENTIFIER

/* For SQL 2022+ Get the Contained Availability Group Name */
IF COLUMNPROPERTY(OBJECT_ID('sys.dm_exec_sessions'),'contained_availability_group_id','ColumnID') IS NOT NULL
	AND OBJECT_ID('sys.availability_groups') IS NOT NULL /* AzureDB has contained_availability_group_id column but not sys.availability_groups DMV */
BEGIN
	DECLARE @SQL NVARCHAR(MAX)
	SET @SQL = N'
	SELECT	@ContainedAGName = AG.name,
			@ContainedAGID = S.contained_availability_group_id 
	FROM sys.dm_exec_sessions S 
	JOIN sys.availability_groups AG ON S.contained_availability_group_id = AG.group_id
	WHERE session_id = @@SPID'
	EXEC sp_executesql @SQL,N'@ContainedAGName SYSNAME OUT,@ContainedAGID UNIQUEIDENTIFIER OUT',@ContainedAGName OUT,@ContainedAGID OUT
END 
IF OBJECT_ID('sys.dm_os_host_info') IS NOT NULL
BEGIN
	SELECT host_platform,
		host_distribution,
		host_release,
		host_service_pack_level,
		host_sku,os_language_version,
		@@SERVERNAME AS Instance,
		GETUTCDATE() AS SnapshotDateUTC,
		CAST(SERVERPROPERTY('EditionID') AS BIGINT) AS EditionID,
		ISNULL(CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128)),'') AS ComputerNamePhysicalNetBIOS,
		DB_NAME() AS DBName,
		/* sys.dm_os_host_info exists only on SQL 2017+, where DATABASEPROPERTYEX('CompatibilityLevel') is reliable.
		   The other branches can run on older versions where it returns NULL, so they read compatibility_level from
		   sys.databases (available since SQL 2005) instead. */
		CAST(DATABASEPROPERTYEX(DB_NAME(),'CompatibilityLevel') AS INT) AS ConnectionDBCompatibilityLevel,
		SERVERPROPERTY ('ProductVersion') AS ProductVersion,
		CAST(ROUND(DATEDIFF(s,GETDATE(),GETUTCDATE())/60.0,0) AS INT) AS UTCOffset,
		SERVERPROPERTY('IsHadrEnabled') IsHadrEnabled,
		SERVERPROPERTY('EngineEdition') EngineEdition,
		@ContainedAGID as contained_availability_group_id,
		@ContainedAGName AS contained_availability_group_name,
		ISNULL(CAST(SERVERPROPERTY('MachineName') AS NVARCHAR(128)),'') AS MachineName,
		CASE WHEN DB_ID('rdsadmin') IS NOT NULL AND OBJECT_ID('msdb.dbo.rds_backup_database') IS NOT NULL THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsRDS,
		CASE WHEN DATABASEPROPERTYEX(DB_NAME(),'Updateability') = 'READ_ONLY' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsReadOnlyReplica,
		SERVERPROPERTY('IsClustered') AS IsClustered
	FROM sys.dm_os_host_info
END
ELSE IF OBJECT_ID('sys.dm_os_windows_info') IS NOT NULL
BEGIN
	SELECT 'Windows' AS host_platform,
		NULL AS host_distribution,
		windows_release AS host_release,
		windows_service_pack_level AS host_service_pack_level,
		windows_sku AS host_sku,
		os_language_version,
		@@SERVERNAME AS Instance,
		GETUTCDATE() AS SnapshotDateUTC,
		CAST(SERVERPROPERTY('EditionID') AS BIGINT) AS EditionID,
		ISNULL(CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128)),'') AS ComputerNamePhysicalNetBIOS,
		DB_NAME() AS DBName,
		(SELECT CAST(compatibility_level AS INT) FROM sys.databases WHERE database_id = DB_ID()) AS ConnectionDBCompatibilityLevel,
		SERVERPROPERTY ('ProductVersion') AS ProductVersion,
		CAST(ROUND(DATEDIFF(s,GETDATE(),GETUTCDATE())/60.0,0) AS INT) AS UTCOffset,
		SERVERPROPERTY('IsHadrEnabled') IsHadrEnabled,
		SERVERPROPERTY('EngineEdition') EngineEdition,
		@ContainedAGID as contained_availability_group_id,
		@ContainedAGName AS contained_availability_group_name,
		ISNULL(CAST(SERVERPROPERTY('MachineName') AS NVARCHAR(128)),'') AS MachineName,
		CASE WHEN DB_ID('rdsadmin') IS NOT NULL AND OBJECT_ID('msdb.dbo.rds_backup_database') IS NOT NULL THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsRDS,
		CASE WHEN DATABASEPROPERTYEX(DB_NAME(),'Updateability') = 'READ_ONLY' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsReadOnlyReplica,
		SERVERPROPERTY('IsClustered') AS IsClustered
	FROM sys.dm_os_windows_info
END
ELSE
BEGIN
	SELECT 'Windows' AS host_platform,
		NULL AS host_distribution,
		NULL AS host_release,'' AS host_service_pack_level,
		NULL AS host_sku,
		NULL os_language_version,
		@@SERVERNAME AS Instance,
		GETUTCDATE() AS SnapshotDateUTC,
		CAST(SERVERPROPERTY('EditionID') AS BIGINT) AS EditionID,
		ISNULL(CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128)),'') AS ComputerNamePhysicalNetBIOS,
		DB_NAME() AS DBName,
		(SELECT CAST(compatibility_level AS INT) FROM sys.databases WHERE database_id = DB_ID()) AS ConnectionDBCompatibilityLevel,
		SERVERPROPERTY ('ProductVersion') AS ProductVersion,
		CAST(ROUND(DATEDIFF(s,GETDATE(),GETUTCDATE())/60.0,0) AS INT) AS UTCOffset,
		SERVERPROPERTY('IsHadrEnabled') IsHadrEnabled,
		SERVERPROPERTY('EngineEdition') EngineEdition,
		@ContainedAGID as contained_availability_group_id,
		@ContainedAGName AS contained_availability_group_name,
		ISNULL(CAST(SERVERPROPERTY('MachineName') AS NVARCHAR(128)),'') AS MachineName,
		CASE WHEN DB_ID('rdsadmin') IS NOT NULL AND OBJECT_ID('msdb.dbo.rds_backup_database') IS NOT NULL THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsRDS,
		CASE WHEN DATABASEPROPERTYEX(DB_NAME(),'Updateability') = 'READ_ONLY' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsReadOnlyReplica,
		SERVERPROPERTY('IsClustered') AS IsClustered
END