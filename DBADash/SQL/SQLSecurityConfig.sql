/*
	Security configuration for the security health check.  Read only.
	Result sets in the order of SecurityConfigTables.TableNames:
	1. Instance settings - registry settings, protocols & ports, connection encryption and what the collection account could see
	2. SQL logins - password policy options.  The blank password, password = login name, common password and SHA-1 hash checks need CONTROL SERVER to
	   read the hash.  Only the result of the comparison is returned, never the hash or which password matched.
	3. Keys, certificates, CLR assemblies, startup procedures, msdb proxies granted to public, trusted assemblies and extended stored procedures
	4. Server audits and the action groups their specifications capture
	5. Linked server login mappings
	6. Database mirroring/AG & Service Broker endpoints

	Registry settings come from sys.dm_server_registry where it has them (VIEW SERVER STATE), then xp_instance_regread with sysadmin.
	IsRegistryReadable is 1 where xp_instance_regread was used: a setting that's NULL is then missing from the registry, which means its default.
	They aren't read on a managed instance.  On Linux only sys.dm_server_registry is used.
	Where IsRegistryReadable is 0 the collector reads them over WMI instead (unless NoWMI is set): SQL Browser's start mode and the installed instance
	count, setting IsBrowserReadFromWMI, and the instance's settings sys.dm_server_registry didn't have, setting IsRegistryReadFromWMI.
	ServerInstanceName finds the instance's key, and the collector removes it - see DBCollector.CollectSecurityConfigWMI.
*/
SET NOCOUNT ON
DECLARE @IsSysAdmin BIT,
	@HasControlServer BIT,
	@CanViewServerState BIT,
	@CanViewDefinitions BIT,
	@EngineEdition INT,
	@IsLinux BIT,
	@IsRegistryReadable BIT

SET @IsSysAdmin = CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 THEN 1 ELSE 0 END
SET @HasControlServer = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'CONTROL SERVER') = 1 THEN 1 ELSE 0 END
SET @CanViewServerState = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 1 THEN 1 ELSE 0 END
SET @CanViewDefinitions = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') = 1 THEN 1 ELSE 0 END
SET @EngineEdition = CAST(SERVERPROPERTY('EngineEdition') AS INT)
/* @@VERSION says "on Linux" where sys.dm_os_host_info can't be read */
SET @IsLinux = CASE WHEN @@VERSION LIKE N'%Linux%' THEN 1 ELSE 0 END
IF OBJECT_ID('sys.dm_os_host_info') IS NOT NULL
BEGIN
	BEGIN TRY
		EXEC sp_executesql N'SELECT @IsLinux = CASE WHEN host_platform = N''Linux'' THEN 1 ELSE 0 END FROM sys.dm_os_host_info', N'@IsLinux BIT OUT', @IsLinux OUT
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read sys.dm_os_host_info: ' + ERROR_MESSAGE()
	END CATCH
END
SET @IsRegistryReadable = CASE WHEN @IsSysAdmin = 1 AND @EngineEdition <> 8 AND @IsLinux = 0 AND OBJECT_ID('sys.xp_instance_regread') IS NOT NULL THEN 1 ELSE 0 END

DECLARE @HideInstance INT,
	@ForceEncryption INT,
	@ForceStrictEncryption INT,
	@NumErrorLogs INT,
	@AuditLevel INT,
	@TcpEnabled INT,
	@NpEnabled INT,
	@SmEnabled INT,
	@ViaEnabled INT,
	@ListenOnAllIPs INT,
	@TcpPorts NVARCHAR(200),
	@TcpDynamicPorts NVARCHAR(200),
	@LocalTcpPort INT,
	@BrowserStartType INT,
	@InstalledInstanceCount INT,
	@EncryptedConnectionCount INT,
	@UnencryptedConnectionCount INT,
	@UnencryptedConnectionSample NVARCHAR(1000),
	@XpCmdShellProxyExists BIT,
	@MsdbProxiesReadable BIT

