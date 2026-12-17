CREATE PROC SecurityCheck.Results_Upd(
	@InstanceIDs dbo.IDs READONLY, /* Limit to these instances.  Empty for all. */
	@Force BIT = 0, /* Evaluate the instances whether they need it or not */
	@MaxInstances INT = NULL /* Evaluate up to this many - those evaluated longest ago first.  NULL for all. */
)
AS
/*
	Evaluates the security health check (SecurityCheck.Checks) from collected data into SecurityCheck.Results & SecurityCheck.Findings.
	Called by DBImporter for the instance after each import, and by dbo.Summary_Upd and dbo.SecurityCheckReport_Get.  Instances are evaluated when they haven't been, a collection the checks read has run since (or
	been imported since, if it was imported late - Evaluations.DataChecksum), the
	instance's collection schedule has been reported (dbo.ScheduleInfo - a collection might have been enabled or disabled), the build reference
	has been updated, the repository has been upgraded or it's been 24hrs (checks that depend on the date, collections that are overdue).  Changing a threshold
	clears the instance's evaluation (dbo.SecurityCheckConfig_Upd).

	Results are before configuration: whether a check is enabled, its severity and exclusions are applied when it's read (SecurityCheck.CheckStatus).
	A check fails when it has findings.  N/A where it doesn't apply to the instance, Unknown where it can't be checked (ResultDetails says why).
	ResultDetails on a Pass or Fail is a note (#Notes).
	A check with a threshold also applies its critical threshold (if it has one): findings beyond it are IsCritical.

	Not Azure SQL DB.  A check is Unknown while a collection it reads (SecurityCheck.Checks.Collections) isn't enabled, hasn't run yet, or has stopped
	(disabled or overdue), rather than checked against data that's missing or out of date.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

/* The repository version (deployment) the checks were evaluated with.  Not this procedure's modify_date, as users who run it through another procedure can't see its metadata. */
DECLARE @EvaluatedWith DATETIME = ISNULL((SELECT MAX(DeployDate) FROM dbo.DBVersionHistory), '19000101')
DECLARE @Now DATETIME2(2) = SYSUTCDATETIME()
DECLARE @BuildReferenceUpdated DATETIME2(2) = (SELECT MAX(BuildReferenceUpdated) FROM dbo.BuildReference)
DECLARE @HasInstanceIDs BIT = CASE WHEN EXISTS(SELECT 1 FROM @InstanceIDs) THEN 1 ELSE 0 END

/* Collections the checks read.  A change in any of them re-evaluates the instance. */
DECLARE @Collections TABLE(Reference VARCHAR(30) PRIMARY KEY)
INSERT INTO @Collections(Reference)
VALUES('SecurityConfig'),('ServerPrincipals'),('ServerRoleMembers'),('ServerPermissions'),('DatabasePrincipals'),('DatabaseRoleMembers'),
	('DatabasePermissions'),('SysConfig'),('ServerServices'),('Databases'),('Backups'),('TLSCertificate'),('ServerProperties')

CREATE TABLE #Inst(
	InstanceID INT NOT NULL PRIMARY KEY,
	DataDate DATETIME2(2) NULL,
	DataChecksum INT NULL,
	IsRDS BIT NOT NULL,
	IsMI BIT NOT NULL,
	IsLinux BIT NOT NULL,
	IsClustered BIT NOT NULL,
	IsIntegratedSecurityOnly INT NULL,
	MachineName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	ComputerNamePhysicalNetBIOS NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	InstanceName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	ProductMajorVersion INT NULL,
	ProductMinorVersion INT NULL,
	ProductBuild INT NULL,
	ProductRevision INT NULL,
	HasContainedDB BIT NOT NULL,
	ContainedAGID UNIQUEIDENTIFIER NULL /* The contained availability group the collection connects to (through its listener) */
)

INSERT INTO #Inst(InstanceID, DataDate, DataChecksum, IsRDS, IsMI, IsLinux, IsClustered, IsIntegratedSecurityOnly, MachineName, ComputerNamePhysicalNetBIOS,
	InstanceName, ProductMajorVersion, ProductMinorVersion, ProductBuild, ProductRevision, HasContainedDB, ContainedAGID)
SELECT TOP(ISNULL(@MaxInstances, 2147483647)) I.InstanceID,
	CD.DataDate,
	CD.DataChecksum,
	I.IsRDS,
	CASE WHEN I.EngineEdition = 8 THEN 1 ELSE 0 END,
	CASE WHEN I.host_platform = N'Linux' THEN 1 ELSE 0 END,
	CASE WHEN I.IsClustered = 1 THEN 1 ELSE 0 END,
	I.IsIntegratedSecurityOnly,
	I.MachineName,
	I.ComputerNamePhysicalNetBIOS,
	I.InstanceName,
	I.ProductMajorVersion,
	I.ProductMinorVersion,
	I.ProductBuild,
	I.ProductRevision,
	CASE WHEN EXISTS(	SELECT 1
						FROM dbo.Databases D
						WHERE D.InstanceID = I.InstanceID
						AND D.IsActive = 1
						AND D.containment > 0
					) THEN 1 ELSE 0 END,
	I.contained_availability_group_id
FROM dbo.Instances I
OUTER APPLY(SELECT MAX(CD.SnapshotDate) AS DataDate,
				CHECKSUM_AGG(CHECKSUM(CD.Reference, CD.SnapshotDate)) AS DataChecksum
			FROM dbo.CollectionDates CD
			WHERE CD.InstanceID = I.InstanceID
			AND CD.Reference IN(SELECT Reference FROM @Collections)
			) CD
LEFT JOIN SecurityCheck.Evaluations E ON E.InstanceID = I.InstanceID
WHERE I.IsActive = 1
AND ISNULL(I.EngineEdition, 0) <> 5 /* Not Azure DB */
AND (@HasInstanceIDs = 0 OR EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = I.InstanceID))
AND (	@Force = 1
		OR E.InstanceID IS NULL
		OR E.EvaluatedWith <> @EvaluatedWith
		OR E.EvaluatedDate < DATEADD(hh, -24, @Now)
		OR CD.DataDate > ISNULL(E.DataDate, '19000101')
		OR ISNULL(CD.DataChecksum, 0) <> ISNULL(E.DataChecksum, 0) /* A collection imported late */
		OR EXISTS(SELECT 1 FROM dbo.ScheduleInfo SI WHERE SI.InstanceID = I.InstanceID AND SI.SnapshotDate > E.EvaluatedDate)
		OR @BuildReferenceUpdated > E.EvaluatedDate
	)
ORDER BY E.EvaluatedDate /* Not evaluated (NULL) first */

IF NOT EXISTS(SELECT 1 FROM #Inst)
BEGIN
	RETURN
END

CREATE TABLE #Findings(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	Item NVARCHAR(400) COLLATE DATABASE_DEFAULT NOT NULL,
	DatabaseName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	Details NVARCHAR(1000) COLLATE DATABASE_DEFAULT NULL,
	IsCritical BIT NOT NULL DEFAULT(0)
)
CREATE CLUSTERED INDEX IX_Findings ON #Findings(InstanceID, CheckID)

/* Checks that weren't evaluated for an instance: Manual, N/A or Unknown */
CREATE TABLE #NotChecked(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	Result VARCHAR(10) COLLATE DATABASE_DEFAULT NOT NULL,
	Details NVARCHAR(1000) COLLATE DATABASE_DEFAULT NULL
)
CREATE CLUSTERED INDEX IX_NotChecked ON #NotChecked(InstanceID, CheckID)

/* Notes on a check that was evaluated - something it skipped.  ResultDetails where the check is Pass or Fail. */
CREATE TABLE #Notes(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	Note NVARCHAR(1000) COLLATE DATABASE_DEFAULT NOT NULL,
	PRIMARY KEY(InstanceID, CheckID)
)

/* Thresholds for this evaluation - the instance's, the root's or the default.  CriticalThreshold NULL for none. */
SELECT I.InstanceID,
	C.CheckID,
	COALESCE(IC.Threshold, RC.Threshold, C.DefaultThreshold) AS Threshold,
	COALESCE(IC.CriticalThreshold, RC.CriticalThreshold, C.DefaultCriticalThreshold) AS CriticalThreshold
INTO #Thresholds
FROM #Inst I
CROSS JOIN SecurityCheck.Checks C
LEFT JOIN SecurityCheck.Config IC ON IC.InstanceID = I.InstanceID AND IC.CheckID = C.CheckID
LEFT JOIN SecurityCheck.Config RC ON RC.InstanceID = -1 AND RC.CheckID = C.CheckID
WHERE C.DefaultThreshold IS NOT NULL

/*
	The security configuration collection, with why registry settings might be missing.
	IsRegistryRead: the instance's registry settings were read - by the collection (IsRegistryReadable) or by the collector over WMI where the
	collection account isn't sysadmin (IsRegistryReadFromWMI).  NULL in them then means not in the registry - the default.
	IsBrowserReadable: SQL Browser's start mode and the installed instance count were read - by the collection (IsRegistryReadable) or by the
	collector over WMI where the collection account isn't sysadmin (IsBrowserReadFromWMI).  NULL in them then means not there.
*/
SELECT C.*,
	CAST(CASE WHEN C.IsRegistryReadable = 1 OR C.IsRegistryReadFromWMI = 1 THEN 1 ELSE 0 END AS BIT) AS IsRegistryRead,
	CASE WHEN I.IsLinux = 1 THEN N'Registry settings aren''t read on Linux.'
		WHEN I.IsMI = 0 AND I.IsRDS = 0 AND C.IsSysAdmin = 0 THEN N'Registry settings couldn''t be read - the collection needs sysadmin, or WMI access to the server (local administrator, with NoWMI off).'
		WHEN C.IsSysAdmin = 0 THEN N'Registry settings couldn''t be read - the collection needs sysadmin to read them.'
		ELSE N'Couldn''t be read from the registry.' END AS RegistryUnavailableReason,
	CAST(CASE WHEN C.IsRegistryReadable = 1 OR C.IsBrowserReadFromWMI = 1 THEN 1 ELSE 0 END AS BIT) AS IsBrowserReadable,
	CASE WHEN I.IsLinux = 0 AND I.IsMI = 0 AND C.IsSysAdmin = 0
		THEN N'SQL Browser''s start mode couldn''t be read - the collection needs sysadmin, or WMI access to the server (local administrator, with NoWMI off).'
		ELSE N'SQL Browser''s start mode couldn''t be read from the registry.' END AS BrowserUnavailableReason
