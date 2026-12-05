CREATE PROC dbo.MissingIndexStats_Del (
    @InstanceID INT = NULL, /* NULL for every instance - the daily purge */
    @DaysToKeep INT,
    @BatchSize INT = 500000
)
AS
/*
    Removes the MissingIndexes collection's data.

    The daily history is partitioned and aged out by partition switching for every instance (dbo.PurgeData).  This
    removes it row by row for one instance - @DaysToKeep = 0 removes all of it, with the instance's current statistics
    and queries, before the instance is deleted (dbo.Instance_Del).

    For every instance, or one: suggestions no longer suggested since before @DaysToKeep, with no daily history left,
    are removed from dbo.MissingIndexStats - which releases them from dbo.MissingIndexes, removed by
    dbo.PurgeQueryStatements once no plan wants them either.
*/
SET NOCOUNT ON
DECLARE @MaxDate DATETIME2(2) = CASE WHEN @DaysToKeep = 0 THEN '30000101' ELSE DATEADD(d, -@DaysToKeep, SYSUTCDATETIME()) END

IF @InstanceID IS NOT NULL
BEGIN
    WHILE 1 = 1
    BEGIN
        DELETE TOP (@BatchSize)
        FROM dbo.MissingIndexStatsDaily
        WHERE InstanceID = @InstanceID
        AND SnapshotDate < @MaxDate
        OPTION (RECOMPILE)

        IF @@ROWCOUNT < @BatchSize
            BREAK
    END
END

IF @DaysToKeep = 0 AND @InstanceID IS NOT NULL
BEGIN
    DELETE dbo.MissingIndexQueries
    WHERE InstanceID = @InstanceID

    DELETE dbo.MissingIndexStats
    WHERE InstanceID = @InstanceID
END
ELSE
BEGIN
    DELETE S
    FROM dbo.MissingIndexStats S
    WHERE (S.InstanceID = @InstanceID OR @InstanceID IS NULL)
    AND S.IsCurrent = 0
    AND S.SnapshotDate < @MaxDate
    /*  Its latest day gone, and with it every earlier one: a seek on the whole key, where looking for any day of the
        suggestion would read the instance's history */
    AND NOT EXISTS (SELECT 1
                    FROM dbo.MissingIndexStatsDaily D
                    WHERE D.InstanceID = S.InstanceID
                    AND D.SnapshotDate = S.LastActivityDate
                    AND D.MissingIndexID = S.MissingIndexID)
    AND NOT EXISTS (SELECT 1
                    FROM dbo.MissingIndexQueries Q
                    WHERE Q.InstanceID = S.InstanceID
                    AND Q.MissingIndexID = S.MissingIndexID)
    OPTION (RECOMPILE)
END
