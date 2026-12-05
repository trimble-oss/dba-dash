/*  When the IndexUsage collection ran, as SQLIndexUsage.sql returns it - one row.  Columns bind by position. */
CREATE TYPE dbo.IndexUsageCollection AS TABLE (
    collected_local DATETIME NOT NULL,
    utc_offset INT NOT NULL,
    sqlserver_start_time DATETIME NULL,
    since_local DATETIME NULL
);
