CREATE TABLE dbo.TLSCertificate(
	InstanceID INT NOT NULL,
	SnapshotDate DATETIME2 NOT NULL,
	Subject NVARCHAR(1000) NULL,
	Issuer NVARCHAR(1000) NULL,
	ValidFrom DATETIME2(0) NULL,
	ValidTo DATETIME2(0) NULL,
	Thumbprint CHAR(40) NULL,
	IsSelfGenerated BIT NOT NULL,
	UnavailableReason NVARCHAR(1000) NULL,
	CONSTRAINT PK_TLSCertificate PRIMARY KEY(InstanceID),
	CONSTRAINT FK_TLSCertificate_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
)