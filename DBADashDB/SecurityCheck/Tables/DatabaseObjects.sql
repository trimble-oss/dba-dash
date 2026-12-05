/*
	Keys, certificates, CLR assemblies, startup procedures, msdb proxies granted to public, trusted assemblies and extended stored procedures from the
	SecurityConfig collection.
	object_type: SYMMETRIC_KEY, ASYMMETRIC_KEY, CERTIFICATE, ASSEMBLY, STARTUP_PROC (master), PUBLIC_PROXY (msdb), TRUSTED_ASSEMBLY (master - they're
	server level), EXTENDED_PROC (master)
	details: when & by whom a trusted assembly was added, an extended stored procedure's DLL.
	is_backup_encryptor: a certificate in master that has encrypted a backup (msdb's backup history).  NULL where the history couldn't be read.
	is_tde_encryptor: a certificate or key in master that protects a database encryption key (TDE).
	A database the collection couldn't read keeps the rows from the last time it could.
	name is binary: in a case-sensitive database, Key and key are different objects.
*/
CREATE TABLE SecurityCheck.DatabaseObjects(
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_type VARCHAR(30) NOT NULL,
    name NVARCHAR(257) COLLATE Latin1_General_BIN2 NOT NULL,
    algorithm_desc NVARCHAR(60) NULL,
    key_length INT NULL,
    permission_set_desc NVARCHAR(60) NULL,
    expiry_date DATETIME NULL,
    pvt_key_last_backup_date DATETIME NULL,
    is_tde_encryptor BIT NULL,
    details NVARCHAR(1000) NULL,
    is_backup_encryptor BIT NULL,
    CONSTRAINT PK_SecurityCheck_DatabaseObjects PRIMARY KEY(InstanceID, DatabaseID, object_type, name),
    CONSTRAINT FK_SecurityCheck_DatabaseObjects_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID),
    CONSTRAINT FK_SecurityCheck_DatabaseObjects_Databases FOREIGN KEY(DatabaseID) REFERENCES dbo.Databases(DatabaseID)
);
