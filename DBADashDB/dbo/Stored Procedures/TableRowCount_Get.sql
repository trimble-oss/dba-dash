CREATE PROC dbo.TableRowCount_Get (
    @InstanceID INT,
    @DatabaseID INT,
    @SchemaName sysname,
    @ObjectName sysname,
    /*  How far back to look.  The table size collection only keeps the larger tables, so a table it doesn't keep is
        looked for over this much of the instance's history before giving up. */
    @Days INT = 31
)
AS
/*
    A table's rows at its latest table size collection, and when that was - for the missing index advice's size
    estimates on the Query Stats report, which has no plan to read the table's cardinality from.  No row when the
    table isn't in the collection: it only keeps tables past a size threshold.
*/
SET NOCOUNT ON;

SELECT TOP (1) TS.row_count,
       TS.SnapshotDate
FROM dbo.DBObjects O
JOIN dbo.TableSize TS ON TS.InstanceID = @InstanceID
                     AND TS.SnapshotDate >= DATEADD(DAY, -@Days, SYSUTCDATETIME())
                     AND TS.DatabaseID = O.DatabaseID
                     AND TS.ObjectID = O.ObjectID
WHERE O.DatabaseID = @DatabaseID
AND O.SchemaName = @SchemaName
AND O.ObjectName = @ObjectName
AND O.ObjectType = 'U'
ORDER BY TS.SnapshotDate DESC;
