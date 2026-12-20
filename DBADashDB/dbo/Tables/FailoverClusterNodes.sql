CREATE TABLE dbo.FailoverClusterNodes(
	InstanceID INT NOT NULL,
	NodeName NVARCHAR(128) NOT NULL,
	status INT NULL, /* 0=Up, 1=Down, 2=Paused, 3=Joining, -1=Unknown */
	status_description VARCHAR(20) NULL,
	is_current_owner BIT NULL,
	StatusChangedDate DATETIME2(2) NULL, /* UTC.  First collection with this status.  NULL if it hasn't changed since the node was first collected */
	CONSTRAINT PK_FailoverClusterNodes PRIMARY KEY(InstanceID,NodeName),
	CONSTRAINT FK_FailoverClusterNodes_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
