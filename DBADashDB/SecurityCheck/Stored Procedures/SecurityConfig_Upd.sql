CREATE PROC SecurityCheck.SecurityConfig_Upd(
	@SecurityInstanceConfig dbo.SecurityInstanceConfig READONLY,
	@SecuritySQLLogins dbo.SecuritySQLLogins READONLY,
	@SecurityDatabaseObjects dbo.SecurityDatabaseObjects READONLY,
	@SecurityAudits dbo.SecurityAudits READONLY,
	@SecurityLinkedServerLogins dbo.SecurityLinkedServerLogins READONLY,
	@SecurityEndpoints dbo.SecurityEndpoints READONLY,
	@InstanceID INT,
	@SnapshotDate DATETIME2(2)
)
AS
/*
	Imports the SecurityConfig collection.  The tables describe one snapshot, so each replaces the instance's current state.
	A table that isn't sent is empty - there's nothing of that kind on the instance.
	The security health check is re-evaluated for the instance the next time SecurityCheck.Results_Upd runs (from dbo.Summary_Upd) as the collection date has moved on.
*/
SET NOCOUNT ON
SET XACT_ABORT ON
DECLARE @Ref VARCHAR(30) = 'SecurityConfig'

IF EXISTS(	SELECT 1
			FROM dbo.CollectionDates
			WHERE SnapshotDate >= @SnapshotDate
			AND InstanceID = @InstanceID
			AND Reference = @Ref
			)
BEGIN
	/* Already imported, or a newer snapshot has been */
	RETURN
END

BEGIN TRAN

