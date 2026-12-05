/*  The usage of each index, as SQLIndexUsage.sql returns it.  Times local to the instance.  Columns bind by position. */
CREATE TYPE dbo.IndexUsage AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    user_lookups BIGINT NOT NULL,
    user_updates BIGINT NOT NULL,
    last_user_seek DATETIME NULL,
    last_user_scan DATETIME NULL,
    last_user_lookup DATETIME NULL,
    last_user_update DATETIME NULL
);
