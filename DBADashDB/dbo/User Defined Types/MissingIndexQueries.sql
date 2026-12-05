/*  The queries that wanted each suggestion (SQL 2019 and later), as SQLMissingIndexes.sql returns them - columns bind by position */
CREATE TYPE dbo.MissingIndexQueries AS TABLE (
    index_handle INT NOT NULL,
    query_hash BINARY(8) NOT NULL,
    query_plan_hash BINARY(8) NOT NULL,
    user_seeks BIGINT NOT NULL,
    user_scans BIGINT NOT NULL,
    last_user_seek DATETIME NULL,
    last_user_scan DATETIME NULL,
    avg_total_user_cost FLOAT NULL,
    avg_user_impact FLOAT NULL
);