/* sys.dm_server_registry: SQL 2008 R2 SP1+ */
IF OBJECT_ID('sys.dm_server_registry') IS NOT NULL AND @CanViewServerState = 1 AND @EngineEdition <> 8
BEGIN
	BEGIN TRY
		CREATE TABLE #Registry(
			registry_key NVARCHAR(256) NOT NULL,
			value_name NVARCHAR(256) NOT NULL,
			value_data NVARCHAR(256) NULL,
			value_int AS CASE WHEN LEN(value_data) BETWEEN 1 AND 9 AND value_data NOT LIKE N'%[^0-9]%' THEN CAST(value_data AS INT) END
		)
		/* String values keep the registry's NUL terminator (1433 is 5 characters), which FOR XML can't serialize - a severe error with a binary server collation */
		EXEC sp_executesql N'
INSERT INTO #Registry(registry_key, value_name, value_data)
SELECT CAST(registry_key AS NVARCHAR(256)), CAST(value_name AS NVARCHAR(256)), REPLACE(CAST(value_data AS NVARCHAR(256)) COLLATE Latin1_General_BIN2, NCHAR(0), N'''')
FROM sys.dm_server_registry
WHERE registry_key LIKE N''%\MSSQLServer'' OR registry_key LIKE N''%\SuperSocketNetLib%'''

		SELECT @NumErrorLogs = MAX(CASE WHEN registry_key LIKE N'%\MSSQLServer' AND value_name = N'NumErrorLogs' THEN value_int END),
			@AuditLevel = MAX(CASE WHEN registry_key LIKE N'%\MSSQLServer' AND value_name = N'AuditLevel' THEN value_int END),
			@HideInstance = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib' AND value_name = N'HideInstance' THEN value_int END),
			@ForceEncryption = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib' AND value_name = N'ForceEncryption' THEN value_int END),
			@ForceStrictEncryption = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib' AND value_name = N'ForceStrictEncryption' THEN value_int END),
			@TcpEnabled = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib\Tcp' AND value_name = N'Enabled' THEN value_int END),
			@ListenOnAllIPs = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib\Tcp' AND value_name = N'ListenOnAllIPs' THEN value_int END),
			@NpEnabled = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib\Np' AND value_name = N'Enabled' THEN value_int END),
			@SmEnabled = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib\Sm' AND value_name = N'Enabled' THEN value_int END),
			@ViaEnabled = MAX(CASE WHEN registry_key LIKE N'%\SuperSocketNetLib\Via' AND value_name = N'Enabled' THEN value_int END)
		FROM #Registry

		/* Ports that are listened on: IPAll where TCP listens on all addresses, otherwise the addresses that are enabled */
		SELECT @TcpPorts = STUFF((
				SELECT DISTINCT N',' + LTRIM(RTRIM(R.value_data))
				FROM #Registry R
				WHERE R.value_name = N'TcpPort'
				AND LTRIM(RTRIM(ISNULL(R.value_data, N''))) <> N''
				AND (	(ISNULL(@ListenOnAllIPs, 1) = 1 AND R.registry_key LIKE N'%\Tcp\IPAll')
						OR (@ListenOnAllIPs = 0 AND R.registry_key NOT LIKE N'%\Tcp\IPAll' AND EXISTS(	SELECT 1
																										FROM #Registry E
																										WHERE E.registry_key = R.registry_key
																										AND E.value_name = N'Enabled'
																										AND E.value_data = N'1'))
					)
				FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(200)'), 1, 1, N''),
			@TcpDynamicPorts = STUFF((
				SELECT DISTINCT N',' + LTRIM(RTRIM(R.value_data))
				FROM #Registry R
				WHERE R.value_name = N'TcpDynamicPorts'
				AND LTRIM(RTRIM(ISNULL(R.value_data, N''))) <> N''
				AND (	(ISNULL(@ListenOnAllIPs, 1) = 1 AND R.registry_key LIKE N'%\Tcp\IPAll')
						OR (@ListenOnAllIPs = 0 AND R.registry_key NOT LIKE N'%\Tcp\IPAll' AND EXISTS(	SELECT 1
																										FROM #Registry E
																										WHERE E.registry_key = R.registry_key
																										AND E.value_name = N'Enabled'
																										AND E.value_data = N'1'))
					)
				FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(200)'), 1, 1, N'')
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read sys.dm_server_registry: ' + ERROR_MESSAGE()
	END CATCH
END

IF @IsRegistryReadable = 1
BEGIN
	BEGIN TRY
		DECLARE @MSSQLServerKey NVARCHAR(256),
			@SuperSocketNetLibKey NVARCHAR(256),
			@ProtocolKey NVARCHAR(256),
			@Value INT,
			@PortValue NVARCHAR(256)
		SET @MSSQLServerKey = N'SOFTWARE\Microsoft\MSSQLServer\MSSQLServer'
		SET @SuperSocketNetLibKey = @MSSQLServerKey + N'\SuperSocketNetLib'

		IF @NumErrorLogs IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @MSSQLServerKey, N'NumErrorLogs', @NumErrorLogs OUTPUT, N'no_output'
		IF @AuditLevel IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @MSSQLServerKey, N'AuditLevel', @AuditLevel OUTPUT, N'no_output'
		IF @HideInstance IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @SuperSocketNetLibKey, N'HideInstance', @HideInstance OUTPUT, N'no_output'
		IF @ForceEncryption IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @SuperSocketNetLibKey, N'ForceEncryption', @ForceEncryption OUTPUT, N'no_output'
		IF @ForceStrictEncryption IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @SuperSocketNetLibKey, N'ForceStrictEncryption', @ForceStrictEncryption OUTPUT, N'no_output'

		SET @ProtocolKey = @SuperSocketNetLibKey + N'\Tcp'
		IF @TcpEnabled IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'Enabled', @TcpEnabled OUTPUT, N'no_output'
		IF @ListenOnAllIPs IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'ListenOnAllIPs', @ListenOnAllIPs OUTPUT, N'no_output'
		SET @ProtocolKey = @SuperSocketNetLibKey + N'\Np'
		IF @NpEnabled IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'Enabled', @NpEnabled OUTPUT, N'no_output'
		SET @ProtocolKey = @SuperSocketNetLibKey + N'\Sm'
		IF @SmEnabled IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'Enabled', @SmEnabled OUTPUT, N'no_output'
		SET @ProtocolKey = @SuperSocketNetLibKey + N'\Via'
		IF @ViaEnabled IS NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'Enabled', @ViaEnabled OUTPUT, N'no_output'

		IF @TcpPorts IS NULL AND @TcpDynamicPorts IS NULL AND ISNULL(@ListenOnAllIPs, 1) = 1
		BEGIN
			SET @ProtocolKey = @SuperSocketNetLibKey + N'\Tcp\IPAll'
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'TcpPort', @PortValue OUTPUT, N'no_output'
			SET @TcpPorts = NULLIF(LTRIM(RTRIM(@PortValue)), N'')
			SET @PortValue = NULL
			EXEC sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', @ProtocolKey, N'TcpDynamicPorts', @PortValue OUTPUT, N'no_output'
			SET @TcpDynamicPorts = NULLIF(LTRIM(RTRIM(@PortValue)), N'')
		END

		/* Not instance specific */
		EXEC master.sys.xp_regread N'HKEY_LOCAL_MACHINE', N'SYSTEM\CurrentControlSet\Services\SQLBrowser', N'Start', @BrowserStartType OUTPUT, N'no_output'

		/* Database Engine and Analysis Services instances - named Analysis Services instances need SQL Browser too */
		/*
			Only keys that are there are enumerated: enumerating one that isn't is a severe error that ends the connection, which TRY/CATCH can't catch.
			LocalDB on its own has no Instance Names key, and OLAP is only there where Analysis Services is installed.  xp_regread with no value name
			returns 1 where the key exists.
		*/
		DECLARE @Instances TABLE(Value NVARCHAR(256), Data NVARCHAR(256))
		DECLARE @KeyExists TABLE(KeyExist INT)
		INSERT INTO @KeyExists(KeyExist)
		EXEC master.sys.xp_regread N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
		IF EXISTS(SELECT 1 FROM @KeyExists WHERE KeyExist = 1)
		BEGIN
			INSERT INTO @Instances(Value, Data)
			EXEC master.sys.xp_regenumvalues N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
		END
		DELETE @KeyExists
		INSERT INTO @KeyExists(KeyExist)
		EXEC master.sys.xp_regread N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\OLAP'
		IF EXISTS(SELECT 1 FROM @KeyExists WHERE KeyExist = 1)
		BEGIN
			INSERT INTO @Instances(Value, Data)
			EXEC master.sys.xp_regenumvalues N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\OLAP'
		END
		SELECT @InstalledInstanceCount = NULLIF(COUNT(*), 0)
		FROM @Instances
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read registry settings: ' + ERROR_MESSAGE()
	END CATCH
END

SET @LocalTcpPort = CAST(CONNECTIONPROPERTY('local_tcp_port') AS INT)

/*
	Client connections over the network.  Shared memory is local, and mirroring/AG & Service Broker endpoints are checked on their own.
	sys.dm_exec_connections needs VIEW SERVER STATE, or VIEW SERVER PERFORMANCE STATE from SQL 2022.  The counts stay NULL where it can't be read.
*/
IF @CanViewServerState = 1
	OR CASE WHEN CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128)), 4) AS INT) >= 16
		THEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE') END = 1
BEGIN
BEGIN TRY
	SELECT @EncryptedConnectionCount = COUNT(CASE WHEN c.encrypt_option = 'TRUE' THEN 1 END),
		@UnencryptedConnectionCount = COUNT(CASE WHEN c.encrypt_option = 'FALSE' THEN 1 END)
	FROM sys.dm_exec_connections c
	WHERE c.net_transport <> 'Shared memory'
	AND c.endpoint_id IN(SELECT endpoint_id FROM sys.endpoints WHERE type = 2)

	SELECT @UnencryptedConnectionSample = STUFF((
			SELECT TOP(5) N', ' + ISNULL(s.login_name, N'?') + N' from ' + ISNULL(s.host_name, ISNULL(c.client_net_address, N'?'))
					+ ISNULL(N' (' + s.program_name + N')', N'') + N' x' + CAST(COUNT(*) AS NVARCHAR(10))
			FROM sys.dm_exec_connections c
			LEFT JOIN sys.dm_exec_sessions s ON s.session_id = c.session_id
			WHERE c.encrypt_option = 'FALSE'
			AND c.net_transport <> 'Shared memory'
			AND c.endpoint_id IN(SELECT endpoint_id FROM sys.endpoints WHERE type = 2)
			GROUP BY s.login_name, s.host_name, c.client_net_address, s.program_name
			ORDER BY COUNT(*) DESC
			FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(1000)'), 1, 2, N'')
END TRY
BEGIN CATCH
	SELECT @EncryptedConnectionCount = NULL, @UnencryptedConnectionCount = NULL, @UnencryptedConnectionSample = NULL
	PRINT 'Unable to read connections: ' + ERROR_MESSAGE()
END CATCH
END

SET @XpCmdShellProxyExists = CASE WHEN EXISTS(SELECT 1 FROM sys.credentials WHERE name = N'##xp_cmdshell_proxy_account##') THEN 1 ELSE 0 END

/* Keys, certificates, assemblies & startup procedures from each database */
CREATE TABLE #Objects(
	database_id INT NOT NULL,
	object_type VARCHAR(30) NOT NULL,
	name NVARCHAR(257) NOT NULL, /* schema.name for startup procedures */
	algorithm_desc NVARCHAR(60) NULL,
	key_length INT NULL,
	permission_set_desc NVARCHAR(60) NULL,
	expiry_date DATETIME NULL,
	pvt_key_last_backup_date DATETIME NULL,
	is_tde_encryptor BIT NULL,
	details NVARCHAR(1000) NULL,
	is_backup_encryptor BIT NULL
)

DECLARE @SQL NVARCHAR(MAX),
	@DBSQL NVARCHAR(MAX),
	@DBName SYSNAME,
	@IsRead BIT,
	@IsTDEEncryptor NVARCHAR(400)

/* Keys & certificates in master that protect a database encryption key */
SET @IsTDEEncryptor = CASE WHEN @CanViewServerState = 1
						THEN N'CASE WHEN DB_ID() = 1 AND EXISTS(SELECT 1 FROM sys.dm_database_encryption_keys dek WHERE dek.encryptor_thumbprint = K.thumbprint) THEN 1 ELSE 0 END'
						ELSE N'NULL' END

SET @SQL = N'
SELECT DB_ID(), ''SYMMETRIC_KEY'', name, algorithm_desc, key_length, NULL, NULL, NULL, NULL
FROM sys.symmetric_keys
WHERE name <> N''##MS_ServiceMasterKey##''
UNION ALL
SELECT DB_ID(), ''ASYMMETRIC_KEY'', name, algorithm_desc, key_length, NULL, NULL, NULL, ' + @IsTDEEncryptor + N'
FROM sys.asymmetric_keys K
UNION ALL
SELECT DB_ID(), ''CERTIFICATE'', name, NULL, ' + CASE WHEN COL_LENGTH('sys.certificates', 'key_length') IS NULL THEN N'NULL' ELSE N'key_length' END + N', NULL, expiry_date,
	' + CASE WHEN COL_LENGTH('sys.certificates', 'pvt_key_last_backup_date') IS NULL THEN N'NULL' ELSE N'pvt_key_last_backup_date' END + N', ' + @IsTDEEncryptor + N'
FROM sys.certificates K
WHERE name NOT LIKE N''##MS[_]%''
UNION ALL
SELECT DB_ID(), ''ASSEMBLY'', name, NULL, NULL, permission_set_desc, NULL, NULL, NULL
FROM sys.assemblies
WHERE is_user_defined = 1
UNION ALL
SELECT DB_ID(), ''STARTUP_PROC'', SCHEMA_NAME(schema_id) + N''.'' + name, NULL, NULL, NULL, NULL, NULL, NULL
FROM sys.procedures
WHERE DB_ID() = 1
AND OBJECTPROPERTY(object_id, ''ExecIsStartup'') = 1'

/* A database that can't be read (offline, no access, a non-readable secondary) gets an UNREADABLE row instead, so the import keeps what it had for it */
DECLARE DBs CURSOR FAST_FORWARD READ_ONLY LOCAL FOR
	SELECT name
	FROM sys.databases
	WHERE source_database_id IS NULL

OPEN DBs
FETCH NEXT FROM DBs INTO @DBName
WHILE @@FETCH_STATUS = 0
BEGIN
	SET @IsRead = 0
	BEGIN TRY
		SET @DBSQL = N'USE ' + QUOTENAME(@DBName) + @SQL
		IF DATABASEPROPERTYEX(@DBName, 'Status') = 'ONLINE' AND HAS_DBACCESS(@DBName) = 1
		BEGIN
			INSERT INTO #Objects(database_id, object_type, name, algorithm_desc, key_length, permission_set_desc, expiry_date, pvt_key_last_backup_date, is_tde_encryptor)
			EXEC(@DBSQL)
			SET @IsRead = 1
		END
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read keys, certificates and assemblies from ' + @DBName + ': ' + ERROR_MESSAGE()
	END CATCH
	IF @IsRead = 0 AND DB_ID(@DBName) IS NOT NULL
	BEGIN
		INSERT INTO #Objects(database_id, object_type, name)
		VALUES(DB_ID(@DBName), 'UNREADABLE', @DBName)
	END
	FETCH NEXT FROM DBs INTO @DBName
END
CLOSE DBs
DEALLOCATE DBs

/* SQL Agent proxies the public role in msdb can use */
SET @MsdbProxiesReadable = 0
IF DB_ID('msdb') IS NOT NULL AND HAS_DBACCESS('msdb') = 1 AND OBJECT_ID('msdb.dbo.sysproxylogin') IS NOT NULL
BEGIN
	BEGIN TRY
		INSERT INTO #Objects(database_id, object_type, name)
		EXEC sp_executesql N'
SELECT DB_ID(''msdb''), ''PUBLIC_PROXY'', sp.name
FROM msdb.dbo.sysproxylogin spl
JOIN msdb.sys.database_principals dp ON dp.sid = spl.sid
JOIN msdb.dbo.sysproxies sp ON sp.proxy_id = spl.proxy_id
WHERE dp.principal_id = 0
AND spl.flags = 2 /* msdb role.  public has SID 0x01, the same as the sa login. */'
		SET @MsdbProxiesReadable = 1
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read SQL Agent proxies: ' + ERROR_MESSAGE()
	END CATCH
END

/*
	Certificates in master that have encrypted a backup, from msdb's backup history (SQL 2014+ - 0 before that, as backups couldn't be encrypted).
	is_backup_encryptor stays NULL where the history couldn't be read.
*/
CREATE TABLE #BackupEncryptors(thumbprint VARBINARY(32) NOT NULL PRIMARY KEY)
IF DB_ID('msdb') IS NOT NULL AND HAS_DBACCESS('msdb') = 1
BEGIN
	IF CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128)), 4) AS INT) < 12
	BEGIN
		UPDATE #Objects
		SET is_backup_encryptor = 0
		WHERE database_id = 1
		AND object_type = 'CERTIFICATE'
	END
	ELSE
	BEGIN
		BEGIN TRY
			INSERT INTO #BackupEncryptors(thumbprint)
			EXEC sp_executesql N'SELECT DISTINCT encryptor_thumbprint FROM msdb.dbo.backupset WHERE encryptor_thumbprint IS NOT NULL'

			UPDATE O
			SET is_backup_encryptor = CASE WHEN EXISTS(	SELECT 1
														FROM master.sys.certificates C
														JOIN #BackupEncryptors B ON B.thumbprint = C.thumbprint
														WHERE C.name = O.name
														) THEN 1 ELSE 0 END
			FROM #Objects O
			WHERE O.database_id = 1
			AND O.object_type = 'CERTIFICATE'
		END TRY
		BEGIN CATCH
			PRINT 'Unable to read backup encryption from msdb: ' + ERROR_MESSAGE()
		END CATCH
	END
