/*  The indexes of each database whose definitions are sent, as SQLIndexDefinitions.sql returns them with the database name
    the collector puts first - columns bind by position */
CREATE TYPE dbo.IndexDefinitions AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    schema_name NVARCHAR(128) NOT NULL,
    object_name NVARCHAR(128) NOT NULL,
    object_type CHAR(2) NOT NULL,
    index_name NVARCHAR(128) NULL,
    type TINYINT NOT NULL,
    is_unique BIT NULL,
    is_primary_key BIT NULL,
    is_unique_constraint BIT NULL,
    is_disabled BIT NULL,
    is_hypothetical BIT NULL,
    has_filter BIT NULL,
    filter_definition NVARCHAR(MAX) NULL,
    fill_factor TINYINT NULL,
    is_padded BIT NULL,
    allow_row_locks BIT NULL,
    allow_page_locks BIT NULL,
    ignore_dup_key BIT NULL,
    data_compression NVARCHAR(60) NULL,
    partition_count INT NULL,
    row_count BIGINT NULL,
    used_pages BIGINT NULL,
    reserved_pages BIGINT NULL
);
