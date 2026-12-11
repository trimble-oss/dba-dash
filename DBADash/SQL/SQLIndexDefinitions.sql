/*
	The indexes of one database: what each is - its keys, included columns, filter and options - and how big it is.  Run
	in the database, once for each the IndexDefinitions collection visits - see IndexDefinitionCollector, which loops over
	the databases, limits how many and for how long, and sends a database's definitions only when they have changed.

	Result 1 - the number of indexes, counted first and cheaply.  A database with more than @MaxIndexes returns nothing
	else: it is skipped, and reported as skipped.
	Result 2 - one row per index of each user table and indexed view, heaps included (index_id 0) for their size.
	Result 3 - the columns of each index: key columns by key_ordinal, included columns with is_included_column, and each
	column's type - for how wide an index is.

	Catalog views only, plus sys.dm_db_partition_stats for sizes.  SQL Server 2008 and later (filtered indexes).  The
	collector sets LOCK_TIMEOUT, so a schema lock held by an index rebuild skips the database rather than holding up the
	collection.
*/
/*
DECLARE @MaxIndexes INT = 20000
*/
SET NOCOUNT ON

DECLARE @IndexCount INT
SELECT @IndexCount = COUNT(*)
FROM sys.indexes I
JOIN sys.objects O ON O.object_id = I.object_id
WHERE O.is_ms_shipped = 0
AND O.type IN ('U','V')

SELECT @IndexCount AS index_count

IF @IndexCount > @MaxIndexes
BEGIN
	RETURN
END

SELECT	I.object_id,
		I.index_id,
		S.name AS schema_name,
		O.name AS object_name,
		O.type AS object_type,
		I.name AS index_name,
		I.type,
		I.is_unique,
		I.is_primary_key,
		I.is_unique_constraint,
		I.is_disabled,
		I.is_hypothetical,
		I.has_filter,
		I.filter_definition,
		I.fill_factor,
		I.is_padded,
		I.allow_row_locks,
		I.allow_page_locks,
		I.ignore_dup_key,
		P.data_compression,
		ISNULL(P.partition_count,0) AS partition_count,
		ISNULL(PS.row_count,0) AS row_count,
		ISNULL(PS.used_pages,0) AS used_pages,
		ISNULL(PS.reserved_pages,0) AS reserved_pages,
		/*	sys.dm_db_index_usage_stats doesn't count the use of a memory-optimized table's indexes.  The property is
			SQL 2014+: NULL before, as for any property OBJECTPROPERTY doesn't know. */
		CAST(ISNULL(OBJECTPROPERTY(I.object_id,'TableIsMemoryOptimized'),0) AS BIT) AS is_memory_optimized
FROM sys.indexes I
JOIN sys.objects O ON O.object_id = I.object_id
JOIN sys.schemas S ON S.schema_id = O.schema_id
/*	Each read once for the database and grouped, rather than for each index.  Compression is by partition: the one
	compression of them all, or MIXED. */
LEFT JOIN (	SELECT	SP.object_id,
					SP.index_id,
					partition_count = COUNT(*),
					data_compression = CASE WHEN MIN(SP.data_compression_desc) = MAX(SP.data_compression_desc) THEN MIN(SP.data_compression_desc) ELSE N'MIXED' END
			FROM sys.partitions SP
			GROUP BY SP.object_id, SP.index_id
		) P ON P.object_id = I.object_id AND P.index_id = I.index_id
LEFT JOIN (	SELECT	DPS.object_id,
					DPS.index_id,
					row_count = SUM(DPS.row_count),
					used_pages = SUM(DPS.used_page_count),
					reserved_pages = SUM(DPS.reserved_page_count)
			FROM sys.dm_db_partition_stats DPS
			GROUP BY DPS.object_id, DPS.index_id
		) PS ON PS.object_id = I.object_id AND PS.index_id = I.index_id
WHERE O.is_ms_shipped = 0
AND O.type IN ('U','V')

SELECT	IC.object_id,
		IC.index_id,
		IC.index_column_id,
		IC.key_ordinal,
		IC.is_descending_key,
		IC.is_included_column,
		C.name AS column_name,
		/* An alias type as the type it is of - nvarchar, not a user defined name.  sysname is its own. */
		CASE WHEN T.is_user_defined = 1 AND T.is_assembly_type = 0 THEN TYPE_NAME(T.system_type_id) ELSE T.name END AS type_name,
		C.max_length,
		C.precision,
		C.scale,
		C.is_nullable,
		C.is_computed
FROM sys.index_columns IC
JOIN sys.objects O ON O.object_id = IC.object_id
JOIN sys.columns C ON C.object_id = IC.object_id AND C.column_id = IC.column_id
JOIN sys.types T ON T.user_type_id = C.user_type_id
WHERE O.is_ms_shipped = 0
AND O.type IN ('U','V')
