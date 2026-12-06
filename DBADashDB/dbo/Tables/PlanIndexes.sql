/*
    The indexes query stats plans read, one row per database, table and index, however many plans read it.  Which
    plans did, and how, is dbo.QueryStatsPlanIndexes - so the queries using an index, and those naming it in a hint,
    can be found from the index.

    Named as the plan names an index - unquoted - which is how the IndexDefinitions collection names it too
    (dbo.IndexDefinitions SchemaName, ObjectName and IndexName), so the two are matched by name.  An index renamed
    since its plans were captured is a different row: the old name's goes once no plan refers to it.  The table can
    be an indexed view as well as a table.

    Keyed by instance first, as dbo.MissingIndexes is and for the same reasons: everything done with one is done
    within one instance, an import's locks stay within its range, and deleting an instance is a range delete.

    Rows with nothing referring to them any more are removed by dbo.PurgeQueryStatements, and an instance's go with
    it - see dbo.QueryStats_Del.
*/
CREATE TABLE dbo.PlanIndexes (
    InstanceID INT NOT NULL,
    PlanIndexID INT IDENTITY(1, 1) NOT NULL,
    DatabaseID INT NOT NULL,
    SchemaName sysname NOT NULL,
    TableName sysname NOT NULL,
    IndexName sysname NOT NULL,
    FirstSeen DATETIME2(3) NOT NULL,
    CONSTRAINT PK_PlanIndexes PRIMARY KEY CLUSTERED (InstanceID ASC, PlanIndexID ASC),
    CONSTRAINT FK_PlanIndexes_Instances FOREIGN KEY (InstanceID) REFERENCES dbo.Instances (InstanceID),
    CONSTRAINT FK_PlanIndexes_Databases FOREIGN KEY (DatabaseID) REFERENCES dbo.Databases (DatabaseID)
);
GO
/* An index's identity, and the seek for one index - which is how the index reports look it up */
CREATE UNIQUE NONCLUSTERED INDEX IX_PlanIndexes_InstanceID_DatabaseID_TableName_SchemaName_IndexName
ON dbo.PlanIndexes (InstanceID, DatabaseID, TableName, SchemaName, IndexName);
