CREATE TABLE dbo.FailoverClusterDisks(
	InstanceID INT NOT NULL,
	path_name NVARCHAR(256) NOT NULL,
	cluster_owner_node NVARCHAR(128) NULL,
	is_cluster_shared_volume BIT NULL,
	CONSTRAINT PK_FailoverClusterDisks PRIMARY KEY(InstanceID,path_name),
	CONSTRAINT FK_FailoverClusterDisks_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)
