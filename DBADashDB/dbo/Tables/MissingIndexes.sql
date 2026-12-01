/*
    The indexes SQL Server said it wanted, one row per database, table and set of columns, however many plans
    wanted it.  Which plans did is dbo.QueryStatsPlanMissingIndexes, so the queries wanting an index on a table can
    be found from the table, and their work in any window summed from the query stats behind those plans.

    In the form sys.dm_db_missing_index_details gives a suggestion: the schema and table unquoted, and each column
    list as "[a], [b]" in column id order.  So a suggestion read from a plan, and one collected later from the DMVs,
    is the same row when it is the same index.  ColumnsHash is the three lists together, to look a suggestion up by:
    computed here, so whatever writes a suggestion can't hash it differently.

    Keyed by instance first.  Everything done with a suggestion is done within one instance - a database, and so a
    suggestion, belongs to one - so an instance's suggestions are one range of the table: the reports read them
    together, an import's locks stay within them, and deleting an instance is a range delete.  The id is unique on
    its own, but always used with the instance - see dbo.QueryStatsPlanMissingIndexes, which carries both.

    Rows with nothing referring to them any more are removed by dbo.PurgeQueryStatements, and an instance's go with
    it - see dbo.QueryStats_Del.
*/
CREATE TABLE dbo.MissingIndexes (
    InstanceID INT NOT NULL,
    MissingIndexID INT IDENTITY(1, 1) NOT NULL,
    DatabaseID INT NOT NULL,
    SchemaName sysname NOT NULL,
    TableName sysname NOT NULL,
    EqualityColumns NVARCHAR(4000) NULL,
    InequalityColumns NVARCHAR(4000) NULL,
    IncludedColumns NVARCHAR(4000) NULL,
    /*  The lists can't be confused with one another: a ] inside a bracketed name is always doubled, so no list ends
        in a lone ] followed by the separator but where a column ends.  The first as NVARCHAR(MAX): CONCAT with no MAX
        argument stops at 4,000 characters, and the three lists together can be longer - two suggestions that only
        differ past that point would hash the same and be merged. */
    ColumnsHash AS CONVERT(BINARY(32), HASHBYTES('SHA2_256', CONCAT(CONVERT(NVARCHAR(MAX), EqualityColumns), N'|', InequalityColumns, N'|', IncludedColumns))) PERSISTED NOT NULL,
    FirstSeen DATETIME2(3) NOT NULL,
    CONSTRAINT PK_MissingIndexes PRIMARY KEY CLUSTERED (InstanceID ASC, MissingIndexID ASC),
    CONSTRAINT FK_MissingIndexes_Instances FOREIGN KEY (InstanceID) REFERENCES dbo.Instances (InstanceID),
    CONSTRAINT FK_MissingIndexes_Databases FOREIGN KEY (DatabaseID) REFERENCES dbo.Databases (DatabaseID)
);
GO
/* A suggestion's identity, and the seek for every suggestion on a database or one table */
CREATE UNIQUE NONCLUSTERED INDEX IX_MissingIndexes_InstanceID_DatabaseID_TableName_SchemaName_ColumnsHash
ON dbo.MissingIndexes (InstanceID, DatabaseID, TableName, SchemaName, ColumnsHash);
