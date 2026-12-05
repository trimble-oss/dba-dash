/*
	Server audits and the action groups their server audit specifications capture, from the SecurityConfig collection.
	A row for each action group, or one row for an audit without a specification (specification columns NULL).
*/
CREATE TABLE SecurityCheck.Audits(
    InstanceID INT NOT NULL,
    audit_name NVARCHAR(128) NOT NULL,
    is_audit_enabled BIT NULL,
    audit_type_desc NVARCHAR(60) NULL,
    audit_status_desc NVARCHAR(256) NULL,
    specification_name NVARCHAR(128) NULL,
    is_specification_enabled BIT NULL,
    audit_action_name NVARCHAR(128) NULL,
    audited_result NVARCHAR(60) NULL,
    CONSTRAINT FK_SecurityCheck_Audits_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
GO
CREATE CLUSTERED INDEX IX_SecurityCheck_Audits_InstanceID ON SecurityCheck.Audits(InstanceID);