INTO #Config
FROM SecurityCheck.InstanceConfig C
JOIN #Inst I ON I.InstanceID = C.InstanceID

/* Sysadmins - members of the sysadmin fixed server role */
SELECT RM.InstanceID,
	RM.member_principal_id AS principal_id
INTO #SysAdmins
FROM dbo.ServerRoleMembers RM
JOIN #Inst I ON I.InstanceID = RM.InstanceID
WHERE RM.role_principal_id = 3

/*
	Databases of a contained availability group (SQL 2022+), where the collection connects to the instance rather than through the AG's listener.
	- The AG has its own master & msdb, called <AG>_master & <AG>_msdb on the instance.  SystemDB is master or msdb for them: they're treated as
	  the instance's own system databases are.
	- Logins created through the listener are kept in <AG>_master, not with the instance's logins (dbo.ServerPrincipals).  The AG's users can
	  be checked against them by monitoring the AG through its listener.
	The AG's user databases are found by DatabasesHADR, its system databases by name (their HADR rows aren't matched by older agents).
*/
CREATE TABLE #ContainedAGDBs(
	DatabaseID INT NOT NULL PRIMARY KEY,
	SystemDB NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
)

INSERT INTO #ContainedAGDBs(DatabaseID, SystemDB)
SELECT D.DatabaseID,
	MAX(CASE WHEN D.name = AG.name + N'_master' THEN N'master' WHEN D.name = AG.name + N'_msdb' THEN N'msdb' END)
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
JOIN dbo.AvailabilityGroups AG ON AG.InstanceID = D.InstanceID
WHERE D.IsActive = 1
AND AG.is_contained = 1
AND (I.ContainedAGID IS NULL OR I.ContainedAGID <> AG.group_id)
AND (	D.name IN(AG.name + N'_master', AG.name + N'_msdb')
		OR EXISTS(	SELECT 1
					FROM dbo.DatabasesHADR H
					WHERE H.DatabaseID = D.DatabaseID
					AND H.group_id = AG.group_id
					)
	)
GROUP BY D.DatabaseID

/* Instance configuration (sp_configure) */
SELECT SC.InstanceID,
	O.name,
	TRY_CONVERT(INT, SC.value) AS value,
	TRY_CONVERT(INT, SC.value_in_use) AS value_in_use
INTO #SysConfig
FROM dbo.SysConfig SC
JOIN dbo.SysConfigOptions O ON O.configuration_id = SC.configuration_id
JOIN #Inst I ON I.InstanceID = SC.InstanceID
WHERE O.name IN(N'Ad Hoc Distributed Queries', N'clr enabled', N'cross db ownership chaining', N'Database Mail XPs', N'Ole Automation Procedures',
				N'remote access', N'remote admin connections', N'scan for startup procs', N'clr strict security', N'xp_cmdshell',
				N'external scripts enabled', N'default trace enabled', N'contained database authentication', N'external rest endpoint enabled')

/* Build reference for each instance's version */
SELECT I.InstanceID,
	CONCAT(I.ProductMajorVersion, '.', I.ProductMinorVersion, '.', I.ProductBuild, '.', I.ProductRevision) AS Version,
	BR.Name,
	BR.SPBehind,
	BR.CUBehind,
	BR.IsCurrentBuild,
	BR.LatestVersion,
	BR.LatestVersionPatchLevel,
	BR.SupportedUntil,
	BR.Version AS BuildReferenceVersion
INTO #Build
FROM #Inst I
OUTER APPLY(SELECT TOP(1) BR.Name,
						BR.SPBehind,
						BR.CUBehind,
						BR.IsCurrentBuild,
						BR.LatestVersion,
						BR.LatestVersionPatchLevel,
						BR.SupportedUntil,
						BR.Version
			FROM dbo.BuildReference BR
			WHERE BR.Major = I.ProductMajorVersion
			AND BR.Minor = I.ProductMinorVersion
			AND BR.Build = I.ProductBuild
			ORDER BY CASE WHEN BR.Revision = I.ProductRevision THEN 0 ELSE 1 END
			) BR
WHERE I.IsMI = 0

/******************** Patching ********************/

/* 2 Latest updates installed.  Threshold: cumulative updates behind that are allowed.  At 0, a newer security update for the build fails it too.  Critical: more cumulative updates behind than the critical threshold. */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT InstanceID, CheckID, 'N/A', N'Managed instance - kept up to date by Microsoft.'
FROM #Inst
CROSS JOIN (VALUES(1),(2)) C(CheckID)
WHERE IsMI = 1
UNION ALL
SELECT B.InstanceID, C.CheckID, 'Unknown', N'Version ' + B.Version + N' isn''t in the build reference.  It might need updating (SQL Patching tab).'
FROM #Build B
CROSS JOIN (VALUES(1),(2)) C(CheckID)
WHERE B.BuildReferenceVersion IS NULL

INSERT INTO #Findings(InstanceID, CheckID, Item, Details, IsCritical)
SELECT B.InstanceID,
	2,
	B.Version,
	LEFT(CONCAT(ISNULL(B.Name + N' ', N''),
		CASE WHEN B.SPBehind > 0 THEN CONCAT(B.SPBehind, N' service pack(s) behind. ') ELSE N'' END,
		CASE WHEN B.CUBehind > 0 THEN CONCAT(B.CUBehind, N' cumulative update(s) behind. ') ELSE N'' END,
		CASE WHEN ISNULL(B.SPBehind, 0) = 0 AND ISNULL(B.CUBehind, 0) = 0 THEN N'A newer update is available. ' ELSE N'' END,
		N'Latest: ', B.LatestVersion, ISNULL(N' (' + B.LatestVersionPatchLevel + N')', N'')), 1000),
	CASE WHEN B.CUBehind > T.CriticalThreshold THEN 1 ELSE 0 END
FROM #Build B
JOIN #Thresholds T ON T.InstanceID = B.InstanceID AND T.CheckID = 2
WHERE B.BuildReferenceVersion IS NOT NULL
AND (	B.SPBehind > 0
		OR B.CUBehind > T.Threshold
		OR (T.Threshold = 0 AND B.IsCurrentBuild = 0)
	)

/* 1 Supported version */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT B.InstanceID,
	1,
	B.Version,
	ISNULL(B.Name + N' - ', N'') + N'support ended ' + CONVERT(NVARCHAR(10), B.SupportedUntil, 23) + N'.  It no longer gets security updates.'
FROM #Build B
WHERE B.SupportedUntil < @Now

/******************** Surface area ********************/

/* Instance configuration options that should have a particular value */
DECLARE @ConfigChecks TABLE(CheckID INT PRIMARY KEY, name NVARCHAR(35) NOT NULL, Expected INT NOT NULL)
INSERT INTO @ConfigChecks(CheckID, name, Expected)
VALUES(7, N'xp_cmdshell', 0),
	(8, N'Ole Automation Procedures', 0),
	(9, N'external scripts enabled', 0),
	(10, N'Ad Hoc Distributed Queries', 0),
	(11, N'remote access', 0),
	(12, N'remote admin connections', 0),
	(13, N'Database Mail XPs', 0),
	(14, N'clr enabled', 0),
	(15, N'clr strict security', 1),
	(16, N'cross db ownership chaining', 0),
	(18, N'scan for startup procs', 0),
	(63, N'default trace enabled', 1)

INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT SC.InstanceID,
	CC.CheckID,
	CC.name,
	CONCAT(N'Configured value ', SC.value, N', value in use ', SC.value_in_use, N'.  Should be ', CC.Expected, N'.')
FROM @ConfigChecks CC
JOIN #SysConfig SC ON SC.name = CC.name
WHERE (SC.value <> CC.Expected OR SC.value_in_use <> CC.Expected)

