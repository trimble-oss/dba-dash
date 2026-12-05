/*
	Missing index suggestions: what the optimizer has wanted since the instance started, and how often.

	Instance wide DMVs, read in one go - no visit to each database - so the cost is the number of suggestions the
	instance holds, which it limits itself.  The database filter is applied by the service, on the database name.

	Result 1 - one row per suggestion, with its group's cumulative statistics.  The repository diffs them against the
	previous collection (dbo.MissingIndexStats_Upd).  The schema and table come from the suggestion's own statement -
	[db].[schema].[table] - with PARSENAME, which takes no locks and needs no access to the database.  Not
	OBJECT_SCHEMA_NAME/OBJECT_NAME: called for each row, they read each database's metadata and wait on its schema
	locks - an index rebuild, say - which would hold up the whole collection.  The statement is always the quoted three
	part name; a row it fails for is left out by the import.  Column lists are as the DMV gives them: "[a], [b]" in
	column id order.

	Result 2 - SQL Server 2019 and later (and Azure): the queries that wanted each suggestion, by query hash, from
	sys.dm_db_missing_index_group_stats_query.  The top @MaxQueriesPerIndex for each by estimated benefit.  Empty, with
	the same columns, on earlier versions.

	Times are converted to UTC.  sqlserver_start_time is only compared with the previous collection's, so it is left as
	the instance gives it.
*/
/*
DECLARE @MaxQueriesPerIndex INT = 10
*/
SET NOCOUNT ON
DECLARE @UTCOffset INT = DATEDIFF(mi,GETDATE(),GETUTCDATE())
DECLARE @sqlserver_start_time DATETIME
SELECT @sqlserver_start_time = sqlserver_start_time
FROM sys.dm_os_sys_info

SELECT	D.name AS database_name,
		PARSENAME(mid.statement,2) AS schema_name,
		PARSENAME(mid.statement,1) AS object_name,
		mid.index_handle,
		mid.equality_columns,
		mid.inequality_columns,
		mid.included_columns,
		migs.unique_compiles,
		migs.user_seeks,
		migs.user_scans,
		DATEADD(mi,@UTCOffset,migs.last_user_seek) AS last_user_seek,
		DATEADD(mi,@UTCOffset,migs.last_user_scan) AS last_user_scan,
		migs.avg_total_user_cost,
		migs.avg_user_impact,
		@sqlserver_start_time AS sqlserver_start_time
FROM sys.dm_db_missing_index_details mid
JOIN sys.dm_db_missing_index_groups mig ON mig.index_handle = mid.index_handle
JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
JOIN sys.databases D ON D.database_id = mid.database_id
WHERE D.name NOT IN('master','model','msdb','tempdb')

IF OBJECT_ID('sys.dm_db_missing_index_group_stats_query') IS NOT NULL
BEGIN
	/* Dynamic SQL so the batch compiles on versions without the DMV */
	EXEC sp_executesql N'
	SELECT	index_handle,
			query_hash,
			query_plan_hash,
			user_seeks,
			user_scans,
			last_user_seek,
			last_user_scan,
			avg_total_user_cost,
			avg_user_impact
	FROM (
		SELECT	mig.index_handle,
				q.query_hash,
				q.query_plan_hash,
				q.user_seeks,
				q.user_scans,
				DATEADD(mi,@UTCOffset,q.last_user_seek) AS last_user_seek,
				DATEADD(mi,@UTCOffset,q.last_user_scan) AS last_user_scan,
				q.avg_total_user_cost,
				q.avg_user_impact,
				ROW_NUMBER() OVER(PARTITION BY mig.index_handle
								ORDER BY (q.user_seeks + q.user_scans) * q.avg_total_user_cost * q.avg_user_impact DESC, q.query_hash) AS rnum
		FROM sys.dm_db_missing_index_group_stats_query q
		JOIN sys.dm_db_missing_index_groups mig ON mig.index_group_handle = q.group_handle
		JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
		JOIN sys.databases D ON D.database_id = mid.database_id
		WHERE D.name NOT IN(''master'',''model'',''msdb'',''tempdb'')
	) T
	WHERE rnum <= @MaxQueriesPerIndex',
	N'@UTCOffset INT, @MaxQueriesPerIndex INT',
	@UTCOffset, @MaxQueriesPerIndex
END
ELSE
BEGIN
	SELECT	CAST(NULL AS INT) AS index_handle,
			CAST(NULL AS BINARY(8)) AS query_hash,
			CAST(NULL AS BINARY(8)) AS query_plan_hash,
			CAST(NULL AS BIGINT) AS user_seeks,
			CAST(NULL AS BIGINT) AS user_scans,
			CAST(NULL AS DATETIME) AS last_user_seek,
			CAST(NULL AS DATETIME) AS last_user_scan,
			CAST(NULL AS FLOAT) AS avg_total_user_cost,
			CAST(NULL AS FLOAT) AS avg_user_impact
	WHERE 1=0
END
