CREATE TYPE dbo.SecurityEndpoints AS TABLE (
    endpoint_name NVARCHAR(128) NOT NULL,
    type_desc NVARCHAR(60) NULL,
    state_desc NVARCHAR(60) NULL,
    is_encryption_enabled BIT NULL,
    encryption_algorithm_desc NVARCHAR(60) NULL,
    connection_auth_desc NVARCHAR(60) NULL
);
