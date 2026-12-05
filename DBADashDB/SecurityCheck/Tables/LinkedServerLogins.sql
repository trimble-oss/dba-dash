/*
	Linked servers and their login mappings from the SecurityConfig collection.
	local_principal_id is 0 for the mapping that applies to every login (local_login NULL), and NULL for a linked server without a mapping.
*/
CREATE TABLE SecurityCheck.LinkedServerLogins(
    InstanceID INT NOT NULL,
    linked_server NVARCHAR(128) NOT NULL,
    product NVARCHAR(128) NULL,
    provider NVARCHAR(128) NULL,
    data_source NVARCHAR(4000) NULL,
    is_rpc_out_enabled BIT NULL,
    is_data_access_enabled BIT NULL,
    local_principal_id INT NULL,
    local_login NVARCHAR(128) NULL,
    uses_self_credential BIT NULL,
    remote_name NVARCHAR(128) NULL,
    CONSTRAINT FK_SecurityCheck_LinkedServerLogins_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
GO
CREATE CLUSTERED INDEX IX_SecurityCheck_LinkedServerLogins_InstanceID ON SecurityCheck.LinkedServerLogins(InstanceID);