END

/*
	Trusted assemblies (SQL 2017+) load without being signed, even with 'clr strict security'.  sys.trusted_assemblies needs VIEW SERVER STATE.
	The name is the description (if any) and the hash, which is unique.  Kept with master's objects.
*/
IF OBJECT_ID('sys.trusted_assemblies') IS NOT NULL AND @CanViewServerState = 1
BEGIN
	BEGIN TRY
		INSERT INTO #Objects(database_id, object_type, name, details)
		EXEC sp_executesql N'
SELECT 1, ''TRUSTED_ASSEMBLY'', ISNULL(LEFT(NULLIF(LTRIM(RTRIM(description)), N''''), 120) + N'' '', N'''') + CONVERT(VARCHAR(130), hash, 1),
	N''Added '' + CONVERT(NVARCHAR(16), create_date, 120) + ISNULL(N'' by '' + created_by, N'''') + N''.''
FROM sys.trusted_assemblies'
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read trusted assemblies: ' + ERROR_MESSAGE()
	END CATCH
END

/* Extended stored procedures added to master (Microsoft's are in the resource database).  Needs VIEW ANY DEFINITION. */
INSERT INTO #Objects(database_id, object_type, name, details)
SELECT 1, 'EXTENDED_PROC', SCHEMA_NAME(schema_id) + N'.' + name, LEFT(dll_name, 1000)
FROM master.sys.extended_procedures
WHERE is_ms_shipped = 0

/* 1. Instance settings */
SELECT @IsSysAdmin AS IsSysAdmin,
	@HasControlServer AS HasControlServer,
	@CanViewServerState AS CanViewServerState,
	@CanViewDefinitions AS CanViewDefinitions,
	@IsRegistryReadable AS IsRegistryReadable,
	@HideInstance AS HideInstance,
	@ForceEncryption AS ForceEncryption,
	@ForceStrictEncryption AS ForceStrictEncryption,
	@NumErrorLogs AS NumErrorLogs,
	@AuditLevel AS AuditLevel,
	@TcpEnabled AS TcpEnabled,
	@NpEnabled AS NpEnabled,
	@SmEnabled AS SmEnabled,
	@ViaEnabled AS ViaEnabled,
	@ListenOnAllIPs AS ListenOnAllIPs,
	@TcpPorts AS TcpPorts,
	@TcpDynamicPorts AS TcpDynamicPorts,
	@LocalTcpPort AS LocalTcpPort,
	@BrowserStartType AS BrowserStartType,
	@InstalledInstanceCount AS InstalledInstanceCount,
	@EncryptedConnectionCount AS EncryptedConnectionCount,
	@UnencryptedConnectionCount AS UnencryptedConnectionCount,
	@UnencryptedConnectionSample AS UnencryptedConnectionSample,
	@XpCmdShellProxyExists AS XpCmdShellProxyExists,
	@MsdbProxiesReadable AS MsdbProxiesReadable,
	/* Set by the collector where it read BrowserStartType and InstalledInstanceCount over WMI because the registry wasn't readable here */
	CAST(NULL AS BIT) AS IsBrowserReadFromWMI,
	/* Set by the collector where it read the instance's registry settings over WMI */
	CAST(NULL AS BIT) AS IsRegistryReadFromWMI,
	CAST(SERVERPROPERTY('InstanceName') AS NVARCHAR(128)) AS ServerInstanceName

/*
	2. SQL logins.  @WeakPasswords (XML, from WeakPasswords.cs) has the common passwords to try (w) and suffixes (s) to try after each login's name -
	as written, in lower case and capitalised.  The name with no suffix is is_password_login_name, but in lower case or capitalised it's common.
	Binary collation: passwords are case-sensitive.
	SQL 2025 hashes passwords with PBKDF2 (hash version 3: 100,000 iterations of SHA-512), so each comparison is deliberately slow.  Those passwords
	are only compared with blank and the login name - trying the list would take minutes of CPU per login.  is_password_common is NULL for them.
*/
DECLARE @Words TABLE(word NVARCHAR(128) COLLATE Latin1_General_BIN2 NOT NULL PRIMARY KEY)
DECLARE @Suffixes TABLE(suffix NVARCHAR(20) COLLATE Latin1_General_BIN2 NOT NULL PRIMARY KEY)
IF @HasControlServer = 1 AND @WeakPasswords IS NOT NULL
BEGIN
	INSERT INTO @Words(word)
	SELECT DISTINCT T.w.value('.', 'NVARCHAR(128)') COLLATE Latin1_General_BIN2
	FROM @WeakPasswords.nodes('/p/w') T(w)

	INSERT INTO @Suffixes(suffix)
	SELECT N''
	UNION
	SELECT T.s.value('.', 'NVARCHAR(20)') COLLATE Latin1_General_BIN2
	FROM @WeakPasswords.nodes('/p/s') T(s)
END

SELECT sl.principal_id,
	sl.name,
	sl.is_disabled,
	sl.is_policy_checked,
	sl.is_expiration_checked,
	CAST(LOGINPROPERTY(sl.name, 'IsMustChange') AS BIT) AS is_must_change,
	CAST(CASE WHEN sl.password_hash IS NULL THEN NULL WHEN PWDCOMPARE(N'', sl.password_hash) = 1 THEN 1 ELSE 0 END AS BIT) AS is_password_blank,
	CAST(CASE WHEN sl.password_hash IS NULL THEN NULL WHEN PWDCOMPARE(sl.name, sl.password_hash) = 1 THEN 1 ELSE 0 END AS BIT) AS is_password_login_name,
	CAST(CASE WHEN sl.password_hash IS NULL OR @WeakPasswords IS NULL THEN NULL
		WHEN SUBSTRING(sl.password_hash, 1, 1) >= 0x03 THEN NULL /* PBKDF2 */
		WHEN EXISTS(SELECT 1 FROM @Words W WHERE PWDCOMPARE(W.word, sl.password_hash) = 1) THEN 1
		WHEN EXISTS(SELECT 1
					FROM (VALUES(sl.name),(LOWER(sl.name)),(UPPER(LEFT(sl.name, 1)) + LOWER(SUBSTRING(sl.name, 2, 128)))) N(name)
					CROSS JOIN @Suffixes S
					WHERE PWDCOMPARE(N.name + S.suffix, sl.password_hash) = 1) THEN 1
		ELSE 0 END AS BIT) AS is_password_common,
	/* SQL 2012+ hash with SHA-512 (version 0x0200).  Logins created on an older version keep the SHA-1 hash (0x0100) until the password is changed. */
	CAST(CASE WHEN sl.password_hash IS NULL THEN NULL WHEN SUBSTRING(sl.password_hash, 1, 2) = 0x0100 THEN 1 ELSE 0 END AS BIT) AS is_password_hash_sha1,
	CAST(SUBSTRING(sl.password_hash, 1, 1) AS TINYINT) AS password_hash_version /* 1 SHA-1, 2 SHA-512, 3 PBKDF2 (SQL 2025) */
FROM sys.sql_logins sl
WHERE sl.name NOT LIKE N'##%##'

/* 3. Keys, certificates, assemblies, startup procedures and proxies */
SELECT database_id,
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
FROM #Objects

/* 4. Server audits.  Whether they're running needs VIEW SERVER STATE. */
CREATE TABLE #AuditStatus(audit_id INT NOT NULL, status_desc NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL)
IF @CanViewServerState = 1
BEGIN
	BEGIN TRY
		INSERT INTO #AuditStatus(audit_id, status_desc)
		EXEC sp_executesql N'SELECT audit_id, status_desc FROM sys.dm_server_audit_status'
	END TRY
	BEGIN CATCH
		PRINT 'Unable to read server audit status: ' + ERROR_MESSAGE()
	END CATCH
END

SELECT a.name AS audit_name,
	a.is_state_enabled AS is_audit_enabled,
	a.type_desc AS audit_type_desc,
	st.status_desc AS audit_status_desc,
	s.name AS specification_name,
	s.is_state_enabled AS is_specification_enabled,
	d.audit_action_name,
	d.audited_result
FROM sys.server_audits a
LEFT JOIN #AuditStatus st ON st.audit_id = a.audit_id
LEFT JOIN sys.server_audit_specifications s ON s.audit_guid = a.audit_guid
LEFT JOIN sys.server_audit_specification_details d ON d.server_specification_id = s.server_specification_id

/* 5. Linked server logins.  local_principal_id is 0 for the mapping that applies to every login, NULL where there's no mapping. */
SELECT s.name AS linked_server,
	s.product,
	s.provider,
	s.data_source,
	s.is_rpc_out_enabled,
	s.is_data_access_enabled,
	ll.local_principal_id,
	lp.name AS local_login,
	ll.uses_self_credential,
	ll.remote_name
FROM sys.servers s
LEFT JOIN sys.linked_logins ll ON ll.server_id = s.server_id
LEFT JOIN sys.server_principals lp ON lp.principal_id = ll.local_principal_id AND ll.local_principal_id <> 0
WHERE s.is_linked = 1

/* 6. Database mirroring/AG & Service Broker endpoints */
SELECT e.name AS endpoint_name,
	e.type_desc,
	e.state_desc,
	CAST(COALESCE(dme.is_encryption_enabled, CASE WHEN sbe.encryption_algorithm <> 0 THEN 1 ELSE 0 END) AS BIT) AS is_encryption_enabled,
	COALESCE(dme.encryption_algorithm_desc, sbe.encryption_algorithm_desc) AS encryption_algorithm_desc,
	COALESCE(dme.connection_auth_desc, sbe.connection_auth_desc) AS connection_auth_desc
FROM sys.endpoints e
LEFT JOIN sys.database_mirroring_endpoints dme ON dme.endpoint_id = e.endpoint_id
LEFT JOIN sys.service_broker_endpoints sbe ON sbe.endpoint_id = e.endpoint_id
WHERE e.type IN(3, 4)

DROP TABLE #Objects
