/*
	Index usage: how often each index has been read and written since its counters started - the instance's start, or
	the database coming online - from sys.dm_db_index_usage_stats.

	Instance wide, read in one go - no visit to each database, no locks - so the cost is the number of indexes used
	since the instance started.  The database filter is applied by the service, on the database name, which also leaves
	out the rows that haven't changed since the previous collection - see IndexUsageTables.

	Result 1 - one row: the time here (for the next collection's "changed since"), the offset to UTC and when the
	instance started.  The start time is only compared with the previous collection's, so it is left as the instance
	gives it.
	Result 2 - the databases whose usage is collected, with create_date: a database restored or created again starts
	its counters again.  all_rows is set by the service: 0 when only the rows changed since the previous collection
	were sent - every row is sent once a day as well.
	Result 3 - the usage of each index: user reads (seeks, scans, lookups) and writes (updates).  Times are local to the
	instance, as the DMV gives them, so the service can compare them with result 1's: the repository converts them.
	System reads - statistics updates, DBCC - aren't usage.  Catalog tables (object_id 100 and under) are left out.

	An index that has never been read or written since its counters started has no row.
*/
SET NOCOUNT ON

SELECT	GETDATE() AS collected_local,
		DATEDIFF(mi,GETDATE(),GETUTCDATE()) AS utc_offset,
		sqlserver_start_time,
		CAST(NULL AS DATETIME) AS since_local
FROM sys.dm_os_sys_info

SELECT	D.name AS database_name,
		D.create_date,
		CAST(1 AS BIT) AS all_rows
FROM sys.databases D
WHERE D.state = 0
AND D.source_database_id IS NULL
AND D.name NOT IN('master','model','msdb','tempdb')

SELECT	D.name AS database_name,
		U.object_id,
		U.index_id,
		U.user_seeks,
		U.user_scans,
		U.user_lookups,
		U.user_updates,
		U.last_user_seek,
		U.last_user_scan,
		U.last_user_lookup,
		U.last_user_update
FROM sys.dm_db_index_usage_stats U
JOIN sys.databases D ON D.database_id = U.database_id
WHERE D.state = 0
AND D.source_database_id IS NULL
AND D.name NOT IN('master','model','msdb','tempdb')
AND U.object_id > 100