/* The option isn't on the instance (version) */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, CC.CheckID, 'N/A', N'''' + CC.name + N''' isn''t available on this instance.'
FROM #Inst I
CROSS JOIN @ConfigChecks CC
WHERE EXISTS(SELECT 1 FROM #SysConfig SC WHERE SC.InstanceID = I.InstanceID)
AND NOT EXISTS(SELECT 1 FROM #SysConfig SC WHERE SC.InstanceID = I.InstanceID AND SC.name = CC.name)

/* 14 CLR: clr strict security means only signed (trusted) assemblies can be loaded */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT SC.InstanceID, 14, 'N/A', N'''clr strict security'' is enabled.'
FROM #SysConfig SC
WHERE SC.name = N'clr strict security'
AND SC.value = 1
AND SC.value_in_use = 1

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, 12, 'N/A', N'Clustered instance - the dedicated admin connection needs to accept remote connections.'
FROM #Inst I
WHERE I.IsClustered = 1

/* Checks that don't apply to Amazon RDS (configured by AWS) */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, C.CheckID, 'N/A', N'Doesn''t apply to Amazon RDS.'
FROM #Inst I
CROSS JOIN (VALUES(8),(12),(18),(28),(30),(44),(45),(48),(50),(51),(67),(74)) C(CheckID)
WHERE I.IsRDS = 1

/* Checks that don't apply to a managed instance (configured by Microsoft) */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, C.CheckID, 'N/A', N'Doesn''t apply to a managed instance.'
FROM #Inst I
CROSS JOIN (VALUES(4),(5),(6),(28),(48),(49),(50),(51),(52),(53),(54),(56),(62),(64),(67)) C(CheckID)
WHERE I.IsMI = 1

/* Checks that don't apply on Linux */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, C.CheckID, 'N/A', N'Doesn''t apply on Linux.'
FROM #Inst I
CROSS JOIN (VALUES(48),(50),(51),(67)) C(CheckID)
WHERE I.IsLinux = 1

/* 20 TRUSTWORTHY & 21 TRUSTWORTHY with a sysadmin owner.  msdb (and a contained AG's msdb) needs TRUSTWORTHY. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 20, D.name, D.name, N'TRUSTWORTHY is ON.'
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND D.is_trustworthy_on = 1
AND ISNULL(CAG.SystemDB, D.name) <> N'msdb'
UNION ALL
SELECT D.InstanceID, 21, D.name, D.name, N'TRUSTWORTHY is ON and the owner (' + O.name + N') is a sysadmin.  Code in the database can run with sysadmin permissions.'
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
JOIN dbo.ServerPrincipals O ON O.InstanceID = D.InstanceID AND O.sid = D.owner_sid
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND D.is_trustworthy_on = 1
AND ISNULL(CAG.SystemDB, D.name) <> N'msdb'
AND (O.sid = 0x01 OR EXISTS(SELECT 1 FROM #SysAdmins SA WHERE SA.InstanceID = O.InstanceID AND SA.principal_id = O.principal_id))

/* 29 sa disabled, 30 sa renamed, 31 no login called sa */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT P.InstanceID, 29, P.name, N'The built-in sa login (SID 0x01) is enabled.'
FROM dbo.ServerPrincipals P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.sid = 0x01
AND P.is_disabled = 0
UNION ALL
SELECT P.InstanceID, 30, P.name, N'The built-in sa login (SID 0x01) is still called sa.'
FROM dbo.ServerPrincipals P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.sid = 0x01
AND P.name = N'sa'
UNION ALL
SELECT P.InstanceID, 31, P.name, CASE WHEN P.sid = 0x01 THEN N'The built-in sa login.' ELSE N'A login called sa (not the built-in sa login).' END
FROM dbo.ServerPrincipals P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.name = N'sa'

/* 23 AUTO_CLOSE on contained databases */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 23, D.name, D.name, N'Contained database with AUTO_CLOSE ON.'
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
WHERE D.IsActive = 1
AND D.containment > 0
AND D.is_auto_close_on = 1

/* 17 Contained database authentication is only needed for contained databases */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT SC.InstanceID, 17, SC.name, N'Enabled, but there are no contained databases.'
FROM #SysConfig SC
JOIN #Inst I ON I.InstanceID = SC.InstanceID
WHERE SC.name = N'contained database authentication'
AND SC.value_in_use = 1
AND I.HasContainedDB = 0

/* 22 Database ownership chaining on user databases.  master, msdb & tempdb (and a contained AG's master & msdb) have it on by default. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 22, D.name, D.name, N'DB_CHAINING is ON.'
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND D.is_db_chaining_on = 1
AND ISNULL(CAG.SystemDB, D.name) NOT IN(N'master', N'msdb', N'tempdb')

/* 19 Startup procedures.  Integration Services creates sp_ssis_startup. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 19, O.name, N'master', N'Runs when SQL Server starts.'
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'STARTUP_PROC'
AND O.name <> N'dbo.sp_ssis_startup'

/*
	71 The xp_cmdshell proxy account lets logins that aren't sysadmin run operating system commands as its Windows account (where they can execute
	xp_cmdshell).  Critical where xp_cmdshell is enabled.  Credentials can only be seen with VIEW ANY DEFINITION.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, Details, IsCritical)
SELECT C.InstanceID,
	71,
	N'##xp_cmdshell_proxy_account##',
	CASE WHEN XP.value_in_use = 1 THEN N'The xp_cmdshell proxy account exists and xp_cmdshell is enabled.'
		ELSE N'The xp_cmdshell proxy account exists.  xp_cmdshell is disabled, but the proxy is used as soon as it''s enabled.' END,
	CASE WHEN XP.value_in_use = 1 THEN 1 ELSE 0 END
FROM #Config C
LEFT JOIN #SysConfig XP ON XP.InstanceID = C.InstanceID AND XP.name = N'xp_cmdshell'
WHERE C.XpCmdShellProxyExists = 1

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 71, 'Unknown', N'The collection needs VIEW ANY DEFINITION to see credentials.'
FROM #Config C
WHERE C.CanViewDefinitions = 0
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = C.InstanceID AND F.CheckID = 71)

/* 72 Trusted assemblies (SQL 2017+) load without being signed, even with 'clr strict security'.  Reading them needs VIEW SERVER STATE. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 72, O.name, N'master', N'Loads without a signature, even with ''clr strict security''.' + ISNULL(N'  ' + O.details, N'')
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'TRUSTED_ASSEMBLY'

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, 72, 'N/A', N'Trusted assemblies were added in SQL Server 2017.'
FROM #Inst I
WHERE I.ProductMajorVersion < 14
AND I.IsMI = 0
UNION ALL
SELECT C.InstanceID, 72, 'Unknown', N'The collection needs VIEW SERVER STATE to see trusted assemblies.'
FROM #Config C
WHERE C.CanViewServerState = 0

/* 73 Extended stored procedures added to master load a DLL into the SQL Server process.  Seeing them needs VIEW ANY DEFINITION. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 73, O.name, N'master', N'Runs code from ' + ISNULL(O.details, N'a DLL') + N' inside the SQL Server process.'
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'EXTENDED_PROC'

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 73, 'Unknown', N'The collection needs VIEW ANY DEFINITION to see extended stored procedures.'
FROM #Config C
WHERE C.CanViewDefinitions = 0
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = C.InstanceID AND F.CheckID = 73)

/******************** Logins, users & permissions ********************/

/* 28 Windows authentication mode */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT I.InstanceID, 28, N'Server authentication', N'SQL Server and Windows Authentication mode (mixed mode).'
FROM #Inst I
WHERE I.IsIntegratedSecurityOnly = 0

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, 28, 'Unknown', N'The authentication mode hasn''t been collected.'
FROM #Inst I
WHERE I.IsIntegratedSecurityOnly IS NULL

/* 24 guest has CONNECT.  It's needed in master, msdb & tempdb (a contained AG's master & msdb, and rdsadmin on RDS). */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 24, D.name, D.name, N'The guest user has CONNECT (' + P.state_desc + N').'
FROM dbo.DatabasePermissions P
JOIN dbo.Databases D ON D.DatabaseID = P.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND P.grantee_principal_id = 2
AND P.class = 0
AND P.permission_name = N'CONNECT'
AND P.state IN('G','W')
AND ISNULL(CAG.SystemDB, D.name) NOT IN(N'master', N'msdb', N'tempdb')
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')

/*
	25 Orphaned users - SQL users whose SID doesn't match a login.  Not users without a login, or users for certificates/keys.
	authentication_type isn't collected before SQL 2012 - SQL login SIDs are 16 bytes, and users without a login have longer ones.
	Not a contained AG's databases, where its logins (in <AG>_master) aren't collected - see #ContainedAGDBs.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 25, D.name + N'.' + DP.name, D.name, N'SQL user without a login - its SID doesn''t match a login.'
FROM dbo.DatabasePrincipals DP
JOIN dbo.Databases D ON D.DatabaseID = DP.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND DP.type = 'S'
AND DP.principal_id > 4
AND DP.sid IS NOT NULL
AND (DP.authentication_type = 1 OR (DP.authentication_type IS NULL AND DATALENGTH(DP.sid) <= 16))
AND NOT (ISNULL(D.is_cdc_enabled, 0) = 1 AND DP.name = N'cdc')
AND NOT EXISTS(	SELECT 1
				FROM dbo.ServerPrincipals SP
				WHERE SP.InstanceID = D.InstanceID
				AND SP.sid = DP.sid
				)
AND NOT EXISTS(SELECT 1 FROM #ContainedAGDBs CAG WHERE CAG.DatabaseID = D.DatabaseID)

/* 26 SQL authentication in contained databases */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 26, D.name + N'.' + DP.name, D.name, N'Contained database user with a password.'
FROM dbo.DatabasePrincipals DP
JOIN dbo.Databases D ON D.DatabaseID = DP.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
WHERE D.IsActive = 1
AND D.containment > 0
AND DP.authentication_type = 2

/* 4-6 Service accounts.  Whether an account is a local administrator can't be seen from SQL Server. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT S.InstanceID,
	CASE WHEN S.servicename LIKE N'SQL Server Agent (%' THEN 5 WHEN S.servicename LIKE N'SQL Full-text Filter Daemon Launcher (%' THEN 6 ELSE 4 END,
	S.servicename,
	N'Runs as ' + S.service_account + N'.'
FROM dbo.ServerServices S
JOIN #Inst I ON I.InstanceID = S.InstanceID
WHERE (S.servicename LIKE N'SQL Server (%' OR S.servicename LIKE N'SQL Server Agent (%' OR S.servicename LIKE N'SQL Full-text Filter Daemon Launcher (%')
AND S.service_account IN(N'LocalSystem', N'.\LocalSystem', N'NT AUTHORITY\SYSTEM', N'NT AUTHORITY\LocalSystem')

/* 43 The public server role has only its default permissions: VIEW ANY DATABASE and CONNECT on the default endpoints */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT P.InstanceID,
	43,
	LEFT(P.permission_name + N' on ' + ISNULL(P.class_desc, CAST(P.class AS NVARCHAR(10)))
		+ CASE WHEN P.class = 101 THEN N' ' + ISNULL(G.name, CAST(P.major_id AS NVARCHAR(20)))
				WHEN P.class <> 100 THEN N' ' + CAST(P.major_id AS NVARCHAR(20))
				ELSE N'' END, 400),
	P.state_desc + N' ' + P.permission_name + N' to public.'
FROM dbo.ServerPermissions P
JOIN #Inst I ON I.InstanceID = P.InstanceID
LEFT JOIN dbo.ServerPrincipals G ON P.class = 101 AND G.InstanceID = P.InstanceID AND G.principal_id = P.major_id
WHERE P.grantee_principal_id = 2
AND P.state IN('G','W')
AND NOT (P.permission_name = N'VIEW ANY DATABASE' AND P.class = 100)
AND NOT (P.permission_name = N'CONNECT' AND P.class = 105 AND P.major_id BETWEEN 2 AND 5)

/* 32 BUILTIN logins (BUILTIN\Administrators is needed on RDS), 33 local Windows groups */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT P.InstanceID, 32, P.name, P.type_desc
FROM dbo.ServerPrincipals P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.name LIKE N'BUILTIN\%'
AND NOT (I.IsRDS = 1 AND P.name = N'BUILTIN\Administrators')
UNION ALL
SELECT P.InstanceID, 33, P.name, N'Local Windows group.'
FROM dbo.ServerPrincipals P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.type = 'G'
AND (	LEFT(P.name, LEN(I.MachineName) + 1) = I.MachineName + N'\'
		OR LEFT(P.name, LEN(I.ComputerNamePhysicalNetBIOS) + 1) = I.ComputerNamePhysicalNetBIOS + N'\'
	)

/* 45 SQL Agent proxies the msdb public role can use */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 45, O.name, N'msdb', N'SQL Agent proxy granted to the public role.'
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'PUBLIC_PROXY'

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 45, 'Unknown', N'The collection couldn''t read the SQL Agent proxies in msdb.'
FROM #Config C
WHERE C.MsdbProxiesReadable = 0

/*
	40 sysadmin & 41 securityadmin (which can grant itself anything) members.  Exclude approved administrators.
	Built in: sa, the NT SERVICE logins that SQL Server setup creates, ## certificate logins and rdsa on RDS.
	The Database Engine & Agent get their access from their NT SERVICE login, whichever account they run as.  So the account itself doesn't need to
	be a member, and is reported if it is: anything else that uses the account would have the same access.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT RM.InstanceID,
	CASE RM.role_principal_id WHEN 3 THEN 40 ELSE 41 END,
	M.name,
	N'Member of ' + CASE RM.role_principal_id WHEN 3 THEN N'sysadmin' ELSE N'securityadmin' END + ISNULL(N' (' + M.type_desc + N')', N'') + N'.'
		+ CASE WHEN EXISTS(	SELECT 1
							FROM dbo.ServerServices S
							WHERE S.InstanceID = RM.InstanceID
							AND S.service_account = M.name
							AND (S.servicename LIKE N'SQL Server (%' OR S.servicename LIKE N'SQL Server Agent (%')
							)
				THEN N'  The Database Engine or SQL Agent runs as this account, but gets its access from its NT SERVICE login.'
				ELSE N'' END
FROM dbo.ServerRoleMembers RM
JOIN #Inst I ON I.InstanceID = RM.InstanceID
JOIN dbo.ServerPrincipals M ON M.InstanceID = RM.InstanceID AND M.principal_id = RM.member_principal_id
WHERE RM.role_principal_id IN(3, 4)
AND ISNULL(M.sid, 0x00) <> 0x01
AND M.name NOT IN(N'NT SERVICE\SQLWriter', N'NT SERVICE\Winmgmt', N'NT SERVICE\MSSQLSERVER', N'NT SERVICE\SQLSERVERAGENT')
AND M.name NOT LIKE N'NT SERVICE\MSSQL$%' /* Named instances */
AND M.name NOT LIKE N'NT SERVICE\SQLAgent$%'
AND M.name NOT LIKE N'##%##'
AND NOT (I.IsRDS = 1 AND M.name = N'rdsa')

/*
	44 Members of the msdb admin roles, which can be used to elevate to sysadmin: msdb has to be TRUSTWORTHY and is normally owned by sa.  The SQL
	Agent roles aren't included - they're for running jobs, and PolicyAdministratorRole is a member of SQLAgentOperatorRole by default.  A contained
	AG has its own msdb.
	74 Members of the msdb Integration Services & data collector admin roles, which can change SSIS packages that SQL Agent runs.
	MS_DataCollectorInternalUser is a member of dc_admin by default.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID,
	CASE WHEN R.name IN(N'db_ssisadmin', N'dc_admin') THEN 74 ELSE 44 END,
	D.name + N'.' + M.name,
	D.name,
	N'Member of ' + R.name + N'.'
FROM dbo.DatabaseRoleMembers RM
JOIN dbo.Databases D ON D.DatabaseID = RM.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
JOIN dbo.DatabasePrincipals R ON R.DatabaseID = RM.DatabaseID AND R.principal_id = RM.role_principal_id
JOIN dbo.DatabasePrincipals M ON M.DatabaseID = RM.DatabaseID AND M.principal_id = RM.member_principal_id
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE (D.name = N'msdb' OR CAG.SystemDB = N'msdb')
AND D.IsActive = 1
AND R.name IN(N'db_owner', N'db_securityadmin', N'db_ddladmin', N'db_datawriter', N'db_ssisadmin', N'dc_admin')
AND M.name <> N'dbo'
AND NOT (R.name = N'dc_admin' AND M.name = N'MS_DataCollectorInternalUser')

/*
	Without access to msdb its users aren't collected, and without VIEW ANY DEFINITION only the collection's own role memberships are - so finding no
	members isn't a pass.  A member that's seen still fails.
*/
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID,
	CK.CheckID,
	'Unknown',
	CASE WHEN M.IsCollected = 0 THEN N'The collection couldn''t read the users in msdb.' ELSE N'The collection needs VIEW ANY DEFINITION to see every role member in msdb.' END
FROM #Inst I
CROSS JOIN (VALUES(44),(74)) CK(CheckID)
CROSS APPLY(SELECT CASE WHEN EXISTS(SELECT 1
									FROM dbo.Databases D
									JOIN dbo.DatabasePrincipals DP ON DP.DatabaseID = D.DatabaseID
									WHERE D.InstanceID = I.InstanceID
									AND D.name = N'msdb'
									AND D.IsActive = 1
									) THEN 1 ELSE 0 END AS IsCollected
			) M
LEFT JOIN #Config C ON C.InstanceID = I.InstanceID
WHERE (M.IsCollected = 0 OR C.CanViewDefinitions = 0)
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = I.InstanceID AND F.CheckID = CK.CheckID)

/* 42 CONTROL SERVER (equivalent to sysadmin) */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT P.InstanceID, 42, ISNULL(G.name, CAST(P.grantee_principal_id AS NVARCHAR(20))), P.state_desc + N' CONTROL SERVER' + ISNULL(N' (' + G.type_desc + N')', N'') + N'.'
FROM dbo.ServerPermissions P
JOIN #Inst I ON I.InstanceID = P.InstanceID
LEFT JOIN dbo.ServerPrincipals G ON G.InstanceID = P.InstanceID AND G.principal_id = P.grantee_principal_id
WHERE P.permission_name = N'CONTROL SERVER'
AND P.state IN('G','W')
AND ISNULL(G.name, N'') <> N'##MS_PolicySigningCertificate##'

/*
	69 Privileged server permissions:
	- Server permissions to act as any login, manage logins, server roles, credentials & linked servers, change settings (xp_cmdshell...) or audits,
	  or create assemblies that run outside SQL Server's sandbox.
	- IMPERSONATE, CONTROL, ALTER or TAKE OWNERSHIP on a login with sysadmin or CONTROL SERVER.
	- Members of the fixed server roles with some of them: serveradmin (ALTER SETTINGS), setupadmin (ALTER ANY LINKED SERVER) and ##MS_LoginManager##.
	One finding per login or role, critical where it can act as a sysadmin (IMPERSONATE ANY LOGIN, control of a sysadmin login).  Not for sysadmins,
	CONTROL SERVER (42), public (43), ## logins & roles, NT SERVICE accounts or rdsa on RDS.
*/
CREATE TABLE #Privileged(
	InstanceID INT NOT NULL,
	principal_id INT NOT NULL,
	Reason NVARCHAR(400) COLLATE DATABASE_DEFAULT NOT NULL,
	IsCritical BIT NOT NULL
)

SELECT P.InstanceID, P.grantee_principal_id AS principal_id
INTO #ControlServer
FROM dbo.ServerPermissions P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.permission_name = N'CONTROL SERVER'
AND P.class = 100
AND P.state IN('G','W')

INSERT INTO #Privileged(InstanceID, principal_id, Reason, IsCritical)
SELECT P.InstanceID, P.grantee_principal_id, P.state_desc + N' ' + P.permission_name, CASE WHEN P.permission_name = N'IMPERSONATE ANY LOGIN' THEN 1 ELSE 0 END
FROM dbo.ServerPermissions P
JOIN #Inst I ON I.InstanceID = P.InstanceID
WHERE P.class = 100
AND P.state IN('G','W')
AND P.permission_name IN(N'ALTER ANY LOGIN', N'IMPERSONATE ANY LOGIN', N'ALTER ANY SERVER ROLE', N'ALTER ANY CREDENTIAL', N'ALTER ANY LINKED SERVER',
						N'ALTER SETTINGS', N'ALTER ANY SERVER AUDIT', N'UNSAFE ASSEMBLY', N'EXTERNAL ACCESS ASSEMBLY')
UNION ALL
SELECT P.InstanceID,
	P.grantee_principal_id,
	P.state_desc + N' ' + P.permission_name + N' on ' + ISNULL(T.name, CAST(P.major_id AS NVARCHAR(20))) + N' (' + CASE WHEN SA.principal_id IS NOT NULL THEN N'sysadmin' ELSE N'CONTROL SERVER' END + N')',
	1
FROM dbo.ServerPermissions P
JOIN #Inst I ON I.InstanceID = P.InstanceID
LEFT JOIN dbo.ServerPrincipals T ON T.InstanceID = P.InstanceID AND T.principal_id = P.major_id
LEFT JOIN #SysAdmins SA ON SA.InstanceID = P.InstanceID AND SA.principal_id = P.major_id
WHERE P.class = 101
AND P.state IN('G','W')
AND P.permission_name IN(N'IMPERSONATE', N'CONTROL', N'ALTER', N'TAKE OWNERSHIP')
AND P.major_id <> P.grantee_principal_id
AND (	SA.principal_id IS NOT NULL
		OR EXISTS(SELECT 1 FROM #ControlServer CS WHERE CS.InstanceID = P.InstanceID AND CS.principal_id = P.major_id)
	)
UNION ALL
SELECT RM.InstanceID, RM.member_principal_id, N'Member of ' + R.name, 0
FROM dbo.ServerRoleMembers RM
JOIN #Inst I ON I.InstanceID = RM.InstanceID
JOIN dbo.ServerPrincipals R ON R.InstanceID = RM.InstanceID AND R.principal_id = RM.role_principal_id
WHERE R.name IN(N'serveradmin', N'setupadmin', N'##MS_LoginManager##')
AND R.type = 'R'

INSERT INTO #Findings(InstanceID, CheckID, Item, Details, IsCritical)
SELECT G.InstanceID,
	69,
	G.name,
	LEFT(STUFF((SELECT N'; ' + PV.Reason
				FROM #Privileged PV
				WHERE PV.InstanceID = G.InstanceID
				AND PV.principal_id = G.principal_id
				ORDER BY PV.Reason
				FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') + ISNULL(N' (' + G.type_desc + N').', N'.'), 1000),
	CASE WHEN EXISTS(SELECT 1 FROM #Privileged PV WHERE PV.InstanceID = G.InstanceID AND PV.principal_id = G.principal_id AND PV.IsCritical = 1) THEN 1 ELSE 0 END
FROM dbo.ServerPrincipals G
JOIN #Inst I ON I.InstanceID = G.InstanceID
WHERE EXISTS(SELECT 1 FROM #Privileged PV WHERE PV.InstanceID = G.InstanceID AND PV.principal_id = G.principal_id)
AND G.principal_id <> 2
AND G.name NOT LIKE N'##%##'
AND G.name NOT LIKE N'NT SERVICE\%'
AND NOT (I.IsRDS = 1 AND G.name = N'rdsa')
AND NOT EXISTS(SELECT 1 FROM #SysAdmins SA WHERE SA.InstanceID = G.InstanceID AND SA.principal_id = G.principal_id)
AND NOT EXISTS(SELECT 1 FROM #ControlServer CS WHERE CS.InstanceID = G.InstanceID AND CS.principal_id = G.principal_id)

/*
	47 EXECUTE ANY EXTERNAL ENDPOINT - the database permission sp_invoke_external_rest_endpoint requires.  SQL Server 2025+.
	N/A where calling external endpoints is disabled ('external rest endpoint enabled', off by default).
*/
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, 47, 'N/A', N'sp_invoke_external_rest_endpoint was added in SQL Server 2025.'
FROM #Inst I
WHERE I.ProductMajorVersion < 17
AND I.IsMI = 0
UNION ALL
SELECT SC.InstanceID, 47, 'N/A', N'Calling external REST endpoints is disabled (''external rest endpoint enabled'' is 0).'
FROM #SysConfig SC
WHERE SC.name = N'external rest endpoint enabled'
AND SC.value_in_use = 0

INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID,
	47,
	D.name + N'.' + ISNULL(G.name, CAST(P.grantee_principal_id AS NVARCHAR(20))),
	D.name,
	P.state_desc + N' EXECUTE ANY EXTERNAL ENDPOINT' + ISNULL(N' (' + G.type_desc + N')', N'') + N'.'
FROM dbo.DatabasePermissions P
JOIN dbo.Databases D ON D.DatabaseID = P.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN dbo.DatabasePrincipals G ON G.DatabaseID = P.DatabaseID AND G.principal_id = P.grantee_principal_id
WHERE D.IsActive = 1
AND P.class = 0
AND P.permission_name = N'EXECUTE ANY EXTERNAL ENDPOINT'
AND P.state IN('G','W')

/* 27 Permissions granted to public in user databases.  Not those every database grants to public (Always Encrypted key metadata, SQL 2016+). */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID,
	27,
	LEFT(D.name + N'.' + P.permission_name + ISNULL(N' on ' + ISNULL(P.schema_name + N'.', N'') + P.object_name, N''), 400),
	D.name,
	LEFT(P.state_desc + N' ' + P.permission_name + ISNULL(N' on ' + ISNULL(P.class_desc + N' ', N'') + ISNULL(P.schema_name + N'.', N'') + P.object_name, N'') + N' to public.', 1000)
FROM dbo.DatabasePermissions P
JOIN dbo.Databases D ON D.DatabaseID = P.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND D.database_id > 4
AND CAG.SystemDB IS NULL
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')
AND P.grantee_principal_id = 0
AND P.state IN('G','W')
AND P.major_id >= 0
AND NOT (P.class = 0 AND P.permission_name IN(N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION'))

/* 46 Linked servers that connect every login as the same remote login */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT L.InstanceID,
	46,
	L.linked_server,
	LEFT(N'Every login connects as ' + L.remote_name + ISNULL(N' to ' + NULLIF(L.data_source, N''), N'') + N'.', 1000)
FROM SecurityCheck.LinkedServerLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.local_principal_id = 0
AND L.uses_self_credential = 0
AND L.remote_name IS NOT NULL

/******************** Passwords ********************/

/* 35 CHECK_EXPIRATION for enabled SQL logins with sysadmin or CONTROL SERVER (rdsa is managed by RDS).  Not disabled logins such as a disabled sa. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT L.InstanceID,
	35,
	L.name,
	N'CHECK_EXPIRATION is OFF for a login with ' + CASE WHEN SA.principal_id IS NOT NULL THEN N'sysadmin.' ELSE N'CONTROL SERVER.' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
LEFT JOIN #SysAdmins SA ON SA.InstanceID = L.InstanceID AND SA.principal_id = L.principal_id
WHERE L.is_expiration_checked = 0
AND L.is_disabled = 0
AND NOT (I.IsRDS = 1 AND L.name = N'rdsa')
AND (	SA.principal_id IS NOT NULL
		OR EXISTS(	SELECT 1
					FROM dbo.ServerPermissions P
					WHERE P.InstanceID = L.InstanceID
					AND P.grantee_principal_id = L.principal_id
					AND P.permission_name = N'CONTROL SERVER'
					AND P.state IN('G','W')
					)
	)

/*
	34 CHECK_POLICY, 36 blank password, 37 password the same as the login name, 68 common password (or a variant of the login name),
	70 SHA-1 password hash.  A login that fails 36 or 37 isn't reported again for 68.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT L.InstanceID, 34, L.name, N'CHECK_POLICY is OFF.' + CASE WHEN L.is_disabled = 1 THEN N'  The login is disabled.' ELSE N'' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.is_policy_checked = 0
UNION ALL
SELECT L.InstanceID, 36, L.name, N'The password is blank.' + CASE WHEN L.is_disabled = 1 THEN N'  The login is disabled.' ELSE N'' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.is_password_blank = 1
UNION ALL
SELECT L.InstanceID, 37, L.name, N'The password is the same as the login name.' + CASE WHEN L.is_disabled = 1 THEN N'  The login is disabled.' ELSE N'' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.is_password_login_name = 1
UNION ALL
SELECT L.InstanceID, 68, L.name, N'The password is a common one, or the login name with a number or symbol added.  Change it now - it''s one of the first an attacker would try.' + CASE WHEN L.is_disabled = 1 THEN N'  The login is disabled.' ELSE N'' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.is_password_common = 1
AND L.is_password_blank = 0
AND L.is_password_login_name = 0
UNION ALL
SELECT L.InstanceID, 70, L.name, N'The password is hashed with SHA-1 - the login was created before SQL Server 2012 and its password hasn''t been changed since.' + CASE WHEN L.is_disabled = 1 THEN N'  The login is disabled.' ELSE N'' END
FROM SecurityCheck.SQLLogins L
JOIN #Inst I ON I.InstanceID = L.InstanceID
WHERE L.is_password_hash_sha1 = 1

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, CK.CheckID, 'Unknown', N'The collection needs CONTROL SERVER to check passwords.'
FROM #Config C
CROSS JOIN (VALUES(36),(37),(68),(70)) CK(CheckID)
WHERE C.HasControlServer = 0

/*
	68 isn't checked for SQL 2025 (PBKDF2) password hashes - each comparison is deliberately slow (SQLSecurityConfig.sql).  Unknown where no login's
	password could be tried against the list, otherwise a note.  Blank passwords and the login name are still checked (36, 37).
*/
;WITH Skipped AS (
	SELECT L.InstanceID,
		COUNT(CASE WHEN L.is_password_common IS NULL THEN 1 END) AS SkippedCount,
		COUNT(*) AS LoginCount
	FROM SecurityCheck.SQLLogins L
	JOIN #Inst I ON I.InstanceID = L.InstanceID
	WHERE L.password_hash_version >= 3
	OR L.is_password_common IS NOT NULL
	GROUP BY L.InstanceID
)
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT S.InstanceID, 68, 'Unknown', N'SQL Server 2025 password hashes (PBKDF2) are too slow to try the common passwords against.  Blank passwords and the login name are checked (36, 37).'
FROM Skipped S
WHERE S.SkippedCount = S.LoginCount
AND S.SkippedCount > 0
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = S.InstanceID AND F.CheckID = 68)
AND NOT EXISTS(SELECT 1 FROM #NotChecked NC WHERE NC.InstanceID = S.InstanceID AND NC.CheckID = 68) /* Without CONTROL SERVER, that's the reason */

;WITH Skipped AS (
	SELECT L.InstanceID,
		COUNT(*) AS SkippedCount
	FROM SecurityCheck.SQLLogins L
	JOIN #Inst I ON I.InstanceID = L.InstanceID
	WHERE L.password_hash_version >= 3
	AND L.is_password_common IS NULL
	GROUP BY L.InstanceID
)
INSERT INTO #Notes(InstanceID, CheckID, Note)
SELECT S.InstanceID, 68, CONCAT(S.SkippedCount, N' login(s) with a SQL Server 2025 password hash (PBKDF2) weren''t tried against the common passwords - too slow.  Blank passwords and the login name are checked (36, 37).')
FROM Skipped S
WHERE NOT EXISTS(SELECT 1 FROM #NotChecked NC WHERE NC.InstanceID = S.InstanceID AND NC.CheckID = 68)

/* 38 Password age.  Threshold & critical threshold: days. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details, IsCritical)
SELECT P.InstanceID,
	38,
	P.name,
	CONCAT(N'Password last changed ', DATEDIFF(d, P.password_last_set_time, @Now), N' days ago (', CONVERT(NVARCHAR(10), P.password_last_set_time, 23), N').'),
	CASE WHEN P.password_last_set_time < DATEADD(d, -T.CriticalThreshold, @Now) THEN 1 ELSE 0 END
FROM dbo.ServerPrincipals P
JOIN #Thresholds T ON T.InstanceID = P.InstanceID AND T.CheckID = 38
WHERE P.type = 'S'
AND P.is_disabled = 0
AND P.name NOT LIKE N'##%##'
AND P.password_last_set_time < DATEADD(d, -T.Threshold, @Now)

/*
	Without VIEW ANY DEFINITION the collection only sees its own login, sa and the fixed server roles - in sys.sql_logins (SecurityConfig) and in the
	server principals, role members and permissions collected.  Checks of logins that can't be seen would pass, so they're Unknown unless something
	that's seen fails them.  Orphaned users (25) are Unknown either way: a user whose login can't be seen looks orphaned.
	After the checks of logins, so what they found is known.
*/
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, CK.CheckID, 'Unknown', N'The collection needs VIEW ANY DEFINITION to see every login.'
FROM #Config C
CROSS JOIN (VALUES(21),(32),(33),(34),(35),(38),(40),(41),(42),(69)) CK(CheckID)
WHERE C.CanViewDefinitions = 0
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = C.InstanceID AND F.CheckID = CK.CheckID)
UNION ALL
SELECT C.InstanceID, 25, 'Unknown', N'The collection needs VIEW ANY DEFINITION to see every login - users whose login can''t be seen would look orphaned.'
FROM #Config C
WHERE C.CanViewDefinitions = 0

/******************** Auditing ********************/

/* 64 Error logs kept.  Threshold & critical threshold: minimum number of files.  SQL Server keeps 6 if it's not set in the registry or is set lower (-1 for no limit in SSMS). */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details, IsCritical)
SELECT C.InstanceID,
	64,
	N'NumErrorLogs',
	CONCAT(K.Kept, N' error log files are kept', CASE WHEN ISNULL(C.NumErrorLogs, 0) < 6 THEN N' (the default)' ELSE N'' END, N'.  At least ', T.Threshold, N' should be.'),
	CASE WHEN K.Kept < T.CriticalThreshold THEN 1 ELSE 0 END
FROM #Config C
CROSS APPLY(SELECT CASE WHEN C.NumErrorLogs >= 6 THEN C.NumErrorLogs ELSE 6 END AS Kept) K
JOIN #Thresholds T ON T.InstanceID = C.InstanceID AND T.CheckID = 64
WHERE (C.NumErrorLogs IS NOT NULL OR C.IsRegistryRead = 1)
AND K.Kept < T.Threshold

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 64, 'Unknown', C.RegistryUnavailableReason
FROM #Config C
WHERE C.NumErrorLogs IS NULL
AND C.IsRegistryRead = 0

/* 62 Login auditing: failed logins (2) or both (3) */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID, 62, N'Login auditing', N'Login auditing is set to ' + CASE C.AuditLevel WHEN 0 THEN N'None' WHEN 1 THEN N'Successful logins only' ELSE CAST(C.AuditLevel AS NVARCHAR(10)) END + N'.'
FROM #Config C
WHERE C.AuditLevel NOT IN(2, 3)

/* Unknown where it isn't in the registry, rather than assuming what SQL Server does without it */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID,
	62,
	'Unknown',
	CASE WHEN C.IsRegistryRead = 1 THEN N'Login auditing (AuditLevel) isn''t set in the registry.  Set it in server properties > Security.'
		ELSE C.RegistryUnavailableReason END
FROM #Config C
WHERE C.AuditLevel IS NULL

/*
	60 A server audit captures logins and changes to security, success and failure.  The audit and its specification are enabled.
	Database authentication is only needed where there are contained databases.
*/
DECLARE @AuditGroups TABLE(audit_action_name NVARCHAR(128) PRIMARY KEY, ContainedOnly BIT NOT NULL)
INSERT INTO @AuditGroups(audit_action_name, ContainedOnly)
VALUES(N'AUDIT_CHANGE_GROUP', 0),
	(N'FAILED_LOGIN_GROUP', 0),
	(N'SUCCESSFUL_LOGIN_GROUP', 0),
	(N'DATABASE_ROLE_MEMBER_CHANGE_GROUP', 0),
	(N'SERVER_ROLE_MEMBER_CHANGE_GROUP', 0),
	(N'SERVER_OPERATION_GROUP', 0),
	(N'SUCCESSFUL_DATABASE_AUTHENTICATION_GROUP', 1),
	(N'FAILED_DATABASE_AUTHENTICATION_GROUP', 1)

INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID,
	60,
	G.audit_action_name,
	CASE WHEN A.audit_name IS NULL THEN N'Not captured by a server audit.'
		ELSE LEFT(N'Captured by audit ' + A.audit_name + ISNULL(N' (specification ' + A.specification_name + N')', N'') + N', but '
				+ CASE WHEN ISNULL(A.is_audit_enabled, 0) = 0 THEN N'the audit is disabled.'
					WHEN ISNULL(A.is_specification_enabled, 0) = 0 THEN N'the specification is disabled.'
					ELSE N'only ' + ISNULL(A.audited_result, N'?') + N' is audited.' END, 1000) END
FROM #Config C
JOIN #Inst I ON I.InstanceID = C.InstanceID
CROSS JOIN @AuditGroups G
OUTER APPLY(SELECT TOP(1) A.audit_name,
						A.specification_name,
						A.is_audit_enabled,
						A.is_specification_enabled,
						A.audited_result
			FROM SecurityCheck.Audits A
			WHERE A.InstanceID = C.InstanceID
			AND A.audit_action_name = G.audit_action_name
			ORDER BY CASE WHEN A.is_audit_enabled = 1 AND A.is_specification_enabled = 1 THEN 0 ELSE 1 END,
				CASE WHEN A.audited_result LIKE N'%SUCCESS%' AND A.audited_result LIKE N'%FAILURE%' THEN 0 ELSE 1 END
			) A
WHERE (G.ContainedOnly = 0 OR I.HasContainedDB = 1)
AND NOT (	ISNULL(A.is_audit_enabled, 0) = 1
			AND ISNULL(A.is_specification_enabled, 0) = 1
			AND ISNULL(A.audited_result, N'') LIKE N'%SUCCESS%'
			AND ISNULL(A.audited_result, N'') LIKE N'%FAILURE%'
		)
AND NOT (C.CanViewDefinitions = 0 AND NOT EXISTS(SELECT 1 FROM SecurityCheck.Audits A2 WHERE A2.InstanceID = C.InstanceID))

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, CK.CheckID, 'Unknown', N'The collection needs VIEW ANY DEFINITION (or ALTER ANY SERVER AUDIT) to see server audits.'
FROM #Config C
CROSS JOIN (VALUES(60),(61)) CK(CheckID)
WHERE C.CanViewDefinitions = 0
AND NOT EXISTS(SELECT 1 FROM SecurityCheck.Audits A WHERE A.InstanceID = C.InstanceID)

/* 61 Server audits that are enabled but not running.  Their status needs VIEW SERVER STATE. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT A.InstanceID, 61, A.audit_name, N'Enabled but ' + ISNULL(MAX(A.audit_status_desc), N'not started') + N'.'
FROM SecurityCheck.Audits A
JOIN #Config C ON C.InstanceID = A.InstanceID
WHERE A.is_audit_enabled = 1
AND C.CanViewServerState = 1
GROUP BY A.InstanceID, A.audit_name
HAVING ISNULL(MAX(A.audit_status_desc), N'') <> N'STARTED'

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 61, 'Unknown', N'The collection needs VIEW SERVER STATE to see whether server audits are running.'
FROM #Config C
WHERE C.CanViewServerState = 0
AND EXISTS(SELECT 1 FROM SecurityCheck.Audits A WHERE A.InstanceID = C.InstanceID AND A.is_audit_enabled = 1)

/******************** Application development ********************/

/* 66 CLR assemblies are SAFE.  Not the SSIS catalog's ISSERVER assembly, which SSIS needs. */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 66, D.name + N'.' + O.name COLLATE DATABASE_DEFAULT, D.name, N'Permission set ' + ISNULL(O.permission_set_desc, N'?') + N'.'
FROM SecurityCheck.DatabaseObjects O
JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'ASSEMBLY'
AND D.IsActive = 1
AND ISNULL(O.permission_set_desc, N'') <> N'SAFE_ACCESS'
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')
AND NOT (D.name = N'SSISDB' AND O.name = N'ISSERVER') /* The SSIS catalog's own assembly */

/******************** Encryption ********************/

/* 58 Symmetric keys AES 128+, 59 Asymmetric keys 2048+ bits.  User databases (not a contained AG's master & msdb). */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID, 58, D.name + N'.' + O.name COLLATE DATABASE_DEFAULT, D.name, N'Symmetric key algorithm ' + ISNULL(O.algorithm_desc, N'?') + N'.'
FROM SecurityCheck.DatabaseObjects O
JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID
JOIN #Inst I ON I.InstanceID = O.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE O.object_type = 'SYMMETRIC_KEY'
AND D.IsActive = 1
AND D.database_id > 4
AND CAG.SystemDB IS NULL
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')
AND ISNULL(O.algorithm_desc, N'') NOT IN(N'AES_128', N'AES_192', N'AES_256')
UNION ALL
SELECT O.InstanceID, 59, D.name + N'.' + O.name COLLATE DATABASE_DEFAULT, D.name, CONCAT(N'Asymmetric key ', O.algorithm_desc, N' (', O.key_length, N' bits).')
FROM SecurityCheck.DatabaseObjects O
JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID
JOIN #Inst I ON I.InstanceID = O.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE O.object_type = 'ASYMMETRIC_KEY'
AND D.IsActive = 1
AND D.database_id > 4
AND CAG.SystemDB IS NULL
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')
AND O.key_length < 2048

/*
	57 Backups are encrypted.  Backups of a TDE encrypted database are.  The latest of each type, copy only or not - an old copy only backup isn't
	the latest.  An unencrypted backup has no encryptor (key_algorithm is NO_Encryption).
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID,
	57,
	D.name,
	D.name,
	N'Not encrypted (latest backup of each type): '
		+ STUFF(CASE WHEN MAX(CASE WHEN B.type = 'D' THEN 1 ELSE 0 END) = 1 THEN N', full' ELSE N'' END
			+ CASE WHEN MAX(CASE WHEN B.type = 'I' THEN 1 ELSE 0 END) = 1 THEN N', differential' ELSE N'' END
			+ CASE WHEN MAX(CASE WHEN B.type = 'L' THEN 1 ELSE 0 END) = 1 THEN N', log' ELSE N'' END, 1, 2, N'')
		+ N'.'
FROM dbo.Backups B
JOIN dbo.Databases D ON D.DatabaseID = B.DatabaseID
JOIN #Inst I ON I.InstanceID = D.InstanceID
WHERE D.IsActive = 1
AND D.name <> N'tempdb'
AND ISNULL(D.is_encrypted, 0) = 0
AND B.type IN('D','I','L')
AND B.is_snapshot = 0
AND B.encryptor_type IS NULL
AND NOT EXISTS(	SELECT 1
				FROM dbo.Backups L
				WHERE L.DatabaseID = B.DatabaseID
				AND L.type = B.type
				AND L.is_snapshot = 0
				AND L.backup_start_date > B.backup_start_date
				)
GROUP BY D.InstanceID, D.name

/* 52 Network connections are encrypted (when collected) */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID,
	52,
	N'Connections',
	LEFT(CONCAT(C.UnencryptedConnectionCount, N' unencrypted connection(s) when collected', ISNULL(N': ' + C.UnencryptedConnectionSample, N''),
		CASE WHEN ISNULL(C.ForceEncryption, 0) = 0 THEN N'.  Force Encryption is off.' ELSE N'.' END), 1000)
FROM #Config C
WHERE C.UnencryptedConnectionCount > 0

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 52, 'Unknown', N'The collection needs VIEW SERVER STATE (or VIEW SERVER PERFORMANCE STATE from SQL 2022) to see connections.'
FROM #Config C
WHERE C.UnencryptedConnectionCount IS NULL /* Not read */
AND ISNULL(C.ForceEncryption, 0) = 0

/* 55 Databases are encrypted with TDE.  User databases (not a contained AG's master & msdb). */
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT D.InstanceID, 55, D.name, D.name, N'Not encrypted with TDE.'
FROM dbo.Databases D
JOIN #Inst I ON I.InstanceID = D.InstanceID
LEFT JOIN #ContainedAGDBs CAG ON CAG.DatabaseID = D.DatabaseID
WHERE D.IsActive = 1
AND D.source_database_id IS NULL
AND D.database_id > 4
AND CAG.SystemDB IS NULL
AND NOT (I.IsRDS = 1 AND D.name = N'rdsadmin')
AND ISNULL(D.is_encrypted, 0) = 0

/*
	56 Certificates protecting TDE or encrypting backups have a backup of their private key.  The backup date is available from SQL 2012.
	Which certificates protect TDE needs VIEW SERVER STATE.  Which encrypt backups is from msdb's backup history (is_backup_encryptor NULL where it
	couldn't be read).
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, DatabaseName, Details)
SELECT O.InstanceID,
	56,
	N'master.' + O.name,
	N'master',
	CASE WHEN O.is_tde_encryptor = 1 AND O.is_backup_encryptor = 1 THEN N'Protects TDE encrypted databases and encrypts backups.'
		WHEN O.is_tde_encryptor = 1 THEN N'Protects TDE encrypted databases.'
		ELSE N'Encrypts backups.' END + N'  Its private key has never been backed up.'
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
WHERE O.object_type = 'CERTIFICATE'
AND (O.is_tde_encryptor = 1 OR O.is_backup_encryptor = 1)
AND O.pvt_key_last_backup_date IS NULL
AND I.ProductMajorVersion >= 11

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, 56, 'N/A', N'The private key backup date is available from SQL Server 2012.'
FROM #Inst I
WHERE I.ProductMajorVersion < 11
UNION ALL
SELECT C.InstanceID, 56, 'Unknown', N'The collection needs VIEW SERVER STATE to see which certificates protect TDE.'
FROM #Config C
WHERE C.CanViewServerState = 0
AND EXISTS(	SELECT 1
			FROM dbo.Databases D
			WHERE D.InstanceID = C.InstanceID
			AND D.IsActive = 1
			AND D.is_encrypted = 1
			)
UNION ALL
SELECT DISTINCT O.InstanceID, 56, 'Unknown', N'The collection couldn''t read msdb''s backup history to see which certificates encrypt backups.'
FROM SecurityCheck.DatabaseObjects O
JOIN #Inst I ON I.InstanceID = O.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID
WHERE D.database_id = 1
AND O.object_type = 'CERTIFICATE'
AND O.is_backup_encryptor IS NULL
AND I.ProductMajorVersion >= 12
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = O.InstanceID AND F.CheckID = 56)

/* 54 Database mirroring/AG & Service Broker endpoints require AES encryption */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT E.InstanceID,
	54,
	E.endpoint_name,
	ISNULL(E.type_desc + N' endpoint.  ', N'') + CASE WHEN E.is_encryption_enabled = 0 OR ISNULL(E.encryption_algorithm_desc, N'NONE') = N'NONE' THEN N'Encryption is disabled.'
		WHEN E.encryption_algorithm_desc LIKE N'NONE%' THEN N'Encryption is supported but not required (' + E.encryption_algorithm_desc + N').'
		ELSE N'Allows RC4 (' + E.encryption_algorithm_desc + N').' END
FROM SecurityCheck.Endpoints E
JOIN #Inst I ON I.InstanceID = E.InstanceID
WHERE ISNULL(E.encryption_algorithm_desc, N'NONE') <> N'AES'
OR E.is_encryption_enabled = 0

/* 53 Connections are encrypted with a trusted certificate rather than the one SQL Server generates */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT T.InstanceID, 53, N'TLS certificate', N'SQL Server''s self-generated certificate - clients can''t verify the server''s identity.'
FROM dbo.TLSCertificate T
JOIN #Inst I ON I.InstanceID = T.InstanceID
WHERE T.IsSelfGenerated = 1

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT T.InstanceID, 53, 'Unknown', LEFT(N'The certificate couldn''t be read.' + ISNULL(N'  ' + T.UnavailableReason, N''), 1000)
FROM dbo.TLSCertificate T
JOIN #Inst I ON I.InstanceID = T.InstanceID
WHERE T.IsSelfGenerated = 0
AND T.Thumbprint IS NULL

/******************** Network ********************/

/* 48 Protocols other than TCP/IP & shared memory are disabled */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID, 48, N'Named Pipes', N'Named Pipes is enabled.'
FROM #Config C
WHERE C.NpEnabled = 1
UNION ALL
SELECT C.InstanceID, 48, N'VIA', N'VIA is enabled.'
FROM #Config C
WHERE C.ViaEnabled = 1

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 48, 'Unknown', C.RegistryUnavailableReason
FROM #Config C
WHERE C.NpEnabled IS NULL
AND C.TcpEnabled IS NULL
AND C.IsRegistryRead = 0

/* 49 Not listening on 1433.  From the configured ports, or the port the collection connected to where they couldn't be read. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID,
	49,
	N'TCP port',
	CASE WHEN C.TcpPorts IS NOT NULL OR C.TcpDynamicPorts IS NOT NULL THEN N'Listening on port 1433 (configured TCP ports: ' + ISNULL(C.TcpPorts, N'') + N').'
		ELSE N'The collection connected on port 1433.' END
FROM #Config C
WHERE ISNULL(C.TcpEnabled, 1) = 1
AND (	N',' + REPLACE(ISNULL(C.TcpPorts, N''), N' ', N'') + N',' LIKE N'%,1433,%'
		OR N',' + REPLACE(ISNULL(C.TcpDynamicPorts, N''), N' ', N'') + N',' LIKE N'%,1433,%'
		OR (C.TcpPorts IS NULL AND C.TcpDynamicPorts IS NULL AND C.LocalTcpPort = 1433)
	)

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID,
	49,
	CASE WHEN C.IsRegistryRead = 1 AND C.TcpEnabled IS NULL THEN 'N/A' ELSE 'Unknown' END,
	CASE WHEN C.IsRegistryRead = 1 AND C.TcpEnabled IS NULL THEN N'TCP/IP isn''t configured for the instance (LocalDB).'
		ELSE N'The TCP ports couldn''t be read.  ' + C.RegistryUnavailableReason END
FROM #Config C
WHERE ISNULL(C.TcpEnabled, 1) = 1
AND C.TcpPorts IS NULL
AND C.TcpDynamicPorts IS NULL
AND C.LocalTcpPort IS NULL

/* 50 Hide instance.  Off if it's not set. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID, 50, N'HideInstance', N'The instance isn''t hidden from SQL Browser.'
FROM #Config C
WHERE ISNULL(C.HideInstance, CASE WHEN C.IsRegistryRead = 1 THEN 0 END) = 0

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 50, 'Unknown', C.RegistryUnavailableReason
FROM #Config C
WHERE C.HideInstance IS NULL
AND C.IsRegistryRead = 0

/*
	51 SQL Browser isn't needed for a default instance that's the only one on the server (not clustered).  Start: 2 Automatic, 3 Manual, 4 Disabled.
	InstalledInstanceCount includes Analysis Services instances, as named ones need SQL Browser too.
*/
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID,
	51,
	N'SQL Browser',
	N'SQL Browser''s start mode is ' + CASE C.BrowserStartType WHEN 2 THEN N'Automatic' WHEN 3 THEN N'Manual' ELSE CAST(C.BrowserStartType AS NVARCHAR(10)) END
		+ N', but it''s not needed - this is the only instance on the server and it''s the default instance.'
FROM #Config C
JOIN #Inst I ON I.InstanceID = C.InstanceID
WHERE C.BrowserStartType IN(2, 3)
AND C.InstalledInstanceCount = 1
AND ISNULL(I.InstanceName, N'MSSQLSERVER') = N'MSSQLSERVER'
AND I.IsClustered = 0

/*
	N/A where SQL Browser may be needed - a named or clustered instance, or a default instance with other instances on the server.  Clients can still
	connect without it by giving the port, so the reason says so.  Not where it's already N/A (RDS, managed instance, Linux).
*/
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID,
	51,
	'N/A',
	CASE WHEN ISNULL(I.InstanceName, N'MSSQLSERVER') <> N'MSSQLSERVER' THEN N'Named instance - clients need SQL Browser to find it by name.  It isn''t needed if they connect with the port (server,port) or an alias.'
		WHEN I.IsClustered = 1 THEN N'Clustered instance - SQL Browser is usually needed.  It isn''t if clients connect with the port (server,port) or an alias.'
		ELSE CONCAT(N'There are other instances on the server (', C.InstalledInstanceCount, N' Database Engine or Analysis Services instances in all) - clients need SQL Browser to find named ones by name.  It isn''t needed if they connect with the port (server,port) or an alias.') END
FROM #Inst I
LEFT JOIN #Config C ON C.InstanceID = I.InstanceID
WHERE I.IsRDS = 0
AND I.IsMI = 0
AND I.IsLinux = 0
AND (	ISNULL(I.InstanceName, N'MSSQLSERVER') <> N'MSSQLSERVER'
		OR I.IsClustered = 1
		OR C.InstalledInstanceCount > 1
	)

/* 67 SQL Browser disabled - the strict version of 51, whatever instances are on the server.  Start: 2 Automatic, 3 Manual, 4 Disabled. */
INSERT INTO #Findings(InstanceID, CheckID, Item, Details)
SELECT C.InstanceID,
	67,
	N'SQL Browser',
	N'SQL Browser''s start mode is ' + CASE C.BrowserStartType WHEN 2 THEN N'Automatic' ELSE N'Manual' END + N'.'
FROM #Config C
WHERE C.BrowserStartType IN(2, 3)

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 67, 'Unknown', C.BrowserUnavailableReason
FROM #Config C
WHERE C.IsBrowserReadable = 0

/* A default instance that might be the only one, where SQL Browser's start mode and the instances couldn't be read */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, 51, 'Unknown', C.BrowserUnavailableReason
FROM #Config C
JOIN #Inst I ON I.InstanceID = C.InstanceID
WHERE C.IsBrowserReadable = 0
AND ISNULL(I.InstanceName, N'MSSQLSERVER') = N'MSSQLSERVER'
AND I.IsClustered = 0

/*
	Checks of the keys, certificates, assemblies and procedures in the databases (SecurityCheck.DatabaseObjects).  Without VIEW ANY DEFINITION the
	catalog views only show what the collection account has permission on, so finding none isn't a pass.  Something seen to fail still fails.
*/
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT C.InstanceID, CK.CheckID, 'Unknown', N'The collection needs VIEW ANY DEFINITION to see every ' + CK.Objects + N'.'
FROM #Config C
CROSS JOIN (VALUES(19, N'startup procedure'),
				(56, N'certificate'),
				(58, N'symmetric key'),
				(59, N'asymmetric key'),
				(66, N'CLR assembly')
			) CK(CheckID, Objects)
WHERE C.CanViewDefinitions = 0
AND NOT EXISTS(SELECT 1 FROM #Findings F WHERE F.InstanceID = C.InstanceID AND F.CheckID = CK.CheckID)

/******************** Results ********************/

/* Manual checks */
INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, C.CheckID, 'Manual', N'Can''t be checked automatically.  See the description.'
FROM #Inst I
CROSS JOIN SecurityCheck.Checks C
WHERE C.IsManual = 1

/*	Checks that read a collection that isn't enabled, hasn't run yet, or has stopped (disabled or overdue) - the data it would be checked against
	is missing or out of date.  Shown before other reasons it's Unknown, which are likely to be because of it.
	Overdue is CollectionDatesStatus' critical status, so it follows the collection's thresholds and isn't overdue while collections are paused. */
CREATE TABLE #CollectionIssues(
	InstanceID INT NOT NULL,
	Reference VARCHAR(30) COLLATE DATABASE_DEFAULT NOT NULL,
	Issue NVARCHAR(200) COLLATE DATABASE_DEFAULT NOT NULL,
	PRIMARY KEY(InstanceID, Reference)
)

INSERT INTO #CollectionIssues(InstanceID, Reference, Issue)
SELECT I.InstanceID,
	R.Reference,
	CASE WHEN CD.InstanceID IS NULL AND SI.IsEnabled = 0 THEN N'The ' + R.Reference + N' collection isn''t enabled.'
		WHEN CD.InstanceID IS NULL THEN N'Waiting for the ' + R.Reference + N' collection.'
		WHEN CDS.Status = 8 THEN N'The ' + R.Reference + N' collection is disabled - last collected ' + CONVERT(NVARCHAR(16), CD.SnapshotDate, 120) + N' UTC.'
		ELSE N'The ' + R.Reference + N' collection is overdue - last collected ' + CONVERT(NVARCHAR(16), CD.SnapshotDate, 120) + N' UTC.' END
FROM #Inst I
CROSS JOIN @Collections R
LEFT JOIN dbo.CollectionDates CD ON CD.InstanceID = I.InstanceID AND CD.Reference = R.Reference
LEFT JOIN dbo.CollectionDatesStatus CDS ON CDS.InstanceID = I.InstanceID AND CDS.Reference = R.Reference
LEFT JOIN dbo.ScheduleInfo SI ON SI.InstanceID = I.InstanceID AND SI.Reference = R.Reference
WHERE CD.InstanceID IS NULL
OR CDS.Status IN(1, 8) /* Critical (overdue), Schedule disabled */

INSERT INTO #NotChecked(InstanceID, CheckID, Result, Details)
SELECT I.InstanceID, C.CheckID, 'Collection', LEFT(M.Issues, 1000)
FROM #Inst I
CROSS JOIN SecurityCheck.Checks C
CROSS APPLY(SELECT STUFF((	SELECT N'  ' + CI.Issue
							FROM #CollectionIssues CI
							WHERE CI.InstanceID = I.InstanceID
							AND N',' + REPLACE(C.Collections, N' ', N'') + N',' LIKE N'%,' + CI.Reference + N',%'
							ORDER BY CI.Reference
							FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS Issues
			) M
WHERE C.Collections IS NOT NULL
AND M.Issues IS NOT NULL

/* Duplicate findings (a permission from two grantors, or on several columns) would be counted but can't all be excluded */
;WITH Dupes AS (
	SELECT ROW_NUMBER() OVER(PARTITION BY InstanceID, CheckID, Item, DatabaseName, Details ORDER BY (SELECT NULL)) AS rnum
	FROM #Findings
)
DELETE Dupes
WHERE rnum > 1

/*
	Databases the collection couldn't read are skipped rather than making the checks of their keys, certificates and assemblies Unknown - an offline
	database or a secondary that isn't readable is normal.  What was collected from them before is checked.
*/
INSERT INTO #Notes(InstanceID, CheckID, Note)
SELECT C.InstanceID,
	CK.CheckID,
	LEFT(CONCAT(C.UnreadableDatabaseCount, N' database(s) skipped - offline, no access or a secondary that isn''t readable: ', C.UnreadableDatabases,
		N'.  What was collected from them before is checked.'), 1000)
FROM #Config C
CROSS JOIN (VALUES(56),(58),(59),(66)) CK(CheckID)
WHERE C.UnreadableDatabaseCount > 0

/* Manual, then N/A, then Unknown (waiting for a collection first).  A check that wasn't evaluated has no findings.  Not checks that are no longer used. */
SELECT I.InstanceID,
	C.CheckID,
	COALESCE(REPLACE(NC.Result, 'Collection', 'Unknown'), CASE WHEN F.FindingCount > 0 THEN 'Fail' ELSE 'Pass' END) AS Result,
	CASE WHEN NC.Result IS NULL THEN N.Note ELSE NC.Details END AS ResultDetails,
	CASE WHEN NC.Result IS NULL THEN F.FindingCount ELSE 0 END AS FindingCount
INTO #Results
FROM #Inst I
CROSS JOIN SecurityCheck.Checks C
OUTER APPLY(SELECT TOP(1) NC.Result,
						NC.Details
			FROM #NotChecked NC
			WHERE NC.InstanceID = I.InstanceID
			AND NC.CheckID = C.CheckID
			ORDER BY CASE NC.Result WHEN 'Manual' THEN 1 WHEN 'N/A' THEN 2 WHEN 'Collection' THEN 3 ELSE 4 END
			) NC
OUTER APPLY(SELECT COUNT(*) AS FindingCount
			FROM #Findings F
			WHERE F.InstanceID = I.InstanceID
			AND F.CheckID = C.CheckID
			) F
LEFT JOIN #Notes N ON N.InstanceID = I.InstanceID AND N.CheckID = C.CheckID
WHERE C.IsActive = 1

BEGIN TRAN

DELETE R
FROM SecurityCheck.Results R WITH(TABLOCKX)
WHERE EXISTS(SELECT 1 FROM #Inst I WHERE I.InstanceID = R.InstanceID)

DELETE F
FROM SecurityCheck.Findings F
WHERE EXISTS(SELECT 1 FROM #Inst I WHERE I.InstanceID = F.InstanceID)

INSERT INTO SecurityCheck.Results(InstanceID, CheckID, Result, ResultDetails, FindingCount)
SELECT InstanceID, CheckID, Result, ResultDetails, FindingCount
FROM #Results

INSERT INTO SecurityCheck.Findings(InstanceID, CheckID, Item, DatabaseName, Details, IsCritical)
SELECT F.InstanceID, F.CheckID, F.Item, F.DatabaseName, F.Details, F.IsCritical
FROM #Findings F
WHERE EXISTS(	SELECT 1
				FROM #Results R
				WHERE R.InstanceID = F.InstanceID
				AND R.CheckID = F.CheckID
				AND R.Result = 'Fail'
				)

DELETE E
FROM SecurityCheck.Evaluations E
WHERE EXISTS(SELECT 1 FROM #Inst I WHERE I.InstanceID = E.InstanceID)

INSERT INTO SecurityCheck.Evaluations(InstanceID, EvaluatedDate, DataDate, EvaluatedWith, DataChecksum)
SELECT InstanceID, @Now, DataDate, @EvaluatedWith, DataChecksum
FROM #Inst

COMMIT
