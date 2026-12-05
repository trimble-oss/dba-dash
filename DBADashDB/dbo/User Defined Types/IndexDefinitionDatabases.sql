/*  How the IndexDefinitions collection went for each database it visited - see IndexDefinitionTables.NewDatabasesTable.
    Columns bind by position.  status: 0 collected, 1 unchanged since last sent, 2 too many indexes, 3 error. */
CREATE TYPE dbo.IndexDefinitionDatabases AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    status TINYINT NOT NULL,
    status_message NVARCHAR(MAX) NULL,
    index_count INT NULL,
    definition_hash BINARY(32) NULL,
    duration_ms INT NULL
);
