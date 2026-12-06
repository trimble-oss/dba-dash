CREATE PROC dbo.TableSize_Get(
	@InstanceIDs IDs READONLY,
	@GrowthDays INT=30,
	@Top INT = 1000,
	@DatabaseID INT
)
AS
/*
	The largest tables, from one of two collections for each database:

	  Table Size         - the TableSize collection, where it has a snapshot of the database in the last @GrowthDays: its
	                       latest snapshot, with growth worked out from the earliest in the period.  Tables under the
	                       collection's size threshold aren't collected.
	  Index definitions  - otherwise the IndexDefinitions collection, which has the size of every index: its index sizes
	                       added up by table.  Current state only, so no growth.  Data is the heap or clustered index,
	                       Index the other indexes - the TableSize collection counts the LOB and row overflow pages of
	                       the other indexes as data, so the split can differ a little where they have any.

	Indexes is how many indexes the IndexDefinitions collection has for the table, to drill down to (dbo.TableIndexes_Get).
*/
SET NOCOUNT ON
DECLARE @MinSnapshotDate DATETIME2
SELECT @MinSnapshotDate = DATEADD(d,-@GrowthDays,SYSUTCDATETIME());

CREATE TABLE #Size(
	InstanceID INT NOT NULL,
	DatabaseID INT NOT NULL,
	ObjectID BIGINT NULL,
	object_id INT NOT NULL,
	SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
	ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
	SnapshotDate DATETIME2 NULL,
	row_count BIGINT NULL,
	reserved_pages BIGINT NULL,
	used_pages BIGINT NULL,
	data_pages BIGINT NULL,
	index_pages BIGINT NULL,
	Avg_Rows_Per_Day DECIMAL(38,6) NULL,
	Avg_KB_Per_Day DECIMAL(38,6) NULL,
	CalcDays DECIMAL(38,6) NULL,
	Indexes INT NULL,
	Source VARCHAR(20) COLLATE DATABASE_DEFAULT NOT NULL
);

WITH T AS (
	SELECT	TS.InstanceID,
			TS.[SnapshotDate],
			TS.DatabaseID,
			TS.ObjectID,
			TS.[row_count],
			TS.[reserved_pages],
			TS.[used_pages],
			TS.[data_pages],
			TS.index_pages,
			RANK() OVER(PARTITION BY TS.ObjectID ORDER BY TS.SnapshotDate DESC) Latest,
			RANK() OVER(PARTITION BY TS.ObjectID ORDER BY TS.SnapshotDate ASC) Oldest
	FROM dbo.TableSize TS
	WHERE EXISTS(SELECT 1
				FROM @InstanceIDs T
				WHERE T.ID = TS.InstanceID
				)
	AND TS.SnapshotDate>=@MinSnapshotDate
	AND (TS.DatabaseID = @DatabaseID OR @DatabaseID IS NULL)

)
INSERT INTO #Size(InstanceID, DatabaseID, ObjectID, object_id, SchemaName, ObjectName, SnapshotDate, row_count, reserved_pages, used_pages, data_pages, index_pages, Avg_Rows_Per_Day, Avg_KB_Per_Day, CalcDays, Source)
SELECT Latest.InstanceID,
	Latest.DatabaseID,
	Latest.ObjectID,
	O.object_id,
	O.SchemaName,
	O.ObjectName,
	Latest.[SnapshotDate],
	Latest.row_count,
	Latest.reserved_pages,
	Latest.used_pages,
	Latest.data_pages,
	Latest.index_pages,
	(Latest.row_count - Oldest.row_count)*1440.0 / NULLIF(DATEDIFF(mi,Oldest.SnapshotDate,Latest.SnapshotDate),0) AS Avg_Rows_Per_Day,
	(Latest.used_pages - Oldest.used_pages)*8*1440.0 / NULLIF(DATEDIFF(mi,Oldest.SnapshotDate,Latest.SnapshotDate),0) AS Avg_KB_Per_Day,
	NULLIF(DATEDIFF(mi,Oldest.SnapshotDate,Latest.SnapshotDate),0)/1440.0 AS CalcDays,
	'Table Size'
FROM T Latest
JOIN dbo.DBObjects O ON Latest.ObjectID = O.ObjectID AND O.DatabaseID = Latest.DatabaseID
LEFT HASH JOIN T Oldest ON Latest.InstanceID = Oldest.InstanceID AND Latest.DatabaseID = Oldest.DatabaseID AND Latest.ObjectID = Oldest.ObjectID AND Oldest.Oldest = 1
WHERE Latest.Latest = 1
AND O.IsActive=1
OPTION(RECOMPILE);

