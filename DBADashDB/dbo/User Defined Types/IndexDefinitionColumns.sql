/*  The columns of the indexes sent, as SQLIndexDefinitions.sql returns them with the database name the collector puts
    first - columns bind by position */
CREATE TYPE dbo.IndexDefinitionColumns AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    index_column_id INT NOT NULL,
    key_ordinal TINYINT NOT NULL,
    is_descending_key BIT NULL,
    is_included_column BIT NULL,
    column_name NVARCHAR(128) NOT NULL,
    type_name NVARCHAR(128) NULL,
    max_length SMALLINT NULL,
    precision TINYINT NULL,
    scale TINYINT NULL,
    is_nullable BIT NULL,
    is_computed BIT NULL
);
