/*
	The current definition of one table, view or function from the database's schema snapshots - for the
	plan viewer's Tables tab.

	One row when the snapshots have the object.  When they don't, one row with no DDL as long as schema
	snapshots have run for the database, so the caller can tell "not in the snapshot" (a new object, or
	one the snapshot options leave out) from "no snapshots at all" (no rows).  Either way LastValidated
	says when the snapshot was last taken and found current - the definition is as at then.

	SnapshotValidFrom is when the snapshots first saw this definition: the object can have been changed
	since LastValidated, but not between the two.

	Times are UTC.
*/
CREATE PROC dbo.SchemaSnapshotObject_Get
(
	@InstanceID INT,
	@DatabaseName sysname,
	@SchemaName sysname,
	@ObjectName sysname
)
AS
SET NOCOUNT ON

DECLARE @DatabaseID INT

/* A database name can have been dropped and recreated; the most recent is the one meant. */
SELECT @DatabaseID = MAX(DatabaseID)
FROM dbo.Databases
WHERE InstanceID = @InstanceID
AND name = @DatabaseName

IF @DatabaseID IS NULL RETURN

DECLARE @LastValidated DATETIME2(3)

SELECT @LastValidated = MAX(ValidatedDate)
FROM dbo.DDLSnapshots
WHERE DatabaseID = @DatabaseID

IF @LastValidated IS NULL RETURN

SELECT TOP(1) @SchemaName AS RequestedSchemaName,
	@ObjectName AS RequestedObjectName,
	O.SchemaName,
	O.ObjectName,
	OT.TypeDescription,
	H.SnapshotValidFrom,
	@LastValidated AS LastValidated,
	DDL.DDL
FROM (SELECT 1 AS Placeholder) P
OUTER APPLY(SELECT TOP(1) O.ObjectID,
					O.SchemaName,
					O.ObjectName,
					O.ObjectType
			FROM dbo.DBObjects O
			JOIN dbo.DDLHistory H ON H.ObjectID = O.ObjectID AND H.SnapshotValidTo = '9999-12-31 00:00:00.000'
			WHERE O.DatabaseID = @DatabaseID
			AND O.ObjectName = @ObjectName
			AND O.SchemaName = @SchemaName
			AND O.IsActive = 1
			/* Names are unique within a schema, so this only decides between rows the snapshots hold for the same name in error. */
			ORDER BY CASE O.ObjectType WHEN 'U' THEN 1 WHEN 'V' THEN 2 ELSE 3 END
			) O
LEFT JOIN dbo.DDLHistory H ON H.ObjectID = O.ObjectID AND H.SnapshotValidTo = '9999-12-31 00:00:00.000'
LEFT JOIN dbo.DDL ON DDL.DDLID = H.DDLID
LEFT JOIN dbo.ObjectType OT ON OT.ObjectType = O.ObjectType
