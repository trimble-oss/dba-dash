CREATE PROC dbo.IndexUsage_Del (
    @InstanceID INT = NULL, /* NULL for every instance - the daily purge */
    @DaysToKeep INT
)
AS
/*
    Removes the IndexUsage collection's current state that is no longer needed - dbo.IndexUsageDaily is partitioned, and
    purged with the other partitioned tables:
      - databases not collected for @DaysToKeep days - excluded by the connection's IndexDatabases, dropped, or the
        collection disabled - with their indexes' usage.
      - the usage of an index that is gone: not sent for @DaysToKeep days, and not among the database's indexes in an
        IndexDefinitions collection since.  An unused index isn't sent either, so without index definitions to say it is
        gone, its usage is kept with the database's.
    @DaysToKeep = 0 with an instance removes all of the instance's, its daily history included, before the instance is
    deleted (dbo.Instance_Del).

    A database at a time, as dbo.IndexUsage_Upd locks it.
*/
SET NOCOUNT ON
SET XACT_ABORT ON
DECLARE @MaxDate DATETIME2(2) = CASE WHEN @DaysToKeep = 0 THEN '30000101' ELSE DATEADD(d, -@DaysToKeep, SYSUTCDATETIME()) END

IF @DaysToKeep = 0 AND @InstanceID IS NULL
BEGIN
    RAISERROR('@DaysToKeep = 0 removes everything: give an instance', 16, 1)
    RETURN
END

DECLARE @DB TABLE (InstanceID INT NOT NULL, DatabaseID INT NOT NULL, IsStale BIT NOT NULL, PRIMARY KEY (InstanceID, DatabaseID))

INSERT INTO @DB (InstanceID, DatabaseID, IsStale)
SELECT InstanceID, DatabaseID, CASE WHEN SnapshotDate < @MaxDate THEN 1 ELSE 0 END
FROM dbo.IndexUsageDatabases
WHERE (InstanceID = @InstanceID OR @InstanceID IS NULL)
OPTION (RECOMPILE)

DECLARE @DelInstanceID INT, @DatabaseID INT, @IsStale BIT

DECLARE cDel CURSOR FAST_FORWARD LOCAL FOR
    SELECT InstanceID, DatabaseID, IsStale
    FROM @DB

OPEN cDel
FETCH NEXT FROM cDel INTO @DelInstanceID, @DatabaseID, @IsStale
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRAN

    /*  Locked as dbo.IndexUsage_Upd locks it, before its indexes, and checked again: one collected since it was picked - an
        import committed in between - is kept */
    SET @IsStale = NULL

    SELECT @IsStale = CASE WHEN SnapshotDate < @MaxDate THEN 1 ELSE 0 END
    FROM dbo.IndexUsageDatabases WITH (UPDLOCK, HOLDLOCK)
    WHERE InstanceID = @DelInstanceID
    AND DatabaseID = @DatabaseID

    IF @IsStale = 1
    BEGIN
        DELETE dbo.IndexUsageStats
        WHERE InstanceID = @DelInstanceID
        AND DatabaseID = @DatabaseID

        DELETE dbo.IndexUsageDatabases
        WHERE InstanceID = @DelInstanceID
        AND DatabaseID = @DatabaseID
    END
    ELSE IF @IsStale = 0
    BEGIN
        DELETE U
        FROM dbo.IndexUsageStats U
        JOIN dbo.IndexDefinitionDatabases DD ON DD.InstanceID = U.InstanceID AND DD.DatabaseID = U.DatabaseID
        WHERE U.InstanceID = @DelInstanceID
        AND U.DatabaseID = @DatabaseID
        AND U.SnapshotDate < @MaxDate
        AND DD.CollectedDate > U.SnapshotDate
        AND NOT EXISTS (SELECT 1
                        FROM dbo.IndexDefinitions I
                        WHERE I.InstanceID = U.InstanceID
                        AND I.DatabaseID = U.DatabaseID
                        AND I.object_id = U.object_id
                        AND I.index_id = U.index_id)
    END

    COMMIT

    FETCH NEXT FROM cDel INTO @DelInstanceID, @DatabaseID, @IsStale
END
CLOSE cDel
DEALLOCATE cDel

IF @DaysToKeep = 0
BEGIN
    DELETE dbo.IndexUsageDaily
    WHERE InstanceID = @InstanceID
END
