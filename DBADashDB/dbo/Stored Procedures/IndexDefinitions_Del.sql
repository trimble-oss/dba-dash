CREATE PROC dbo.IndexDefinitions_Del (
    @InstanceID INT = NULL, /* NULL for every instance - the daily purge */
    @DaysToKeep INT
)
AS
/*
    Removes the IndexDefinitions collection's data for databases it no longer visits: not visited for @DaysToKeep days -
    excluded by the connection's IndexDatabases, dropped, or the collection disabled.  @DaysToKeep = 0 with an instance
    removes all of the instance's, before the instance is deleted (dbo.Instance_Del).

    A database at a time, columns then indexes then the database's row, as the foreign keys need.  The candidates are
    found on dbo.IndexDefinitionDatabases, a row per database, and each removed with seeks on its key.
*/
SET NOCOUNT ON
SET XACT_ABORT ON
DECLARE @MaxDate DATETIME2(2) = CASE WHEN @DaysToKeep = 0 THEN '30000101' ELSE DATEADD(d, -@DaysToKeep, SYSUTCDATETIME()) END

IF @DaysToKeep = 0 AND @InstanceID IS NULL
BEGIN
    RAISERROR('@DaysToKeep = 0 removes everything: give an instance', 16, 1)
    RETURN
END

DECLARE @Del TABLE (InstanceID INT NOT NULL, DatabaseID INT NOT NULL, PRIMARY KEY (InstanceID, DatabaseID))

INSERT INTO @Del (InstanceID, DatabaseID)
SELECT InstanceID, DatabaseID
FROM dbo.IndexDefinitionDatabases
WHERE (InstanceID = @InstanceID OR @InstanceID IS NULL)
AND SnapshotDate < @MaxDate
OPTION (RECOMPILE)

DECLARE @DelInstanceID INT, @DatabaseID INT

DECLARE cDel CURSOR FAST_FORWARD LOCAL FOR
    SELECT InstanceID, DatabaseID
    FROM @Del

OPEN cDel
FETCH NEXT FROM cDel INTO @DelInstanceID, @DatabaseID
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRAN

    /*  Locked as dbo.IndexDefinitions_Upd locks it, and checked again: one visited since it was picked - an import
        committed in between - is kept */
    IF EXISTS (SELECT 1
               FROM dbo.IndexDefinitionDatabases WITH (UPDLOCK, HOLDLOCK)
               WHERE InstanceID = @DelInstanceID
               AND DatabaseID = @DatabaseID
               AND SnapshotDate < @MaxDate)
    BEGIN
        DELETE dbo.IndexDefinitionColumns
        WHERE InstanceID = @DelInstanceID
        AND DatabaseID = @DatabaseID

        DELETE dbo.IndexDefinitions
        WHERE InstanceID = @DelInstanceID
        AND DatabaseID = @DatabaseID

        DELETE dbo.IndexDefinitionDatabases
        WHERE InstanceID = @DelInstanceID
        AND DatabaseID = @DatabaseID
    END

    COMMIT

    FETCH NEXT FROM cDel INTO @DelInstanceID, @DatabaseID
END
CLOSE cDel
DEALLOCATE cDel
