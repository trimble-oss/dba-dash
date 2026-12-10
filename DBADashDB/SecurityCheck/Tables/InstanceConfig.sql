/*
	Instance level security settings from the SecurityConfig collection, for the security health check.
	Registry settings are NULL where they couldn't be read.  Where IsRegistryReadable = 1 (read with sysadmin), NULL means the value isn't in the registry - its default.
	AuditLevel: 0 None, 1 Successful logins, 2 Failed logins, 3 Both.  BrowserStartType: 2 Automatic, 3 Manual, 4 Disabled.
	InstalledInstanceCount: Database Engine and Analysis Services instances on the server - named ones of either need SQL Browser.
	UnreadableDatabaseCount/UnreadableDatabases: databases the collection couldn't read for their keys, certificates & assemblies (offline, no access,
	a secondary that isn't readable).  What was collected from them before is kept.  NULL from collections imported before they were recorded.
	IsBrowserReadFromWMI: 1 where the collector read BrowserStartType and InstalledInstanceCount from the registry over WMI, as the collection
	couldn't (IsRegistryReadable = 0).  They then mean what they do where IsRegistryReadable = 1 - BrowserStartType NULL is SQL Browser not installed.
	IsRegistryReadable still describes the other registry settings.
	IsRegistryReadFromWMI: 1 where the collector read the instance's registry settings (NumErrorLogs to TcpDynamicPorts) over WMI, as the collection
	couldn't (IsRegistryReadable = 0).  NULL in them then means the value isn't in the registry, as where IsRegistryReadable = 1.
*/
CREATE TABLE SecurityCheck.InstanceConfig(
    InstanceID INT NOT NULL,
    SnapshotDate DATETIME2(2) NOT NULL,
    IsSysAdmin BIT NULL,
    HasControlServer BIT NULL,
    CanViewServerState BIT NULL,
    CanViewDefinitions BIT NULL,
    IsRegistryReadable BIT NULL,
    HideInstance INT NULL,
    ForceEncryption INT NULL,
    ForceStrictEncryption INT NULL,
    NumErrorLogs INT NULL,
    AuditLevel INT NULL,
    TcpEnabled INT NULL,
    NpEnabled INT NULL,
    SmEnabled INT NULL,
    ViaEnabled INT NULL,
    ListenOnAllIPs INT NULL,
    TcpPorts NVARCHAR(200) NULL,
    TcpDynamicPorts NVARCHAR(200) NULL,
    LocalTcpPort INT NULL,
    BrowserStartType INT NULL,
    InstalledInstanceCount INT NULL,
    EncryptedConnectionCount INT NULL,
    UnencryptedConnectionCount INT NULL,
    UnencryptedConnectionSample NVARCHAR(1000) NULL,
    XpCmdShellProxyExists BIT NULL,
    MsdbProxiesReadable BIT NULL,
    UnreadableDatabaseCount INT NULL,
    UnreadableDatabases NVARCHAR(1000) NULL,
    IsBrowserReadFromWMI BIT NULL,
    IsRegistryReadFromWMI BIT NULL,
    CONSTRAINT PK_SecurityCheck_InstanceConfig PRIMARY KEY(InstanceID),
    CONSTRAINT FK_SecurityCheck_InstanceConfig_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
