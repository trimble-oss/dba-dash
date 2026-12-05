CREATE TYPE dbo.SecurityAudits AS TABLE (
    audit_name NVARCHAR(128) NOT NULL,
    is_audit_enabled BIT NULL,
    audit_type_desc NVARCHAR(60) NULL,
    audit_status_desc NVARCHAR(256) NULL,
    specification_name NVARCHAR(128) NULL,
    is_specification_enabled BIT NULL,
    audit_action_name NVARCHAR(128) NULL,
    audited_result NVARCHAR(60) NULL
);
