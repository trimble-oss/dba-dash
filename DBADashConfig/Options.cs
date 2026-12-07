using CommandLine;
using DBADash;
using DBADash.CommunityTools;

namespace DBADashConfig
{
    public class Options
    {
        [Option('c', "connection", Required = false, HelpText = "The connection string for the SQL Instance you want to monitor.  e.g. \"Data Source = MYSERVER;Integrated Security=True;Encrypt=True;Trust Server Certificate=True\"")]
        public string ConnectionString { get; set; } = "";

        [Option('a', "action", Required = true, HelpText = @"Actions:

Add - Add a source connection to monitor. (Use -c to specify a connection string)
Remove - Remove a source connection
RemoveAndDelete - Remove a source connection and mark as deleted in the repository database
Delete - mark connection as deleted in the repository database.  Use RemoveAndDelete to also remove the connection from the config.
Restore - Mark instance active in the repository database.
SetDestination - Connection to the repository database
List - List source connections
List2 - List source connections with ConnectionID
Count - Count source connections
GetServiceName - Return the name of the service
CheckForUpdates - Check if a new version of DBA Dash is available
Update - Update to the latest version of DBA Dash
SetServiceName - Change the name of the DBA Dash service
Encrypt - Encrypt the config file with a password (--EncryptionPassword)
Decrypt - Decrypt the config file. --DecryptionPassword can be used if required.
SetConfigFileBackupRetention - Specify how long to keep config file backups. --RetentionDays
SetCompressionLevel - Set how files written to folder destinations, S3 and the failed message folder are compressed. --CompressionLevel (NoCompression, Optimal, Fastest or SmallestSize)
PopulateConnectionID - Add ConnectionID to source connections without a ConnectionID
PopulateConnectionID2 - Add ConnectionID to source connections without a ConnectionID.  If connection fails, set ConnectionID based on Data Source in connection string.
SetAWS - Set AWS Credentials
SetPerfmonCounters - Set OS-level (perfmon) counters.  Sets the global list, or a per-connection override when -c/--ConnectionID is supplied.  Use --PerfmonDefaults, --PerfmonCounters, --PerfmonClear and/or --PerfmonInherit.
SetSchedule - Set how often a collection runs.  Sets the service level schedule, or a per-connection override when -c/--ConnectionID is supplied.  Use --CollectionType with --Schedule, --RunOnServiceStart and/or --ScheduleClear.
Export - Write a copy of the config encrypted with a password (--ExportPath, --ExportPassword).  Use it to move DBA Dash to another machine, or as a backup, without having to re-enter passwords.  Use --NoSecrets instead to leave the passwords out.  The config itself isn't changed.
ListUnreadableSecrets - List the passwords that can't be decrypted on this machine, e.g. after copying the config from another machine.  Set them with SetPassword.
SetPassword - Set the password of SQL connections (--Password).  Use --ConnectionID for one connection (a source's ConnectionID or a destination's server|database) or --UserName for every connection that logs in as that user.
ListCommunityTools - List the community tools DBA Dash can deploy and the version each is pinned to.
CheckCommunityTools - Show which community tools are installed on each instance and whether they are up to date.  Use --Tools with -c, --ConnectionID or --ConnectionIDs.
DeployCommunityTools - Deploy or update community tools.  Use --Tools with -c, --ConnectionID or --ConnectionIDs, and --AcceptDisclaimer.  Connects as the current Windows user for integrated security connections, or use --SqlUser/--SqlPassword.
UpdateCommunityToolsManifest - For the DBA Dash release workflow.  Move the community tools manifest (--ManifestPath) to the newest upstream releases.  With -c, deploys the updated tools to that instance and checks their versions.  --SummaryPath writes a markdown summary.
AddCommunityToolKnownVersions - For DBA Dash maintainers.  Adds every release of the guarded tools (Ola Hallengren's Maintenance Solution) found in the .sql files under --SourceFolder (e.g. each historical version exported from the upstream git history) to CommunityToolsKnownVersions.json next to --ManifestPath.")]
        public CommandLineActionOption Option { get; set; }

        [Option('r', "Replace", Required = false, HelpText = "Option to replace the existing connection if it already exists", Default = false)]
        public bool Replace { get; set; }

        [Option("NoWMI", Required = false, HelpText = "Don't collect any data via Windows Management Instruction (WMI). All data is collected via SQL queries. (WMI allows us to collect data for ALL drives and some other info we might not be able to get via SQL.  Service account needs permissions for WMI though)")]
        public bool NoWMI { get; set; }

        [Option("SlowQueryThresholdMs", Default = -1, Required = false, HelpText = "Set to -1 to disable extended event capture of rpc/batch completed events.  Set to 1000 to capture queries that take longer than 1second to run (or other value in milliseconds as required)")]
        public int SlowQueryThresholdMs { get; set; }

        [Option("DeadlockXESessionName", Default = "", Required = false, HelpText = "Extended events session the Deadlocks collection reads deadlock graphs from.  Blank (the default) switches deadlock collection off for the connection.  DBADash_Deadlocks is created and started by DBA Dash and is much the fastest to read - reading system_health costs seconds per collection because the cost is opening and seeking its file set, not reading new events.  system_health needs nothing deployed and covers deadlocks from before collection was enabled.  Any other name is a session you manage - DBA Dash reads it and never alters it.  On Azure SQL Database the session is database scoped and reads from a ring buffer - system_health is not available there.  On Azure SQL Managed Instance DBADash_Deadlocks reads from a ring buffer, as an event file there needs blob storage.")]
        public string DeadlockXESessionName { get; set; } = string.Empty;

        [Option("CaptureDeadlocks", Default = false, Required = false, HelpText = "Set this switch to capture deadlocks using the DBADash_Deadlocks session, which DBA Dash creates, starts and reads itself.  Shorthand for --DeadlockXESessionName DBADash_Deadlocks; use that option instead to read system_health or a session you manage.  Note that the Deadlocks collection is disabled in the default schedule, so set a schedule for it as well.")]
        public bool CaptureDeadlocks { get; set; }

        [Option("FlushDeadlockXERingBuffer", Default = false, Required = false, HelpText = "Set this switch to empty the deadlock session's ring buffer after each collection by stopping and starting it.  A ring buffer read costs what the buffer holds rather than what is new in it - roughly half a second for a full one against thirty milliseconds for an empty one - so on a database that deadlocks steadily this keeps collections short.  It can lose a deadlock that has fired but not yet reached the target when the session stops.  Only applies to the DBADash_Deadlocks session with a ring buffer target, which in practice means Azure SQL Database and Managed Instance; a session you manage is never stopped.")]
        public bool FlushDeadlockXERingBuffer { get; set; }

        [Option("NoDeadlockBackfill", Default = false, Required = false, HelpText = "Default is to read system_health once, in the background after the first deadlock collection, for the deadlocks from before the configured session started - so a dedicated session that starts empty still has history.  Use this switch to disable.  No effect when the session is system_health, or on Azure SQL Database.")]
        public bool NoDeadlockBackfill { get; set; }

        [Option("PlanCollectionEnabled", Default = false, Required = false, HelpText = "Set this switch to enable plan collection.")]
        public bool PlanCollectionEnabled { get; set; }

        [Option("PlanCollectionCountThreshold", Default = 2, Required = false, HelpText = "Collect plan if we have >=$PlanCollectionCountThreshold running queries with the same plan")]
        public int PlanCollectionCountThreshold { get; set; }

        [Option("PlanCollectionCPUThreshold", Default = 1000, Required = false, HelpText = "Collect plan if CPU usage is higher than the specified threshold (ms)")]
        public int PlanCollectionCPUThreshold { get; set; }

        [Option("PlanCollectionDurationThreshold", Default = 10000, Required = false, HelpText = "Collect plan if duration is higher than the specified threshold (ms)")]
        public int PlanCollectionDurationThreshold { get; set; }

        [Option("PlanCollectionMemoryGrantThreshold", Default = 6400, Required = false, HelpText = "Collect plan if memory grant is higher than the specified threshold (in pages)")]
        public int PlanCollectionMemoryGrantThreshold { get; set; }

        [Option("LivePlanCaptureEnabled", Default = false, Required = false, HelpText = "Set this switch to keep the operator counters of long running queries, so their plans can be viewed with how far each operator had got.  Needs PlanCollectionEnabled - only queries whose plans are collected are captured.")]
        public bool LivePlanCaptureEnabled { get; set; }

        [Option("LivePlanCaptureCPUThreshold", Default = 60000, Required = false, HelpText = "Capture the live plan of a query if its CPU time is higher than the specified threshold (ms)")]
        public int LivePlanCaptureCPUThreshold { get; set; }

        [Option("LivePlanCaptureDurationThreshold", Default = 300000, Required = false, HelpText = "Capture the live plan of a query that isn't blocked if it has been running longer than the specified threshold (ms)")]
        public int LivePlanCaptureDurationThreshold { get; set; }

        [Option("LivePlanCaptureMaxPerCollection", Default = LiveProfileThreshold.DefaultMaxPerCollection, Required = false, HelpText = "The most live plans captured in one running queries collection, highest CPU first")]
        public int LivePlanCaptureMaxPerCollection { get; set; }

        [Option("SchemaSnapshotDBs", Default = "", Required = false, HelpText = "Comma-separated list of databases to include in a schema snapshot.  Use \" * \" to snapshot all databases.")]
        public string? SchemaSnapshotDBs { get; set; }

        [Option("TableSizeCollectionThresholdMB", Required = false, HelpText = "Table size collection threshold in MB. Omit to use the collector default.")]
        public int? TableSizeCollectionThresholdMB { get; set; }

        [Option("TableSizeDatabases", Required = false, HelpText = "Comma-separated list of databases to include in table size collection. Use \"*\" to include all databases. Omit to use the collector default.")]
        public string? TableSizeDatabases { get; set; }

        [Option("TableSizeMaxTableThreshold", Required = false, HelpText = "Databases with more tables than this threshold are skipped during table size collection. Omit to use the collector default.")]
        public int? TableSizeMaxTableThreshold { get; set; }

        [Option("TableSizeMaxDatabaseThreshold", Required = false, HelpText = "Table size collection is aborted if the server has more databases than this threshold. Omit to use the collector default.")]
        public int? TableSizeMaxDatabaseThreshold { get; set; }

        [Option("QueryStatsTopN", Required = false, HelpText = "Enables the QueryStats collection (statement level query stats from the plan cache) and sets how many query families are kept per collection for each measure ranked.  0 switches the collection off.  50 suits most instances.  Omit to leave it off.  SQL instances only.")]
        public int? QueryStatsTopN { get; set; }

        [Option("QueryStatsPlansPerCollection", Required = false, HelpText = "The most plans one QueryStats collection fetches for the statements it stored, heaviest first.  0 collects no plans.  Omit to use the default (50).")]
        public int? QueryStatsPlansPerCollection { get; set; }

        [Option("IndexDatabases", Required = false, HelpText = "Comma-separated list of databases the index collections (MissingIndexes, IndexDefinitions, IndexUsage) cover. * matches any characters and a leading - excludes, e.g. \"*,-db1\". Omit to cover all databases.")]
        public string? IndexDatabases { get; set; }

        [Option("SkipValidation", Default = false, Required = false, HelpText = "Option to skip the validation check on the source connection string")]
        public bool SkipValidation { get; set; }

        [Option("NoBackupConfig", Default = false, Required = false, HelpText = "Default is to save a copy of the config when modifying.  Use this switch to disable.")]
        public bool NoBackupConfig { get; set; }

        [Option("NoCollectSessionWaits", Default = false, Required = false, HelpText = "Default is to collect session waits for running queries.  Use this switch to disable.")]
        public bool NoCollectSessionWaits { get; set; }

        [Option("SlowQuerySessionMaxMemoryKB", Default = 4096, Required = false, HelpText = "Max memory for extended events session")]
        public int SlowQuerySessionMaxMemoryKB { get; set; }

        [Option("SlowQueryTargetMaxMemoryKB", Default = -1, Required = false, HelpText = "Max memory target parameter for ring_buffer")]
        public int SlowQueryTargetMaxMemoryKB { get; set; }

        [Option("UseDualEventSession", Default = true, Required = false, HelpText = "Use two event sessions turned on/off alternatively.  Used to limit event loss while session is turned off/on to flush events.")]
        public bool? UseDualEventSession { get; set; }

        [Option("PersistXESessions", Default = false, Required = false, HelpText = "Allows customization of event sessions by persisting them instead of removing them when the service is shutdown.")]
        public bool? PersistXESessions { get; set; }

        [Option("SlowQueryCaptureMode", Default = DBADashSource.SlowQueryCaptureModes.RingBuffer, Required = false, HelpText = "How slow queries are captured.  RingBuffer (the default) uses the DBADash_1/DBADash_2 sessions with a ring buffer that is read and then emptied by stopping and starting the session.  EventFile uses a DBADash_SlowQueries session with an event file target that is read from a saved position, so the session never has to be stopped and nothing is lost while it is - not available on Azure SQL Database or Managed Instance, which use RingBuffer.  ExistingSession reads a session you manage, named with --SlowQueryXESessionName, and never alters it.")]
        public DBADashSource.SlowQueryCaptureModes SlowQueryCaptureMode { get; set; }

        [Option("SlowQueryXESessionName", Default = "", Required = false, HelpText = "The session read when --SlowQueryCaptureMode is ExistingSession.  It is read and never altered: an event_file target is read from a saved position and a ring_buffer is read without being emptied.  rpc_completed, sql_batch_completed, sql_statement_completed and sp_statement_completed events over --SlowQueryThresholdMs are collected.")]
        public string SlowQueryXESessionName { get; set; } = string.Empty;

        [Option("SlowQueryEventFileMaxSizeMB", Default = DBADashSource.DefaultSlowQueryEventFileMaxSizeMB, Required = false, HelpText = "Size of each event file in EventFile mode, in MB.")]
        public int SlowQueryEventFileMaxSizeMB { get; set; }

        [Option("SlowQueryEventFileMaxRolloverFiles", Default = DBADashSource.DefaultSlowQueryEventFileMaxRolloverFiles, Required = false, HelpText = "Number of event files kept in EventFile mode.  With --SlowQueryEventFileMaxSizeMB this sets how much can be held while the service isn't collecting.")]
        public int SlowQueryEventFileMaxRolloverFiles { get; set; }

        [Option("KeepSlowQueryXESessionRunning", Default = false, Required = false, HelpText = "Set this switch to leave the DBADash_SlowQueries session running when the service stops, and start it with the instance, so slow queries are still captured while the service is down and collected when it starts.  EventFile mode only.  Without it, the session is stopped or removed on service stop as --PersistXESessions says.")]
        public bool KeepSlowQueryXESessionRunning { get; set; }

        [Option("ConnectionID", Default = "", Required = false, HelpText = "The ConnectionID is used to uniquely identify the SQL Instance in the repository database.  The ConnectionID is automatically assigned to @@SERVERNAME but you can override this with a custom value.  If you change the ConnectionID for an existing server it will appear as a new instance in the repository database.")]
        public string ConnectionID { get; set; } = "";

        [Option("ServiceName", Default = "", Required = false, HelpText = "Use with -a SetServiceName to set the service name for the DBA Dash service.")]
        public string ServiceName { get; set; } = "";

        [Option("IOCollectionLevel", Default = 1, Required = false,
            HelpText = "IO Collection Level.  1 = Full, 2 = InstanceOnly, 3 = Drive, 4= Database, 5 = DriveAndDatabase")]
        public int IOCollectionLevel { get; set; } = 1;

        [Option("EncryptionPassword", Required = false,
            HelpText = "To be used with the Encrypt option")]
        public string? EncryptionPassword { get; set; }

        [Option("DecryptionPassword", Required = false,
            HelpText = "Password to decrypt current config")]
        public string? DecryptionPassword { get; set; }

        [Option("SavePassword", Required = false,
            HelpText = "Use in combination with --DecryptionPassword.  Password will be saved for the current user, protected with DPAPI. ")]
        public bool SavePassword { get; set; }

        [Option("ExportPath", Required = false,
            HelpText = "Use with -a Export.  The file to write the password protected copy of the config to.")]
        public string? ExportPath { get; set; }

        [Option("ExportPassword", Required = false,
            HelpText = "Use with -a Export.  If not supplied, it's read from the " + Helper.ExportPasswordEnvironmentVariable + " environment variable, then standard input if it's redirected, then prompted for.  Passing it here leaves it in your shell history.")]
        public string? ExportPassword { get; set; }

        [Option("NoSecrets", Default = false, Required = false,
            HelpText = "Use with -a Export to leave the passwords and AWS secret key out instead of protecting them with a password.  When the exported config is used, they're listed to be entered again (-a ListUnreadableSecrets / -a SetPassword, or the service config tool).")]
        public bool NoSecrets { get; set; }

        [Option("Password", Required = false,
            HelpText = "Use with -a SetPassword.  If not supplied, it's read from the " + Helper.PasswordEnvironmentVariable + " environment variable, then standard input if it's redirected, then prompted for.  Passing it here leaves it in your shell history.")]
        public string? Password { get; set; }

        [Option("UserName", Required = false,
            HelpText = "Use with -a SetPassword to set the password of every SQL connection that logs in as this user.")]
        public string? UserName { get; set; }

        [Option("RetentionDays", Required = false,
            HelpText = "Use with action SetConfigFileBackupRetention.")]
        public int RetentionDays { get; set; }

        [Option("CompressionLevel", Default = System.IO.Compression.CompressionLevel.NoCompression, Required = false,
            HelpText = "Use with action SetCompressionLevel.  NoCompression (the default) writes plain XML (.xml).  Optimal, Fastest or SmallestSize write gzip-compressed XML (.xml.gz) at that level.")]
        public System.IO.Compression.CompressionLevel CompressionLevel { get; set; }

        [Option("CollectTranBeginTime", Default = true, Required = false, HelpText = "Running Queries - Collect transaction begin time")]
        public bool? CollectTranBeginTime { get; set; }

        [Option("CollectTempDB", Default = false, Required = false, HelpText = "Running Queries - Collect TempDB allocations")]
        public bool? CollectTempDB { get; set; }

        [Option("CollectTaskWaits", Default = false, Required = false, HelpText = "Running Queries - Collect Task Waits")]
        public bool? CollectTaskWaits { get; set; }

        [Option("CollectCursors", Default = false, Required = false, HelpText = "Running Queries - Collect Cursors")]
        public bool? CollectCursors { get; set; }

        [Option("WriteToSecondaryDestinations", Default = true, Required = false, HelpText = "Write to secondary destinations.  Use with -a Add")]
        public bool? WriteToSecondaryDestinations { get; set; }

        [Option("ScriptAgentJobs", Default = true, Required = false, HelpText = "Option to script agent jobs.  Use with -a Add")]
        public bool? ScriptAgentJobs { get; set; }

        [Option("ConnectionIDPrefix", Required = false, HelpText = "S3 and folder sources only.  Added to the ConnectionID of every instance imported from the source, so instances from different remote services with the same ConnectionID aren't merged in the repository.  Use with -a Add")]
        public string? ConnectionIDPrefix { get; set; }

        [Option("AWSAccessKey", Required = false, HelpText = "Use with -a SetAWS to set AWS Access Key for S3 storage")]
        public string? AWSAccessKey { get; set; }

        [Option("AWSSecretKey", Required = false, HelpText = "Use with -a SetAWS to set AWS Secret Key for S3 storage")]
        public string? AWSSecretKey { get; set; }

        [Option("AWSProfile", Required = false, HelpText = "Use with -a SetAWS to set AWS Profile for S3 storage")]
        public string? AWSProfile { get; set; }

        [Option("PerfmonDefaults", Default = false, Required = false, HelpText = "Use with -a SetPerfmonCounters to enable the curated default OS-level (perfmon) counters.  Can be combined with --PerfmonCounters to add extras on top.")]
        public bool PerfmonDefaults { get; set; }

        [Option("PerfmonCounters", Required = false, HelpText = "Use with -a SetPerfmonCounters to set specific OS-level (perfmon) counters.  Comma-separated list of WmiClass:WmiProperty[:Instance] e.g. \"Win32_PerfRawData_PerfOS_Processor:PercentProcessorTime:_Total\".  Instance defaults to *.  The counter type is resolved automatically at collection time.")]
        public string? PerfmonCounters { get; set; }

        [Option("PerfmonClear", Default = false, Required = false, HelpText = "Use with -a SetPerfmonCounters to clear the perfmon counter list.  Global: disables OS-level counter collection.  Per-connection (with -c/--ConnectionID): disables collection for that instance only.")]
        public bool PerfmonClear { get; set; }

        [Option("PerfmonInherit", Default = false, Required = false, HelpText = "Use with -a SetPerfmonCounters and -c/--ConnectionID to make a connection inherit the global perfmon counter list (removes any per-connection override).")]
        public bool PerfmonInherit { get; set; }

        [Option("CollectionType", Default = "", Required = false, HelpText = "Use with -a SetSchedule to name the collection to schedule, e.g. Deadlocks.")]
        public string CollectionType { get; set; } = "";

        [Option("Schedule", Required = false, HelpText = "Use with -a SetSchedule.  A cron expression (e.g. \"0 0/5 * * * ?\" for every 5 minutes) or a whole number of seconds.  An empty value disables the collection.")]
        public string? Schedule { get; set; }

        [Option("RunOnServiceStart", Required = false, HelpText = "Use with -a SetSchedule to say whether the collection also runs once when the service starts.  Left as it is when not supplied.")]
        public bool? RunOnServiceStart { get; set; }

        [Option("ScheduleClear", Default = false, Required = false, HelpText = "Use with -a SetSchedule to remove the schedule override and go back to the level above - the service level schedule for a connection, or the shipped default for the service.")]
        public bool ScheduleClear { get; set; }

        [Option("Tools", Default = "*", Required = false, HelpText = "Use with the community tools actions.  Comma-separated list of tools and/or families, e.g. \"FirstResponderKit,sp_WhoIsActive\".  \"*\" (the default) for all.  -a ListCommunityTools lists them.")]
        public string Tools { get; set; } = "*";

        [Option("ConnectionIDs", Required = false, HelpText = "Use with the community tools actions.  Comma-separated list of ConnectionIDs from the config, or \"*\" for every SQL instance in the config.")]
        public string? ConnectionIDs { get; set; }

        [Option("Source", Default = CommunityToolScriptSource.SourceTypes.Pinned, Required = false, HelpText = "Use with -a DeployCommunityTools.  Pinned (the default) downloads the version tested with this build of DBA Dash from GitHub and checks its hash.  Latest downloads the newest release from GitHub, which hasn't been tested with DBA Dash.  Folder uses scripts from --SourceFolder, for servers without internet access.")]
        public CommunityToolScriptSource.SourceTypes Source { get; set; }

        [Option("SourceFolder", Required = false, HelpText = "Use with --Source Folder.  Folder containing the scripts, either at their repository paths (e.g. sp_HumanEvents\\sp_HumanEvents.sql) or directly in the folder.")]
        public string? SourceFolder { get; set; }

        [Option("Database", Required = false, HelpText = "Use with the community tools actions.  Database to deploy to or check.  By default each tool is checked or updated where DBA Dash runs it from: the database the connection lands in, then master (the sp_ lookup order).  Tools that aren't installed go in the connection's database.")]
        public string? Database { get; set; }

        [Option("SqlUser", Required = false, HelpText = "Use with the community tools actions to connect with SQL authentication instead of the credentials in the connection string.  Deploying needs permission to create procedures in the target database.")]
        public string? SqlUser { get; set; }

        [Option("SqlPassword", Required = false, HelpText = "Use with --SqlUser.  If not supplied, it's read from the " + Helper.PasswordEnvironmentVariable + " environment variable, then standard input if it's redirected, then prompted for.  Passing it here leaves it in your shell history.")]
        public string? SqlPassword { get; set; }

        [Option("AcceptDisclaimer", Default = false, Required = false, HelpText = "Required with -a DeployCommunityTools.  Confirms you understand community tools are third-party scripts provided under their own licenses and not maintained by DBA Dash.")]
        public bool AcceptDisclaimer { get; set; }

        [Option("AddToAllowedScripts", Default = false, Required = false, HelpText = "Use with -a DeployCommunityTools to allow the deployed tools to be run from the DBA Dash GUI by adding them to AllowedScripts in the service config.  The service account also needs EXECUTE permission - see the permissions helper in the service configuration tool.")]
        public bool AddToAllowedScripts { get; set; }

        [Option("ManifestPath", Required = false, HelpText = "Use with -a UpdateCommunityToolsManifest.  Path of CommunityToolsManifest.json to update.")]
        public string? ManifestPath { get; set; }

        [Option("SummaryPath", Required = false, HelpText = "Use with -a UpdateCommunityToolsManifest.  Writes a markdown summary of the updates, e.g. for a PR description.")]
        public string? SummaryPath { get; set; }

        [Option("GuiSourcePath", Required = false, HelpText = "Use with -a UpdateCommunityToolsManifest.  The DBADashGUI/CommunityTools source folder.  Removed parameters the GUI passes are highlighted in the summary.")]
        public string? GuiSourcePath { get; set; }

        [Option("OverrideSafetyChecks", Default = false, Required = false, HelpText = "Use with -a DeployCommunityTools.  Replace tools that protect existing installs (Ola Hallengren's Maintenance Solution) even if the installed copy doesn't match a known release (it may have been customized) or the update removes a parameter an Agent job passes.  A rollback script is still saved.")]
        public bool OverrideSafetyChecks { get; set; }

        [Option("IncludeAzureSqlDb", Default = false, Required = false, HelpText = "Use with -a DeployCommunityTools.  Also deploy to Azure SQL Database connections (user databases only).  Skipped by default.")]
        public bool IncludeAzureSqlDb { get; set; }

        [Option("RollbackFolder", Required = false, HelpText = "Use with -a DeployCommunityTools.  Folder for the rollback scripts saved before procedures are replaced.  Defaults to CommunityToolsRollback in the DBA Dash folder.")]
        public string? RollbackFolder { get; set; }

        public enum CommandLineActionOption
        {
            Add,
            Remove,
            SetDestination,
            GetDestination,
            List,
            List2,
            Count,
            GetServiceName,
            CheckForUpdates,
            Update,
            SetServiceName,
            Encrypt,
            Decrypt,
            SetConfigFileBackupRetention,
            SetCompressionLevel,
            AddDestination,
            RemoveDestination,
            RemoveAndDelete,
            Delete,
            Restore,
            PopulateConnectionID,
            PopulateConnectionID2,
            SetAWS,
            SetPerfmonCounters,
            SetSchedule,
            Export,
            ListUnreadableSecrets,
            SetPassword,
            ListCommunityTools,
            CheckCommunityTools,
            DeployCommunityTools,
            UpdateCommunityToolsManifest,
            AddCommunityToolKnownVersions
        }
    }
}