/* The databases the TableSize collection doesn't have, from their index definitions */
INSERT INTO #Size(InstanceID, DatabaseID, object_id, SchemaName, ObjectName, SnapshotDate, row_count, reserved_pages, used_pages, data_pages, index_pages, Indexes, Source)
SELECT DD.InstanceID,
	DD.DatabaseID,
	S.object_id,
	S.SchemaName,
	S.ObjectName,
	DD.CollectedDate,
	S.row_count,
	S.reserved_pages,
	S.used_pages,
	S.data_pages,
	S.used_pages - S.data_pages,
	S.Indexes,
	'Index definitions'
FROM @InstanceIDs Inst
JOIN dbo.IndexDefinitionDatabases DD WITH (FORCESEEK) ON DD.InstanceID = Inst.ID
/* TOP keeps the apply correlated, a seek per database: without it the grouping is moved above a join, which can't seek */
CROSS APPLY (SELECT TOP (2147483647) I.object_id,
					SchemaName = MAX(I.SchemaName),
					ObjectName = MAX(I.ObjectName),
					row_count = SUM(CASE WHEN I.index_id < 2 THEN I.row_count ELSE 0 END),
					reserved_pages = SUM(I.reserved_pages),
					used_pages = SUM(I.used_pages),
					data_pages = SUM(CASE WHEN I.index_id < 2 THEN I.used_pages ELSE 0 END),
					Indexes = SUM(CASE WHEN I.index_id > 0 THEN 1 ELSE 0 END)
			FROM dbo.IndexDefinitions I WITH (FORCESEEK)
			WHERE I.InstanceID = DD.InstanceID
			AND I.DatabaseID = DD.DatabaseID
			AND I.ObjectType = 'U'
			GROUP BY I.object_id) S
WHERE DD.CollectedDate IS NOT NULL
AND (DD.DatabaseID = @DatabaseID OR @DatabaseID IS NULL)
AND NOT EXISTS(SELECT 1
				FROM #Size TS
				WHERE TS.DatabaseID = DD.DatabaseID
				)
OPTION(RECOMPILE);

/* The largest first - then, for those only, the table's ObjectID for its history and its index count */
SELECT ObjectID = ISNULL(S.ObjectID, O.ObjectID),
	S.InstanceID,
	I.InstanceDisplayName AS Instance,
	S.[SnapshotDate],
	ISNULL(SSD.Status,3) AS SnapshotStatus,
	D.name AS [DB],
	S.SchemaName,
	S.ObjectName,
	S.row_count AS [Rows],
	S.reserved_pages*8 AS Reserved_KB,
	S.used_pages*8 as Used_KB,
	S.data_pages*8 Data_KB,
	S.index_pages*8 aS Index_KB,
	S.Avg_Rows_Per_Day,
	S.Avg_KB_Per_Day,
	S.CalcDays,
	S.DatabaseID,
	S.object_id,
	S.Source,
	Indexes = CASE WHEN S.Source = 'Table Size' THEN IX.Indexes ELSE S.Indexes END
FROM (SELECT TOP(@Top) S.*
		FROM #Size S
		JOIN dbo.Instances Inst ON Inst.InstanceID = S.InstanceID
		JOIN dbo.Databases DB ON DB.DatabaseID = S.DatabaseID
		WHERE DB.IsActive=1
		AND Inst.IsActive=1
		ORDER BY S.reserved_pages DESC
		) S
JOIN dbo.Instances I ON I.InstanceID = S.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = S.DatabaseID
LEFT JOIN dbo.CollectionDatesStatus SSD ON SSD.InstanceID = S.InstanceID AND SSD.Reference = CASE WHEN S.Source = 'Table Size' THEN 'TableSize' ELSE 'IndexDefinitions' END
/* From the index sizes: the table's ObjectID where another collection has it */
OUTER APPLY (SELECT TOP(1) DBO.ObjectID
			FROM dbo.DBObjects DBO
			WHERE S.ObjectID IS NULL
			AND DBO.DatabaseID = S.DatabaseID
			AND DBO.object_id = S.object_id
			AND DBO.ObjectType = 'U'
			AND DBO.SchemaName = S.SchemaName
			AND DBO.ObjectName = S.ObjectName
			ORDER BY DBO.IsActive DESC, DBO.ObjectID DESC) O
/* From the TableSize collection: the table's indexes, NULL where the IndexDefinitions collection hasn't got it */
OUTER APPLY (SELECT Indexes = CASE WHEN COUNT(*) > 0 THEN SUM(CASE WHEN IDX.index_id > 0 THEN 1 ELSE 0 END) END
			FROM dbo.IndexDefinitions IDX
			WHERE S.Source = 'Table Size'
			AND IDX.InstanceID = S.InstanceID
			AND IDX.DatabaseID = S.DatabaseID
			AND IDX.object_id = S.object_id) IX
ORDER BY S.reserved_pages DESC
OPTION(RECOMPILE)
