CREATE TYPE dbo.FailoverClusterDisks AS TABLE(
	path_name NVARCHAR(256) NOT NULL,
	cluster_owner_node NVARCHAR(128) NULL,
	is_cluster_shared_volume BIT NULL
)
