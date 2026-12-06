CREATE PROC dbo.DBSpace_Get(
	@InstanceIDs IDs READONLY,
	@DatabaseID INT=NULL,
	@DBName SYSNAME=NULL,
	@InstanceGroupName NVARCHAR(128)=NULL,
	@ShowHidden BIT=1
)
AS
DECLARE @SQL NVARCHAR(MAX)
DECLARE @Grp NVARCHAR(MAX) 
SET @Grp = CASE WHEN @DatabaseID IS NOT NULL OR @DBName IS NOT NULL THEN 'F.Name' 
			WHEN (SELECT COUNT(*) FROM @InstanceIDs) = 1 OR @InstanceGroupName IS NOT NULL THEN 'D.Name'
			ELSE 'I.InstanceGroupName' END 

SET @SQL = N'
SELECT ' + @Grp + ' as Grp,
	SUM(F.size*8)/1024.0 AS AllocatedMB,
	SUM(F.space_used*8)/1024.0 AS UsedMB,
	SUM(F.size*8)/POWER(1024.0,2) AS AllocatedGB,
	SUM(F.space_used*8)/POWER(1024.0,2) AS UsedGB,
	SUM(F.size*8)/POWER(1024.0,3) AS AllocatedTB,
	SUM(F.space_used*8)/POWER(1024.0,3) AS UsedTB,
	SUM(size)/SUM(SUM(size*1.0)) OVER() Pct,
	/* At the database level, the database - to link to its tables - where the name is one database */
	' + CASE WHEN @Grp = 'D.Name' THEN 'CASE WHEN COUNT(DISTINCT D.DatabaseID) = 1 THEN MIN(D.DatabaseID) END' ELSE 'CAST(NULL AS INT)' END + ' AS DatabaseID,
	' + CASE WHEN @Grp = 'D.Name' THEN 'CASE WHEN COUNT(DISTINCT D.DatabaseID) = 1 THEN ''View'' END' ELSE 'CAST(NULL AS VARCHAR(4))' END + ' AS Tables
FROM dbo.Instances I 
JOIN dbo.Databases D ON D.InstanceID = I.InstanceID
JOIN dbo.DBFiles F ON F.DatabaseID = D.DatabaseID
WHERE I.IsActive=1
AND D.IsActive=1
AND F.IsActive=1
AND D.source_database_id IS NULL
' + CASE WHEN NOT EXISTS(SELECT 1 FROM @InstanceIDs) THEN '' ELSE 'AND EXISTS (SELECT 1
			FROM @InstanceIDs T
			WHERE T.ID = I.InstanceID
			)' END + '
' + CASE WHEN @DatabaseID IS NULL THEN '' ELSE 'AND F.DatabaseID = @DatabaseID' END + '
' + CASE WHEN @InstanceGroupName IS NULL THEN '' ELSE 'AND I.InstanceGroupName = @InstanceGroupName' END + '
' + CASE WHEN @DBName IS NULL THEN '' ELSE 'AND D.Name = @DBName' END + '
' + CASE WHEN @ShowHidden=1 THEN '' ELSE 'AND I.ShowInSummary=1' END + '
GROUP BY ' + @Grp + '
ORDER BY AllocatedGB DESC'

EXEC sp_executesql @SQL,N'@InstanceIDs IDs READONLY,@DatabaseID INT,@DBName SYSNAME,@InstanceGroupName NVARCHAR(128)',@InstanceIDs,@DatabaseID,@DBName,@InstanceGroupName
GO
