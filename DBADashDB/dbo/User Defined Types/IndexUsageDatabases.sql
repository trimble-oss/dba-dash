/*  The databases whose usage the IndexUsage collection sent, as SQLIndexUsage.sql returns them.  all_rows: 0 when only the
    rows changed since the previous collection were sent.  Columns bind by position. */
CREATE TYPE dbo.IndexUsageDatabases AS TABLE (
    database_name NVARCHAR(128) NOT NULL,
    create_date DATETIME NULL,
    all_rows BIT NOT NULL
);
