CREATE TYPE dbo.FailoverClusterNodes AS TABLE(
	NodeName NVARCHAR(128) NOT NULL,
	status INT NULL,
	status_description VARCHAR(20) NULL,
	is_current_owner BIT NULL
)
