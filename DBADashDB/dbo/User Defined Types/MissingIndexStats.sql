/*  The MissingIndexes collection's suggestions, as SQLMissingIndexes.sql returns them - columns bind by position */
CREATE TYPE dbo.MissingIndexStats AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    schema_name NVARCHAR(128) NULL,
    object_name NVARCHAR(128) NULL,
    index_handle INT NOT NULL,
    equality_columns NVARCHAR(4000) NULL,
    inequality_columns NVARCHAR(4000) NULL,
    included_columns NVARCHAR(4000) NULL,
    unique_compiles BIGINT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    last_user_seek DATETIME NULL,
    last_user_scan DATETIME NULL,
    avg_total_user_cost FLOAT NULL,
    avg_user_impact FLOAT NULL,
    sqlserver_start_time DATETIME NULL
);
