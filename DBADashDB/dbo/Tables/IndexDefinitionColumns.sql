/*
    The columns of each index in dbo.IndexDefinitions: key columns (key_ordinal from 1) and included columns
    (is_included_column), with each column's type - for how wide an index is.  Rewritten with the indexes when a database's
    definitions change.
*/
CREATE TABLE dbo.IndexDefinitionColumns (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    index_column_id INT NOT NULL,
    key_ordinal TINYINT NOT NULL,
    is_descending_key BIT NOT NULL,
    is_included_column BIT NOT NULL,
    ColumnName NVARCHAR(128) NOT NULL,
    TypeName NVARCHAR(128) NULL,
    max_length SMALLINT NULL,
    precision TINYINT NULL,
    scale TINYINT NULL,
    is_nullable BIT NULL,
    is_computed BIT NULL,
    CONSTRAINT PK_IndexDefinitionColumns PRIMARY KEY CLUSTERED (InstanceID, DatabaseID, object_id, index_id, index_column_id) WITH (DATA_COMPRESSION = PAGE),
    CONSTRAINT FK_IndexDefinitionColumns_IndexDefinitions FOREIGN KEY (InstanceID, DatabaseID, object_id, index_id) REFERENCES dbo.IndexDefinitions (InstanceID, DatabaseID, object_id, index_id)
);
