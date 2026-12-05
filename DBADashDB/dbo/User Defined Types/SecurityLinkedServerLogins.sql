CREATE TYPE dbo.SecurityLinkedServerLogins AS TABLE (
    linked_server NVARCHAR(128) NOT NULL,
    product NVARCHAR(128) NULL,
    provider NVARCHAR(128) NULL,
    data_source NVARCHAR(4000) NULL,
    is_rpc_out_enabled BIT NULL,
    is_data_access_enabled BIT NULL,
    local_principal_id INT NULL,
    local_login NVARCHAR(128) NULL,
    uses_self_credential BIT NULL,
    remote_name NVARCHAR(128) NULL
);
