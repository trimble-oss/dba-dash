/* Database mirroring/availability group and Service Broker endpoints from the SecurityConfig collection */
CREATE TABLE SecurityCheck.Endpoints(
    InstanceID INT NOT NULL,
    endpoint_name NVARCHAR(128) NOT NULL,
    type_desc NVARCHAR(60) NULL,
    state_desc NVARCHAR(60) NULL,
    is_encryption_enabled BIT NULL,
    encryption_algorithm_desc NVARCHAR(60) NULL,
    connection_auth_desc NVARCHAR(60) NULL,
    CONSTRAINT PK_SecurityCheck_Endpoints PRIMARY KEY(InstanceID, endpoint_name),
    CONSTRAINT FK_SecurityCheck_Endpoints_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