DELETE SecurityCheck.InstanceConfig WHERE InstanceID = @InstanceID
INSERT INTO SecurityCheck.InstanceConfig(
	InstanceID,
	SnapshotDate,
	IsSysAdmin,
	HasControlServer,
	CanViewServerState,
	CanViewDefinitions,
	IsRegistryReadable,
	HideInstance,
	ForceEncryption,
	ForceStrictEncryption,
	NumErrorLogs,
	AuditLevel,
	TcpEnabled,
	NpEnabled,
	SmEnabled,
	ViaEnabled,
	ListenOnAllIPs,
	TcpPorts,
	TcpDynamicPorts,
	LocalTcpPort,
	BrowserStartType,
	InstalledInstanceCount,
	EncryptedConnectionCount,
	UnencryptedConnectionCount,
	UnencryptedConnectionSample,
	XpCmdShellProxyExists,
	MsdbProxiesReadable,
	UnreadableDatabaseCount,
	UnreadableDatabases,
	IsBrowserReadFromWMI,
	IsRegistryReadFromWMI
)
SELECT TOP(1) @InstanceID,
	@SnapshotDate,
	IsSysAdmin,
	HasControlServer,
	CanViewServerState,
	CanViewDefinitions,
	IsRegistryReadable,
	HideInstance,
	ForceEncryption,
	ForceStrictEncryption,
	NumErrorLogs,
	AuditLevel,
	TcpEnabled,
	NpEnabled,
	SmEnabled,
	ViaEnabled,
	ListenOnAllIPs,
	TcpPorts,
	TcpDynamicPorts,
	LocalTcpPort,
	BrowserStartType,
	InstalledInstanceCount,
	EncryptedConnectionCount,
	UnencryptedConnectionCount,
	UnencryptedConnectionSample,
	XpCmdShellProxyExists,
	MsdbProxiesReadable,
	(SELECT COUNT(DISTINCT database_id) FROM @SecurityDatabaseObjects WHERE object_type = 'UNREADABLE'),
	LEFT(STUFF((	SELECT N', ' + name
					FROM @SecurityDatabaseObjects
					WHERE object_type = 'UNREADABLE'
					ORDER BY name
					FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N''), 1000),
	IsBrowserReadFromWMI,
	IsRegistryReadFromWMI
FROM @SecurityInstanceConfig

DELETE SecurityCheck.SQLLogins WHERE InstanceID = @InstanceID
INSERT INTO SecurityCheck.SQLLogins(
	InstanceID,
	principal_id,
	name,
	is_disabled,
	is_policy_checked,
	is_expiration_checked,
	is_must_change,
	is_password_blank,
	is_password_login_name,
	is_password_common,
	is_password_hash_sha1,
	password_hash_version
)
SELECT @InstanceID,
	principal_id,
	name,
	is_disabled,
	is_policy_checked,
	is_expiration_checked,
	is_must_change,
	is_password_blank,
	is_password_login_name,
	is_password_common,
	is_password_hash_sha1,
	password_hash_version
FROM @SecuritySQLLogins

/* Databases the collection couldn't read keep what was last collected.  Databases that aren't in dbo.Databases (yet) are skipped. */
DECLARE @Unreadable TABLE(DatabaseID INT PRIMARY KEY)
INSERT INTO @Unreadable(DatabaseID)
SELECT DISTINCT D.DatabaseID
FROM @SecurityDatabaseObjects O
JOIN dbo.Databases D ON D.InstanceID = @InstanceID AND D.database_id = O.database_id AND D.IsActive = 1
WHERE O.object_type = 'UNREADABLE'

DELETE SDO
FROM SecurityCheck.DatabaseObjects SDO
WHERE SDO.InstanceID = @InstanceID
AND NOT EXISTS(SELECT 1 FROM @Unreadable U WHERE U.DatabaseID = SDO.DatabaseID)

INSERT INTO SecurityCheck.DatabaseObjects(
	InstanceID,
	DatabaseID,
	object_type,
	name,
	algorithm_desc,
	key_length,
	permission_set_desc,
	expiry_date,
	pvt_key_last_backup_date,
	is_tde_encryptor,
	details,
	is_backup_encryptor
)
SELECT @InstanceID,
	D.DatabaseID,
	O.object_type,
	O.name,
	MAX(O.algorithm_desc),
	MAX(O.key_length),
	MAX(O.permission_set_desc),
	MAX(O.expiry_date),
	MAX(O.pvt_key_last_backup_date),
	CAST(MAX(CAST(O.is_tde_encryptor AS INT)) AS BIT),
	MAX(O.details),
	CAST(MAX(CAST(O.is_backup_encryptor AS INT)) AS BIT)
FROM @SecurityDatabaseObjects O
JOIN dbo.Databases D ON D.InstanceID = @InstanceID AND D.database_id = O.database_id AND D.IsActive = 1
WHERE O.object_type <> 'UNREADABLE'
AND NOT EXISTS(SELECT 1 FROM @Unreadable U WHERE U.DatabaseID = D.DatabaseID)
GROUP BY D.DatabaseID, O.object_type, O.name

DELETE SecurityCheck.Audits WHERE InstanceID = @InstanceID
INSERT INTO SecurityCheck.Audits(
	InstanceID,
	audit_name,
	is_audit_enabled,
	audit_type_desc,
	audit_status_desc,
	specification_name,
	is_specification_enabled,
	audit_action_name,
	audited_result
)
SELECT @InstanceID,
	audit_name,
	is_audit_enabled,
	audit_type_desc,
	audit_status_desc,
	specification_name,
	is_specification_enabled,
	audit_action_name,
	audited_result
FROM @SecurityAudits

DELETE SecurityCheck.LinkedServerLogins WHERE InstanceID = @InstanceID
INSERT INTO SecurityCheck.LinkedServerLogins(
	InstanceID,
	linked_server,
	product,
	provider,
	data_source,
	is_rpc_out_enabled,
	is_data_access_enabled,
	local_principal_id,
	local_login,
	uses_self_credential,
	remote_name
)
SELECT @InstanceID,
	linked_server,
	product,
	provider,
	data_source,
	is_rpc_out_enabled,
	is_data_access_enabled,
	local_principal_id,
	local_login,
	uses_self_credential,
	remote_name
FROM @SecurityLinkedServerLogins

DELETE SecurityCheck.Endpoints WHERE InstanceID = @InstanceID
INSERT INTO SecurityCheck.Endpoints(
	InstanceID,
	endpoint_name,
	type_desc,
	state_desc,
	is_encryption_enabled,
	encryption_algorithm_desc,
	connection_auth_desc
)
SELECT @InstanceID,
	endpoint_name,
	type_desc,
	state_desc,
	is_encryption_enabled,
	encryption_algorithm_desc,
	connection_auth_desc
FROM @SecurityEndpoints

EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
	@Reference = @Ref,
	@SnapshotDate = @SnapshotDate

COMMIT
