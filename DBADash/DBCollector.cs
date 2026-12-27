using DBADash.AvailabilityGroups;
using DBADash.Deadlocks;
using DBADash.EventLogs;
using DBADash.FailoverClusters;
using DBADash.SlowQueries;
using DBADash.InstanceMetadata;
using DBADash.QueryStats;
using Microsoft.Data.SqlClient;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using Microsoft.SqlServer.Management.Common;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Polly;
using Polly.Retry;
using Serilog;
using Serilog.Events;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Caching;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace DBADash
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum CollectionType
    {
        AgentJobs,
        Databases,
        DatabasesHADR,
        SysConfig,
        Drives,
        DBConfig,
        DBFiles,
        Corruption,
        OSInfo,
        TraceFlags,
        Drivers,
        CPU,
        BlockingSnapshot,
        IOStats,
        Waits,
        Backups,
        LogRestores,
        ServerProperties,
        ServerExtraProperties,
        OSLoadedModules,
        DBTuningOptions,
        AzureDBResourceStats,
        AzureDBServiceObjectives,
        AzureDBElasticPoolResourceStats,
        SlowQueries,
        LastGoodCheckDB,
        Alerts,
        ObjectExecutionStats,
        ServerPrincipals,
        ServerRoleMembers,
        ServerPermissions,
        DatabasePrincipals,
        DatabaseRoleMembers,
        DatabasePermissions,
        CustomChecks,
        PerformanceCounters,
        VLF,
        DatabaseMirroring,
        Jobs,
        JobHistory,
        AvailabilityReplicas,
        AvailabilityGroups,
        ResourceGovernorConfiguration,
        DatabaseQueryStoreOptions,
        AzureDBResourceGovernance,
        RunningQueries,
        MemoryUsage,
        SchemaSnapshot,
        DatabaseExtendedProperties,
        IdentityColumns,
        Instance,
        RunningJobs,
        TableSize,
        ServerServices,
        AvailableProcs,
        InstanceMetadata,
        FailedLogins,
        ResourceGovernorWorkloadGroups,
        ResourceGovernorResourcePools,
        ScheduleInfo,
        PerfmonCounters,
        Deadlocks,
        AGHealthEvents,
        QueryStats,
        LatchStats,
        SpinlockStats,
        ServiceBroker,
        ElasticJobs,
        TLSCertificate,
        SecurityConfig,
        MissingIndexes,
        IndexDefinitions,
        IndexUsage,
        FailoverCluster,
        FailoverClusterNodeEvents,
        RestartEvents
    }

    public enum HostPlatform
    {
        Linux,
        Windows
    }

    public class DBCollector : IErrorLogger
    {
        public DataSet Data;
        private string ConnectionString => Source.SourceConnection.ConnectionString;
        private DataTable dtErrors;
        /// <summary>
        /// Every collection run is reported either way (<see cref="CollectionRunsTable"/>).  With this on, the repository keeps
        /// each run as well as the hourly rollup, and the CPU and logical reads of each run are measured.
        /// Pass it to <see cref="CreateAsync"/>, so the Instance collection that runs there is measured too.  Set afterwards, the
        /// batch is still marked to keep each run - an hour with only some of its runs kept is read from the rollup, so a
        /// batch marked from the setting at creation alone would stop the runs being used at all.
        /// </summary>
        public bool LogInternalPerformanceCounters
        {
            get => logInternalPerformanceCounters;
            set
            {
                logInternalPerformanceCounters = value;
                if (dtCollectionRuns != null) CollectionRunsTable.SetStoreDetail(dtCollectionRuns, value);
            }
        }
        private bool logInternalPerformanceCounters;
        private DataTable dtCollectionRuns;
        /// <summary>Diagnostic counts (plans to collect, text from cache...) - collection durations are in <see cref="dtCollectionRuns"/></summary>
        private DataTable dtInternalPerfCounters;
        /// <summary>Where the connections measured for the run in progress add their CPU and reads.  Null when not measuring.</summary>
        private CollectionRunMeter activeMeter;
        public int PerformanceCollectionPeriodMins = 60;
        public List<PerfmonCounter> PerfmonCounters { get; set; }

        // Perfmon counter schema (PERF type + base property) is immutable per class, so resolve it at most
        // once per (host, class) for the life of the process rather than on every collection.  Only used as
        // a fallback for counters whose type isn't persisted in config (see PerfmonCounter.CounterType).
        private static readonly ConcurrentDictionary<string, Dictionary<string, PerfmonCounterDiscovery.DiscoveredCounter>> PerfmonMetadataCache
            = new(StringComparer.OrdinalIgnoreCase);

        private string computerName;
        private readonly CollectionType[] azureCollectionTypes = new[] { CollectionType.SlowQueries, CollectionType.AzureDBElasticPoolResourceStats, CollectionType.AzureDBServiceObjectives, CollectionType.AzureDBResourceStats, CollectionType.CPU, CollectionType.DBFiles, CollectionType.Databases, CollectionType.DBConfig, CollectionType.TraceFlags, CollectionType.ObjectExecutionStats, CollectionType.BlockingSnapshot, CollectionType.IOStats, CollectionType.Waits, CollectionType.ServerProperties, CollectionType.DBTuningOptions, CollectionType.SysConfig, CollectionType.DatabasePrincipals, CollectionType.DatabaseRoleMembers, CollectionType.DatabasePermissions, CollectionType.OSInfo, CollectionType.CustomChecks, CollectionType.PerformanceCounters, CollectionType.VLF, CollectionType.DatabaseQueryStoreOptions, CollectionType.AzureDBResourceGovernance, CollectionType.RunningQueries, CollectionType.IdentityColumns, CollectionType.TableSize, CollectionType.AvailableProcs, CollectionType.DatabaseExtendedProperties, CollectionType.Deadlocks, CollectionType.QueryStats, CollectionType.LatchStats, CollectionType.SpinlockStats, CollectionType.ElasticJobs, CollectionType.MissingIndexes, CollectionType.IndexDefinitions, CollectionType.IndexUsage, CollectionType.MemoryUsage };
        private readonly CollectionType[] azureOnlyCollectionTypes = new[] { CollectionType.AzureDBElasticPoolResourceStats, CollectionType.AzureDBResourceStats, CollectionType.AzureDBServiceObjectives, CollectionType.AzureDBResourceGovernance, CollectionType.ElasticJobs };
        private readonly CollectionType[] azureMasterOnlyCollectionTypes = new[] { CollectionType.AzureDBElasticPoolResourceStats };
        public DBADashSource Source;
        private bool noWMI;
        private bool IsAzureDB;
        private bool isAzureMasterDB;
        private bool IsRDS;
        private string instanceName;
        private string dbName;
        private string productVersion;
        private HostPlatform platform;
        public DateTime JobLastModified = DateTime.MinValue;

        /// <summary>
        /// Set when a Jobs collection ran but was skipped because nothing changed since <see cref="JobLastModified"/>.
        /// Distinguishes a legitimate no-op (emit a heartbeat so monitoring knows the collection is alive) from a
        /// failure or unsupported instance (no heartbeat, so the collection is allowed to go stale/critical).
        /// </summary>
        public bool JobsSkippedNoChange;
        private bool IsHadrEnabled;
        private bool IsClustered;
        private bool IsContainedAG;
        private static readonly ResiliencePipeline EnabledPipeline = CreatePipeline();
        private static readonly ResiliencePipeline DisabledRetryPipeline = new ResiliencePipelineBuilder().Build();
        private ResiliencePipeline pipeline => DisableRetry ? DisabledRetryPipeline : EnabledPipeline;
        private DatabaseEngineEdition engineEdition;
        public bool IsExtendedEventsNotSupportedException;
        private readonly bool DisableRetry;

        /// <summary>
        /// Where this run's deadlock read got to, and the key it belongs to, held until the events it read have
        /// been written.  See <see cref="CommitDeadlockCursor"/>.
        /// </summary>
        private (string Key, DeadlockCollectionState State)? pendingDeadlockCursor;

        /// <summary>
        /// Where this run's slow query read got to, for the modes that read an event file or an existing session.
        /// Held until written, as <see cref="pendingDeadlockCursor"/> is.  See <see cref="CommitReadPositions"/>.
        /// </summary>
        private (string Key, SlowQueryCollectionState State)? pendingSlowQueryCursor;

        /// <summary>
        /// Where this run's AlwaysOn_health read got to.  Held until written, as <see cref="pendingDeadlockCursor"/> is.
        /// See <see cref="CommitReadPositions"/>.
        /// </summary>
        private (string Key, AGHealthEventCollectionState State)? pendingAGHealthEventCursor;

        /// <summary>
        /// The SQL Server process (its start ticks) this run has finished reading the failover cluster diagnostics log for.  Held until written, as
        /// <see cref="pendingDeadlockCursor"/> is.  See <see cref="CommitReadPositions"/>.
        /// </summary>
        private (string Key, long StartTicks)? pendingFailoverClusterLog;

        /// <summary>The nodes this run has finished reading the System log of.  Held until written too.</summary>
        private List<(string Node, long StartTicks, DateTime? ReadAgain)> pendingFailoverClusterNodes = new();

        /// <summary>The server this run has finished reading the event logs of, for why SQL Server restarted.  Held until written too.</summary>
        private (string Computer, long StartTicks, DateTime? ReadAgain)? pendingRestartEvents;

        /// <summary>
        /// This run's query stats result, kept for the text collection that follows it: the statements it
        /// stored are the ones whose text is worth fetching.  Its baseline has already moved on - see
        /// <see cref="QueryStatsBaselineStore"/>.
        /// </summary>
        private QueryStatsResult queryStats;

        /// <summary>
        /// Handles whose text this run has already asked for.  The cache only learns about a handle once the
        /// data has been written, so within a single run it is this set that stops two collections fetching
        /// the same text twice and sending a table the repository cannot insert.
        /// </summary>
        private readonly HashSet<string> textHandlesRequested = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Cache keys of the query shapes this run made a template for.  Like the text handles, they only go into
        /// the cache once the data has been written - see <see cref="CacheCollectedText"/>.
        /// </summary>
        private readonly List<string> queryStatsTemplatesCollected = new();

        /// <summary>
        /// How long a shape's template counts as sent.  When it lapses the template is sent again, which the
        /// repository ignores where it already has one, so this decides how often that happens - and how long a
        /// template lost on the way stays lost: one in a collection the repository refused as an overlap, say.
        /// Absolute rather than sliding for that reason, since a shape kept every interval would never let a
        /// sliding entry lapse.  A day: one fetch per shape per day.
        /// </summary>
        private static readonly TimeSpan QueryStatsTemplateLifetime = TimeSpan.FromDays(1);

        /// <summary>
        /// Cache keys of the plan shapes this run sent a plan for.  Like the templates, they only go into the cache
        /// once the data has been written - see <see cref="CacheCollectedPlans"/>.
        /// </summary>
        private readonly List<string> queryStatsPlansCollected = new();

        /// <summary>
        /// How long a plan shape's plan counts as sent - absolute, and a day, for the reasons
        /// <see cref="QueryStatsTemplateLifetime"/> gives.  A plan sent again is ignored by the repository where it
        /// already has one, so this decides how often each plan in use is fetched: once a day.
        /// </summary>
        private static readonly TimeSpan QueryStatsPlanLifetime = TimeSpan.FromDays(1);

        /// <summary>
        /// How long a plan that could not be fetched waits before it is asked for again: evicted between the read
        /// and the fetch, recompiled to another shape, or in an encrypted module.  Long enough that a plan which
        /// never stays cached does not take a place under the cap every interval.
        /// </summary>
        private static readonly TimeSpan QueryStatsPlanRetryDelay = TimeSpan.FromHours(1);

        // SqlClient connections never issue SET ARITHABORT ON, and ARITHABORT is only implicitly ON when
        // ANSI_WARNINGS is ON *and* the connection database's compatibility level is >= 90.  On instances
        // where the connection database is at compatibility level 80 (or has ANSI_WARNINGS OFF) any collection
        // query that uses XML data type methods (e.g. CPU ring-buffer parsing) fails with "SET options have
        // incorrect settings: 'ARITHABORT'".  This can't be set via the connection string in Microsoft.Data.SqlClient,
        // and it doesn't survive pooled connection reuse (sp_reset_connection resets SET options), so it must ride
        // along in each command batch.  Prepending it makes collection independent of the target's session/database
        // settings.  See issue #1981 (same compatibility-level root cause).
        private const string SetArithAbortOn = "SET ARITHABORT ON;\n";
        public List<Exception> Exceptions = new();
        public int FailedLoginsBackfillMinutes { get; set; } = CollectionConfig.DefaultFailedLoginsBackfillMinutes;

        /// <summary>
        /// Ring buffer size for the deadlock session DBA Dash creates.  Only reaches Azure SQL Database and
        /// Azure SQL Managed Instance - see <see cref="CollectionConfig.DeadlockXERingBufferKB"/>.
        /// </summary>
        public int DeadlockXERingBufferKB { get; set; } = CollectionConfig.DefaultDeadlockXERingBufferKB;

        /// <summary>
        /// How long a first run's system_health backfill may take - see
        /// <see cref="CollectionConfig.DeadlockBackfillTimeLimitSeconds"/>.  0 is no limit.
        /// </summary>
        public int DeadlockBackfillTimeLimitSeconds { get; set; } = CollectionConfig.DefaultDeadlockBackfillTimeLimitSeconds;

        /// <summary>
        /// Most databases the Service Broker collection will visit - see <see cref="CollectionConfig.ServiceBrokerMaxDatabases"/>.  0 is no limit.
        /// </summary>
        public int ServiceBrokerMaxDatabases { get; set; } = CollectionConfig.DefaultServiceBrokerMaxDatabases;

        /// <summary>
        /// The most queries kept for each missing index suggestion, by estimated benefit - on SQL 2019 and later, where the
        /// optimizer records which queries wanted it.
        /// </summary>
        public int MissingIndexMaxQueriesPerIndex { get; set; } = 10;

        /// <summary>The IndexDefinitions collection's limits - see <see cref="CollectionConfig.GetIndexDefinitionLimits"/>.</summary>
        public IndexDefinitionLimits IndexDefinitionLimits { get; set; } = new();

        /// <summary>
        /// What the IndexDefinitions collection last sent for each database, and when it last visited each - so definitions that
        /// haven't changed aren't sent again, and the databases visited least recently go first.  Held by the service between
        /// runs; null sends them all.  Replaced by each IndexDefinitions collection.
        /// </summary>
        public IReadOnlyDictionary<string, IndexDefinitionsSent> IndexDefinitionsSent { get; set; }

        /// <summary>
        /// What the IndexUsage collection last sent - so only the rows that changed since are sent, and every row once a day
        /// (<see cref="IndexUsageTables.FullSendInterval"/>).  Held by the service between runs; null sends every row.  Replaced
        /// by each IndexUsage collection.
        /// </summary>
        public IndexUsageSent IndexUsageSent { get; set; }

        /// <summary>
        /// Elastic job executions created since this time (UTC) are collected.  Held by the service between runs - null for the
        /// first, which goes back <see cref="ElasticJobsTables.InitialLookbackDays"/> and also collects every active execution.
        /// Moved on by each Elastic Jobs collection to the time it ran on the job database's server, less
        /// <see cref="ElasticJobsTables.OverlapMinutes"/> - or to the creation time of the oldest execution still active, if that's
        /// earlier, so an execution keeps being collected until it's seen complete.
        /// </summary>
        public DateTime? ElasticJobsFromUtc { get; set; }

        /// <summary>
        /// Collect every active elastic job execution, however old, as well as those created since <see cref="ElasticJobsFromUtc"/>.
        /// Always the case for the first collection (no <see cref="ElasticJobsFromUtc"/>).  For a collection run on demand, which
        /// has no state from the previous collection.
        /// </summary>
        public bool ElasticJobsCollectAllActive { get; set; }

        /// <summary>
        /// Hash of the elastic job definitions (jobs, steps, target group members) last sent, and when.  The collection only returns the
        /// definitions when they've changed - or at least every <see cref="ElasticJobsTables.DefinitionsRefreshMinutes"/>.  Held by the service
        /// between runs; null sends them.
        /// </summary>
        public byte[] ElasticJobsDefinitionsHash { get; set; }

        /// <inheritdoc cref="ElasticJobsDefinitionsHash"/>
        public DateTime? ElasticJobsDefinitionsSentUtc { get; set; }

        /// <summary>How long to cache whether a database is an elastic job database - see <see cref="IsElasticJobDatabase"/></summary>
        public const int ElasticJobDatabaseCacheMinutes = 60;

        /// <summary>
        /// True for a scheduled collection, which schedules the system_health backfill on an instance's first
        /// Deadlocks run.  False - the default - for a triggered collection, which reads the configured session and
        /// leaves the backfill to the scheduled collection: a connection with a dedicated session configured is
        /// expected to have the Deadlocks collection scheduled, and a triggered run has no queue to hand the
        /// backfill to.  A connection with no session configured reads system_health whenever it is triggered - see
        /// <see cref="OnDemandDeadlockXESessionName"/> - so has no backfill to schedule.
        /// </summary>
        public bool ScheduleDeadlockBackfill { get; set; }

        /// <summary>
        /// Session the Deadlocks collection reads when configuration has switched the collection off for this
        /// connection and the user has asked, from the GUI, for it to run anyway.  Null for every scheduled
        /// collection, which reads <see cref="DBADashSource.DeadlockXESessionName"/> as normal.
        ///
        /// <para>In practice this is always <see cref="DBADashSource.SystemHealthXESessionName"/>: it is the
        /// only session that is already running on an instance that was never configured to collect, and the
        /// only one that holds deadlocks from before the request was made.  Read only, like any session DBA
        /// Dash does not own, so an on-demand run neither creates nor alters anything on the instance.</para>
        /// </summary>
        public string OnDemandDeadlockXESessionName { get; set; }

        /// <summary>
        /// Check AlwaysOn_health now even where a recent check found nothing to collect - see
        /// <see cref="AGHealthEventCollector.RecheckInterval"/>.  Set for a collection the user triggered.
        /// </summary>
        public bool ForceAGHealthEventsCheck { get; set; }

        public const int DefaultIdentityCollectionThreshold = 5;

        /// <summary>
        /// % Used threshold for IdentityColumns collection
        /// </summary>
        public int IdentityCollectionThreshold = DefaultIdentityCollectionThreshold;

        private readonly CacheItemPolicy policy = new()
        {
            SlidingExpiration = TimeSpan.FromMinutes(60)
        };

        private readonly MemoryCache cache = MemoryCache.Default;
        private readonly Stopwatch swatch = new();
        private string currentCollection;
        private Version SQLVersion = new();

        /// <summary>
        /// Cache lifetime in minutes for Resource Governor Workload Groups applicability check
        /// </summary>
        public const int ResourceGovernorWorkloadGroupsCacheMinutes = 60;

        private bool IsTableValuedConstructorsSupported => SQLVersion.Major > 9;

        private const int TableSizeCollectionThresholdMBDefault = 100;
        private const string TableSizeDatabasesDefault = "*";
        private const int TableSizeMaxTableThresholdDefault = 2000;
        private const int TableSizeMaxDatabaseThreshold = 500;

        // TableSize collection uses STRING_SPLIT (to parse the database include/exclude filter), which requires the
        // connection database to be at compatibility level 130 (SQL 2016) or higher.  Note this is the compatibility
        // level of the connection database (initial catalog), not the engine version - a 2016+ engine can still fail
        // here if the initial catalog (e.g. master) is left at a lower compatibility level.  See issue #1196.
        private const int TableSizeMinCompatibilityLevel = 130;
        public string ConnectionID => Data.Tables["DBADash"]?.Rows[0]["ConnectionID"].ToString();

        public int Job_instance_id
        {
            get
            {
                if (!Data.Tables.Contains("JobHistory")) return job_instance_id;
                var jh = Data.Tables["JobHistory"];
                if (jh is { Rows.Count: > 0 })
                {
                    job_instance_id = Convert.ToInt32(jh.Compute("max(instance_id)", string.Empty));
                }
                return job_instance_id;
            }
            set => job_instance_id = value;
        }

        private int job_instance_id;

        private static ResiliencePipeline CreatePipeline()
        {
            return new ResiliencePipelineBuilder()
                .AddRetry(new RetryStrategyOptions
                {
                    ShouldHandle = new PredicateBuilder().Handle<Exception>(Utility.ShouldRetry),
                    DelayGenerator = static args =>
                    {
                        var delay = args.AttemptNumber switch
                        {
                            0 => TimeSpan.FromSeconds(2),
                            1 => TimeSpan.FromSeconds(10),
                            _ => TimeSpan.FromSeconds(30)
                        };
                        return new ValueTask<TimeSpan?>(delay);
                    },
                    MaxRetryAttempts = 2,
                })
                .Build();
        }

        public async Task<DateTime> GetJobLastModifiedAsync()
        {
            await using SqlConnection cn = new(ConnectionString);
            await using SqlCommand cmd = new(SqlStrings.MaxJobLastModified, cn);
            await cn.OpenAsync();
            var result = await cmd.ExecuteScalarAsync();
            return result == DBNull.Value || result == null ? DateTime.MinValue : (DateTime)result;
        }

        public bool IsXESupported => !IsExtendedEventsNotSupportedException && DBADashConnection.IsXESupported(productVersion);

        public bool IsQueryStoreSupported => IsAzureDB || engineEdition == DatabaseEngineEdition.SqlManagedInstance || (!productVersion.StartsWith("8.") && !productVersion.StartsWith("9.") && !productVersion.StartsWith("10.") && !productVersion.StartsWith("11.") && !productVersion.StartsWith("12."));

        private DBCollector(DBADashSource source, string serviceName, bool disableRetry, bool logInternalPerformanceCounters)
        {
            DisableRetry = disableRetry;
            LogInternalPerformanceCounters = logInternalPerformanceCounters;
            Source = source;
        }

        public static async Task<DBCollector> CreateAsync(DBADashSource source, string serviceName, bool disableRetry = false, bool logInternalPerformanceCounters = false)
        {
            var collector = new DBCollector(source, serviceName, disableRetry, logInternalPerformanceCounters);
            await collector.StartupAsync();
            return collector;
        }

        /// <summary>
        /// Minimum database compatibility level DBA-Dash supports.  90 = SQL Server 2005, the minimum
        /// supported version.  Below this (i.e. compatibility level 80 / SQL 2000 semantics) collections that
        /// use table-valued dynamic management functions (e.g. IOStats, Drives, VLF) or XML data type methods
        /// fail against the connection database.  See issue #1981.
        /// </summary>
        private const int MinSupportedCompatibilityLevel = 90;

        // Compatibility level of the connection database (the initial catalog), captured during the Instance
        // collection (which always runs first).  Null if it couldn't be determined.
        private int? connectionDBCompatibilityLevel;

        public void LogError(Exception ex, string errorSource, string errorContext = "Collect")
        {
            // When the failure is explained by an unsupported connection-database compatibility level, put the
            // note on the error line itself (not a separate lower-severity line that a raised minimum log level
            // could filter out) and prepend it to the CollectionErrorLog message.
            var unsupportedCompatibilityNote = GetUnsupportedCompatibilityNote(ex);
            if (unsupportedCompatibilityNote == null)
            {
                Log.Error(ex, "{ErrorContext} {ErrorSource} {Source}", errorContext, errorSource, Source.SourceConnection.ConnectionForPrint);
            }
            else
            {
                Log.Error(ex, "{Note} {ErrorContext} {ErrorSource} {Source}", unsupportedCompatibilityNote, errorContext, errorSource, Source.SourceConnection.ConnectionForPrint);
            }
            Exceptions.Add(ex);

            var errorMessage = unsupportedCompatibilityNote == null
                ? ex.ToString()
                : unsupportedCompatibilityNote + Environment.NewLine + Environment.NewLine + ex;
            LogDBError(errorSource, errorMessage, errorContext);
        }

        /// <summary>
        /// When a collection fails with a syntax error (Msg 102) and the database used as the initial catalog for
        /// the source connection is at an unsupported compatibility level (below 90), returns a clear message
        /// explaining that the configuration is unsupported and how to resolve it.  Returns null otherwise.
        /// The syntax error is restricted deliberately: under compatibility level 80 the collection queries that
        /// use table-valued DMVs (IOStats, Drives, VLF) fail to parse with Msg 102, whereas other errors on the
        /// same instance are unrelated to the compatibility level and shouldn't be mislabelled.  This is a single
        /// generic check rather than per-collection handling.  The compatibility level is captured during the
        /// Instance collection.
        /// </summary>
        private string GetUnsupportedCompatibilityNote(Exception ex)
        {
            if (!ContainsSyntaxError(ex)) return null;
            if (connectionDBCompatibilityLevel is null or >= MinSupportedCompatibilityLevel) return null;

            var (database, resolveDatabase) = GetConnectionDatabasePhrasing();
            return $"{database} is at compatibility level {connectionDBCompatibilityLevel}, which is not supported.  DBA-Dash requires compatibility level {MinSupportedCompatibilityLevel} (SQL Server 2005) or higher.  Some collections use table-valued dynamic management functions or XML data type methods that fail at this compatibility level.  To resolve, increase the compatibility level of {resolveDatabase}, or change the initial catalog of the source connection to a database with a supported compatibility level.";
        }

        /// <summary>
        /// Returns two consistent phrasings referring to the connection database (initial catalog) for use in
        /// compatibility-level error messages: <c>subject</c> to open a sentence (e.g. "The database 'master' ...")
        /// and <c>resolve</c> for mid-sentence use (e.g. "... increase the compatibility level of the 'master'
        /// database").  Centralised so the wording stays consistent across the checks that reference it.
        /// </summary>
        private (string subject, string resolve) GetConnectionDatabasePhrasing()
        {
            var subject = string.IsNullOrEmpty(dbName) ? "The database used as the initial catalog for the source connection" : $"The database '{dbName}' (the initial catalog for the source connection)";
            var resolve = string.IsNullOrEmpty(dbName) ? "that database" : $"the '{dbName}' database";
            return (subject, resolve);
        }

        /// <summary>
        /// True if a SQL syntax error (Msg 102 - "Incorrect syntax near ...") appears anywhere in the exception
        /// tree.  Some call sites wrap the original SqlException (e.g. RunningQueries text/plan collection wraps it
        /// in a new Exception), so the whole InnerException / AggregateException tree is searched rather than only
        /// the top-level exception.
        /// </summary>
        private static bool ContainsSyntaxError(Exception ex) => ex switch
        {
            null => false,
            SqlException { Number: 102 } => true,
            AggregateException agg => agg.InnerExceptions.Any(ContainsSyntaxError),
            _ => ContainsSyntaxError(ex.InnerException)
        };

        public void ClearErrors()
        {
            dtErrors.Rows.Clear();
        }

        public int ErrorCount => dtErrors.Rows.Count;

        private void LogDBError(string errorSource, string errorMessage, string errorContext = "Collect")
        {
            AddErrorRow(ref dtErrors, errorSource, errorMessage, errorContext);
        }

        public static void AddErrorRow(ref DataTable dt, string errorSource, string errorMessage, string errorContext)
        {
            var rError = dt.NewRow();
            rError["ErrorSource"] = errorSource;
            rError["ErrorMessage"] = errorMessage;
            rError["ErrorContext"] = errorContext;
            dt.Rows.Add(rError);
        }

        /// <summary>
        /// A collection run in progress - see <see cref="BeginRun"/>.
        /// </summary>
        private sealed class CollectionRunState
        {
            public string Reference { get; init; }
            public string Step { get; init; }
            public DateTime StartUtc { get; init; }
            /// <summary>Errors logged before the run started - the ones after are the run's</summary>
            public int ErrorBaseline { get; init; }
            /// <summary>Tables already collected when the run started - a table added after is data the run collected</summary>
            public HashSet<string> TablesBefore { get; init; }
            public CollectionRunMeter Meter { get; init; }
            public int Attempts { get; set; } = 1;
            public bool Failed { get; set; }
        }

        /// <summary>
        /// Starts recording a collection run.  Runs are sequential within a collector, so the meter for this run is the
        /// one the connections opened from now on add to.
        /// </summary>
        private CollectionRunState BeginRun(string reference, string step = "")
        {
            activeMeter = LogInternalPerformanceCounters ? new CollectionRunMeter() : null;
            return new CollectionRunState
            {
                Reference = reference,
                Step = step,
                StartUtc = DateTime.UtcNow,
                ErrorBaseline = dtErrors.Rows.Count,
                TablesBefore = Data.Tables.Cast<DataTable>().Select(t => t.TableName).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Meter = activeMeter
            };
        }

        /// <summary>Tables that are about the collector rather than data collected</summary>
        private static readonly HashSet<string> NotCollectedData = new(StringComparer.OrdinalIgnoreCase) { "Errors", CollectionRunsTable.TableName, "InternalPerformanceCounters" };

        /// <summary>
        /// Records how the run went in <see cref="CollectionRunsTable"/>.  <paramref name="durationMs"/> is the last attempt, as the
        /// Collection Duration (ms) counter always was - the CPU and reads are all attempts, which is what the run cost.
        /// Null for a run that never got as far as collecting, so it doesn't pull the average duration down.
        /// </summary>
        private void EndRun(CollectionRunState run, double? durationMs)
        {
            if (ReferenceEquals(activeMeter, run.Meter))
            {
                activeMeter = null;
            }
            if (dtCollectionRuns == null) return;
            var row = dtCollectionRuns.NewRow();
            row["Reference"] = run.Reference;
            row["Step"] = run.Step;
            row["SnapshotDate"] = run.StartUtc;
            row["Status"] = (byte)GetRunStatus(run);
            row["Attempts"] = (byte)Math.Clamp(run.Attempts, 1, byte.MaxValue);
            row["DurationMs"] = durationMs is { } ms ? (int)Math.Clamp(Math.Round(ms), 0, int.MaxValue) : DBNull.Value;
            row["CpuMs"] = run.Meter?.CpuMs is { } cpu ? (int)Math.Clamp(cpu, 0, int.MaxValue) : DBNull.Value;
            row["LogicalReads"] = run.Meter?.LogicalReads is { } reads ? reads : DBNull.Value;
            dtCollectionRuns.Rows.Add(row);
        }

        /// <summary>The run's status - see <see cref="CollectionRunsTable.GetStatus"/></summary>
        private CollectionRunStatus GetRunStatus(CollectionRunState run)
        {
            var errors = dtErrors.Rows.Cast<DataRow>()
                .Skip(Math.Min(run.ErrorBaseline, dtErrors.Rows.Count))
                .Select(r => new RunError(r["ErrorSource"] as string ?? string.Empty, r["ErrorContext"] as string ?? string.Empty, r["ErrorMessage"] as string ?? string.Empty));
            var collectedData = Data.Tables.Cast<DataTable>()
                .Any(t => !run.TablesBefore.Contains(t.TableName) && !NotCollectedData.Contains(t.TableName));
            return CollectionRunsTable.GetStatus(run.Reference, run.Failed, run.Attempts, collectedData, errors);
        }

        /// <summary>
        /// Measures the CPU and logical reads of an open connection for the run in progress - dispose it once the
        /// connection's work is done, before closing it.  Null (no queries run) when not measuring.
        /// </summary>
        private Task<SessionUsageMeasurement> MeasureAsync(SqlConnection cn) => SessionUsageMeasurement.StartAsync(cn, activeMeter);

        private SessionUsageMeasurement Measure(SqlConnection cn) => SessionUsageMeasurement.Start(cn, activeMeter);

        private bool IsResourceGovernorApplicable()
        {
            // Always true for SQL MI
            if (engineEdition == DatabaseEngineEdition.SqlManagedInstance) return true;

            // Feature didn't exist before SQL 2008 (v10)
            if (SQLVersion.Major < 10) return false;

            if (SQLVersion.Major >= 17)
            {
                // SQL 2025+ supports both Enterprise and Standard (Including Enterprise Developer & Standard Developer)
                return engineEdition is DatabaseEngineEdition.Enterprise or DatabaseEngineEdition.Standard;
            }

            // 2008 - 2022: Enterprise Edition Only (Including Developer)
            return engineEdition == DatabaseEngineEdition.Enterprise;
        }

        private bool IsResourceGovernorInUse()
        {
            var cacheKey = $"ResourceGovernorInUse_{ConnectionID}";

            // Check cache first to avoid quering the DB each time
            if (cache.Get(cacheKey) is bool cachedResult)
            {
                return cachedResult;
            }
            bool hasWorkloadGroups;
            try
            {
                // Not in cache, query the database
                hasWorkloadGroups = HasWorkloadGroups();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error checking if Resource Governor is in use for instance {ConnectionID}. Assuming not applicable.", ConnectionID);
                return false;
            }

            // Cache the result
            var cachePolicy = new CacheItemPolicy
            {
                AbsoluteExpiration = DateTimeOffset.Now.AddMinutes(ResourceGovernorWorkloadGroupsCacheMinutes)
            };
            cache.Set(cacheKey, hasWorkloadGroups, cachePolicy);
            if (!hasWorkloadGroups)
            {
                Log.Information("ResourceGovernorWorkloadGroups/ResourceGovernorResourcePools for instance {ConnectionID} are disabled as no workload groups have been defined.", ConnectionID);
            }

            return hasWorkloadGroups;
        }

        private bool HasWorkloadGroups()
        {
            using var cn = new SqlConnection(ConnectionString);
            using var cmd = new SqlCommand(SqlStrings.HasWorkloadGroups, cn);
            cn.Open();
            return (bool)cmd.ExecuteScalar();
        }

        private void CreateInternalPerformanceCountersDataTable()
        {
            dtInternalPerfCounters = new("InternalPerformanceCounters")
            {
                Columns =
                {
                    new DataColumn("SnapshotDate", typeof(DateTime)),
                    new DataColumn("object_name"),
                    new DataColumn("counter_name"),
                    new DataColumn("instance_name"),
                    new DataColumn("cntr_value", typeof(decimal)),
                    new DataColumn("cntr_type", typeof(int))
                }
            };
            Data.Tables.Add(dtInternalPerfCounters);
        }

        private void LogInternalPerformanceCounter(string objectName, string counterName, string instance, decimal counterValue)
        {
            if (!LogInternalPerformanceCounters) return;
            if (dtInternalPerfCounters == null)
            {
                CreateInternalPerformanceCountersDataTable();
            }
            var row = dtInternalPerfCounters!.NewRow();
            row["SnapshotDate"] = DateTime.UtcNow;
            row["object_name"] = objectName;
            row["counter_name"] = counterName;
            row["instance_name"] = instance;
            row["cntr_value"] = counterValue;
            row["cntr_type"] = 65792;
            dtInternalPerfCounters.Rows.Add(row);
        }

        private void StartCollection(string type)
        {
            swatch.Reset();
            swatch.Start();
            currentCollection = type;
        }

        private void StopCollection()
        {
            if (!swatch.IsRunning) return;
            swatch.Stop();
            Log.Debug("Collect {Collection} on {Instance} completed in {Elapsed} ms", currentCollection, instanceName, swatch.ElapsedMilliseconds);
        }

        private async Task StartupAsync()
        {
            noWMI = Source.NoWMI;
            Data = new DataSet("DBADash");
            dtErrors = GetErrorDataTableSchema();

            Data.Tables.Add(dtErrors);
            dtCollectionRuns = CollectionRunsTable.Create();
            CollectionRunsTable.SetStoreDetail(dtCollectionRuns, LogInternalPerformanceCounters);
            CollectionRunsTable.SetBatchId(dtCollectionRuns, Guid.NewGuid());
            Data.Tables.Add(dtCollectionRuns);

            // A failure here means nothing is sent (the instance is offline) - so only a run that worked is recorded
            swatch.Reset();
            var run = BeginRun(CollectionType.Instance.ToString());
            await TryCollectAsync(async _ => await GetInstanceAsync(), "Instance", run);
            EndRun(run, swatch.Elapsed.TotalMilliseconds);
        }

        /// <summary>
        /// Runs collection action and retries on failure.  Errors are logged and collected in an AggregateException which is thrown if the action fails after all retries.
        /// </summary>
        /// <param name="action"></param>
        /// <param name="collection"></param>
        /// <returns></returns>
        /// <exception cref="AggregateException"></exception>
        private async Task TryCollectAsync(Func<CancellationToken, ValueTask> action, string collection, CollectionRunState run = null)
        {
            var errors = new List<Exception>();
            try
            {
                await pipeline.ExecuteAsync(async _ =>
                {
                    try
                    {
                        await action(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        if (Utility.ShouldRetry(ex) && !DisableRetry)
                        {
                            Log.Warning(ex, "Error collecting {Collection}", collection);
                        }

                        errors.Add(ex);
                        if (run != null)
                        {
                            run.Attempts = errors.Count;
                        }
                        throw;
                    }
                });
                if (run != null)
                {
                    run.Attempts = errors.Count + 1;
                }
                if (errors.Count > 0)
                {
                    LogError(new AggregateException($"{collection} succeeded after {errors.Count} attempts", errors),
                        collection, "Collect[Retry]");
                }
            }
            catch (DatabaseConnectionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!errors.Contains(ex))
                {
                    errors.Add(ex);
                }
                if (errors.Count == 1)
                {
                    throw;
                }
                throw new AggregateException($"{collection} collection failed after {errors.Count} attempts", errors);
            }
        }

        public static DataTable GetErrorDataTableSchema()
        {
            return new DataTable("Errors")
            {
                Columns =
                {
                    new DataColumn("ErrorSource"),
                    new DataColumn("ErrorMessage"),
                    new DataColumn("ErrorContext")
                }
            };
        }

        public async Task RemoveEventSessionsAsync()
        {
            if (IsXESupported)
            {
                var removeSQL = IsAzureDB ? SqlStrings.RemoveEventSessionsAzure : SqlStrings.RemoveEventSessions;
                await using var cn = new SqlConnection(ConnectionString);
                await using var cmd = new SqlCommand(removeSQL, cn);
                // The event file mode session can be left running on service stop - see KeepSlowQueryXESessionRunning.
                // The Azure scripts don't use it: that session is never created there.
                cmd.Parameters.Add("@KeepSlowQuerySession", SqlDbType.Bit).Value = Source.IsSlowQueryXESessionKeptRunning;
                await cn.OpenAsync();
                await cmd.ExecuteNonQueryAsync();
            }
        }

        public async Task StopEventSessionsAsync()
        {
            if (IsXESupported)
            {
                var removeSQL = IsAzureDB ? SqlStrings.StopEventSessionsAzure : SqlStrings.StopEventSessions;
                await using var cn = new SqlConnection(ConnectionString);
                await using var cmd = new SqlCommand(removeSQL, cn);
                cmd.Parameters.Add("@KeepSlowQuerySession", SqlDbType.Bit).Value = Source.IsSlowQueryXESessionKeptRunning;
                await cn.OpenAsync();
                await cmd.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// Drops any leftover ad-hoc XE session (<see cref="Messaging.XETraceMessage.SessionName"/>) on the instance.
        /// An ad-hoc trace normally drops itself in a finally block (or self-terminates on heartbeat loss), but a hard
        /// service crash - or the instance being unreachable at cleanup - can leave the session running with no
        /// consumer.  Unlike the slow-query sessions, nothing reconciles it periodically, so this is swept on service
        /// startup.  Always a DROP (never STOP-and-keep): ad-hoc traces are transient and, after a restart, there is no
        /// heartbeat or in-memory tracking, so a surviving session is by definition orphaned.  Covers both server-scoped
        /// (on-prem / MI) and database-scoped (Azure SQL DB) sessions.  The session name is a fixed, validated constant,
        /// so it is safe to inline.  Returns true only when a session actually existed and was dropped, so the caller
        /// can log the (rare) real cleanup without a misleading message on every startup.
        /// </summary>
        public async Task<bool> RemoveAdhocXESessionAsync(CancellationToken cancellationToken = default)
        {
            if (!IsXESupported) return false;
            var scope = IsAzureDB ? "ON DATABASE" : "ON SERVER";
            var catalog = IsAzureDB ? "sys.database_event_sessions" : "sys.server_event_sessions";
            var sql = $"IF EXISTS(SELECT 1 FROM {catalog} WHERE name = N'{Messaging.XETraceMessage.SessionName}') " +
                      $"BEGIN DROP EVENT SESSION [{Messaging.XETraceMessage.SessionName}] {scope}; SELECT CAST(1 AS bit); END " +
                      $"ELSE SELECT CAST(0 AS bit);";
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(sql, cn);
            await cn.OpenAsync(cancellationToken);
            return Convert.ToBoolean(await cmd.ExecuteScalarAsync(cancellationToken));
        }

        /// <summary>
        /// Drops every extended events session DBA Dash created on the instance, for a connection that's being removed:
        /// the slow query sessions (ring buffer and event file - including one kept running while the service is
        /// stopped), the deadlock session when DBA Dash manages it, and any ad-hoc trace.  A session the user created and
        /// DBA Dash only reads is left alone.  Event files stay in the log directory - SQL Server never deletes them on a
        /// drop.  Returns the sessions dropped.
        /// </summary>
        public Task<List<string>> DropDBADashEventSessionsAsync(CancellationToken cancellationToken = default)
        {
            var sessions = new List<string> { "DBADash_1", "DBADash_2", DBADashSource.ManagedSlowQueryXESessionName, Messaging.XETraceMessage.SessionName };
            if (string.Equals(Source.DeadlockXESessionName, DBADashSource.ManagedDeadlockXESessionName, StringComparison.OrdinalIgnoreCase))
            {
                sessions.Add(DBADashSource.ManagedDeadlockXESessionName);
            }
            return DropEventSessionsAsync(sessions, cancellationToken);
        }

        /// <summary>
        /// Drops the named extended events sessions where they exist - server or database scoped as the instance needs.
        /// Only for DBA Dash's own fixed session names, which are inlined.  Returns the sessions dropped.
        /// </summary>
        internal async Task<List<string>> DropEventSessionsAsync(IEnumerable<string> sessions, CancellationToken cancellationToken = default)
        {
            var dropped = new List<string>();
            if (!IsXESupported) return dropped;

            var scope = IsAzureDB ? "ON DATABASE" : "ON SERVER";
            var catalog = IsAzureDB ? "sys.database_event_sessions" : "sys.server_event_sessions";
            await using var cn = new SqlConnection(ConnectionString);
            await cn.OpenAsync(cancellationToken);
            foreach (var session in sessions)
            {
                // Fixed names, so safe to inline
                var sql = $"IF EXISTS(SELECT 1 FROM {catalog} WHERE name = N'{session}') " +
                          $"BEGIN DROP EVENT SESSION [{session}] {scope}; SELECT CAST(1 AS bit); END " +
                          "ELSE SELECT CAST(0 AS bit);";
                await using var cmd = new SqlCommand(sql, cn);
                if (Convert.ToBoolean(await cmd.ExecuteScalarAsync(cancellationToken)))
                {
                    dropped.Add(session);
                }
            }
            return dropped;
        }

        /// <summary>
        /// Add Metadata relating to the DBA Dash service used for collection.
        /// </summary>
        public static void AddDBADashServiceMetadata(ref DataTable dt)
        {
            var dashAgent = DBADashAgent.GetCurrent();
            dt.Columns.AddRange(new[]
            {
                new DataColumn("AgentVersion", typeof(string)),
                new DataColumn("ConnectionID", typeof(string)),
                new DataColumn("AgentHostName", typeof(string)),
                new DataColumn("AgentServiceName", typeof(string)),
                new DataColumn("AgentPath", typeof(string)),
                new DataColumn("ServiceSQSQueueUrl",typeof(string)),
                new DataColumn("S3Path",typeof(string)),
                new DataColumn("MessagingEnabled", typeof(bool)),
                new DataColumn("KillSessionEnabled", typeof(bool)),
                new DataColumn("PlanForcingEnabled", typeof(bool)),
                new DataColumn("AdhocXEMaxDurationSeconds", typeof(int)),
                new DataColumn("AllowedScripts", typeof(string)),
                new DataColumn("AllowedCustomProcs",typeof(string)),
                new DataColumn("ManageXESessions", typeof(string)),
                new DataColumn("WatchXESessions", typeof(string)),
                new DataColumn("AdhocXEEnabled", typeof(bool)),
                new DataColumn("ScheduleChangesEnabled", typeof(bool)),
                new DataColumn("ConnectionChangesEnabled", typeof(bool)),
                new DataColumn("PublicKey", typeof(string)),
                new DataColumn("PublicKeyCreated", typeof(DateTime))
            });
            if (dt.Rows.Count == 0)
            {
                dt.Rows.Add(dt.NewRow());
            }
            dt.Rows[0]["AgentVersion"] = dashAgent.AgentVersion;
            dt.Rows[0]["AgentHostName"] = dashAgent.AgentHostName;
            dt.Rows[0]["AgentServiceName"] = dashAgent.AgentServiceName;
            dt.Rows[0]["AgentPath"] = dashAgent.AgentPath;
            dt.Rows[0]["ServiceSQSQueueUrl"] = dashAgent.ServiceSQSQueueUrl;
            dt.Rows[0]["MessagingEnabled"] = dashAgent.MessagingEnabled;
            dt.Rows[0]["KillSessionEnabled"] = dashAgent.KillSessionEnabled;
            dt.Rows[0]["PlanForcingEnabled"] = dashAgent.PlanForcingEnabled;
            dt.Rows[0]["AdhocXEMaxDurationSeconds"] = dashAgent.AdhocXEMaxDurationSeconds;
            dt.Rows[0]["AllowedScripts"] = dashAgent.AllowedScripts == null || dashAgent.AllowedScripts.Count == 0
                ? DBNull.Value
                : string.Join(',', dashAgent.AllowedScripts);
            dt.Rows[0]["AllowedCustomProcs"] = dashAgent.AllowedCustomProcs == null || dashAgent.AllowedCustomProcs.Count == 0
                ? DBNull.Value
                : string.Join(',', dashAgent.AllowedCustomProcs);
            dt.Rows[0]["ManageXESessions"] = (object)dashAgent.ManageXESessions ?? DBNull.Value;
            dt.Rows[0]["WatchXESessions"] = (object)dashAgent.WatchXESessions ?? DBNull.Value;
            dt.Rows[0]["AdhocXEEnabled"] = dashAgent.AdhocXEEnabled;
            dt.Rows[0]["ScheduleChangesEnabled"] = dashAgent.ScheduleChangesEnabled;
            dt.Rows[0]["ConnectionChangesEnabled"] = dashAgent.ConnectionChangesEnabled;
            dt.Rows[0]["PublicKey"] = (object)dashAgent.PublicKey ?? DBNull.Value;
            dt.Rows[0]["PublicKeyCreated"] = (object)dashAgent.PublicKeyCreatedUtc ?? DBNull.Value;
        }

        public async Task GetInstanceAsync()
        {
            StartCollection(CollectionType.Instance.ToString());
            var dt = await GetDataTableAsync("DBADash", SqlStrings.Instance, CollectionCommandTimeout.GetDefaultCommandTimeout());
            AddDBADashServiceMetadata(ref dt);
            var clusterOrComputerName = (string)dt.Rows[0]["MachineName"];
            computerName = (string)dt.Rows[0]["ComputerNamePhysicalNetBIOS"];
            dbName = (string)dt.Rows[0]["DBName"];
            if (dt.Columns.Contains("ConnectionDBCompatibilityLevel") && dt.Rows[0]["ConnectionDBCompatibilityLevel"] != DBNull.Value)
            {
                connectionDBCompatibilityLevel = Convert.ToInt32(dt.Rows[0]["ConnectionDBCompatibilityLevel"]);
            }
            if (dt.Rows[0]["Instance"] == DBNull.Value)
            {
                dt.Rows[0]["Instance"] = "";
                Log.Warning("@@SERVERNAME returned NULL for {Source}.  Consider fixing with sp_addserver", Source.SourceConnection.ConnectionForPrint);
            }
            instanceName = (string)dt.Rows[0]["Instance"];
            productVersion = (string)dt.Rows[0]["ProductVersion"];
            if (!Version.TryParse(productVersion, out SQLVersion))
            {
                Log.Warning("Unable to parse ProductVersion to Version object");
            }
            string hostPlatform = (string)dt.Rows[0]["host_platform"];
            engineEdition = (DatabaseEngineEdition)Convert.ToInt32(dt.Rows[0]["EngineEdition"]);
            string containedAGName = Convert.ToString(dt.Rows[0]["contained_availability_group_name"]);
            IsContainedAG = !string.IsNullOrEmpty(containedAGName);

            if (!Enum.TryParse(hostPlatform, out platform))
            {
                Log.Error("GetInstance: host_platform parse error");
                LogDBError("Instance", "host_platform parse error");
                platform = HostPlatform.Windows;
            }
            if (platform == HostPlatform.Linux) // Disable WMI collection for Linux
            {
                Log.Debug("Instance {Instance} is a Linux instance. WMI collections are disabled.", instanceName);
                noWMI = true;
            }
            IsRDS = (bool)dt.Rows[0]["IsRDS"];
            if (IsRDS)
            {
                noWMI = true;
            }
            if (engineEdition == DatabaseEngineEdition.SqlDatabase)
            {
                IsAzureDB = true;
                if (dbName == "master")
                {
                    isAzureMasterDB = true;
                }
            }

            if (computerName.Length == 0)
            {
                noWMI = true;
            }
            if (string.IsNullOrEmpty(Source.ConnectionID))
            {
                if (IsAzureDB)
                {
                    // A read-only replica connection (ApplicationIntent=ReadOnly routed to a readable secondary)
                    // reports the same @@SERVERNAME and DB_NAME() as the primary, so it must be given a distinct
                    // ConnectionID to avoid colliding with the primary instance in the repository.  This mirrors the
                    // "|ReadOnly" suffix the config tool applies, and covers replicas added manually without an
                    // explicit ConnectionID.
                    var isReadOnlyReplica = dt.Columns.Contains("IsReadOnlyReplica") && dt.Rows[0]["IsReadOnlyReplica"] != DBNull.Value && (bool)dt.Rows[0]["IsReadOnlyReplica"];
                    dt.Rows[0]["ConnectionID"] = instanceName + "|" + dbName + (isReadOnlyReplica ? "|ReadOnly" : "");
                    noWMI = true;
                }
                else if (!string.IsNullOrEmpty(containedAGName)) // Use the name of the contained AG as the ConnectionID.
                {
                    dt.Rows[0]["ConnectionID"] = containedAGName;
                }
                else if (string.IsNullOrEmpty(instanceName))
                {
                    dt.Rows[0]["ConnectionID"] = clusterOrComputerName;
                }
                else
                {
                    dt.Rows[0]["ConnectionID"] = instanceName;
                }
            }
            else
            {
                dt.Rows[0]["ConnectionID"] = Source.ConnectionID;
            }
            IsHadrEnabled = dt.Rows[0]["IsHadrEnabled"] != DBNull.Value && Convert.ToBoolean(dt.Rows[0]["IsHadrEnabled"]);
            IsClustered = dt.Rows[0]["IsClustered"] != DBNull.Value && Convert.ToBoolean(dt.Rows[0]["IsClustered"]);

            Data.Tables.Add(dt);
            StopCollection();
        }

        public async Task CollectAsync(CollectionType[] collectionTypes)
        {
            foreach (CollectionType type in collectionTypes)
            {
                await CollectAsync(type);
            }
        }

        public async Task CollectAsync(Dictionary<string, CustomCollection> customCollections)
        {
            foreach (var customCollection in customCollections)
            {
                var collectionReference = "UserData." + customCollection.Key;
                swatch.Reset();
                var run = BeginRun(collectionReference);
                try
                {
                    await TryCollectAsync(async _ =>
                    {
                        StartCollection(collectionReference);
                        await CollectAsync(customCollection);
                        StopCollection();
                    }, collectionReference, run);
                }
                catch (SqlException ex) when (ex.Number == 2812)
                {
                    StopCollection();
                    run.Failed = true;
                    var message = $"Warning: Custom collection stored procedure {customCollection.Value.ProcedureName} doesn't exist";
                    LogDBError(collectionReference, message);
                    Log.Error(ex, "Custom collection stored procedure {Procedure} doesn't exist", customCollection.Value.ProcedureName);
                }
                catch (Exception ex)
                {
                    StopCollection();
                    run.Failed = true;
                    LogError(ex, collectionReference);
                }
                EndRun(run, swatch.Elapsed.TotalMilliseconds);
            }
        }

        public async Task CollectAsync(KeyValuePair<string, CustomCollection> customCollection)
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(customCollection.Value.ProcedureName, cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = customCollection.Value.CommandTimeout ?? CollectionCommandTimeout.GetDefaultCommandTimeout() };
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var dt = new DataTable("UserData." + customCollection.Key);
            da.Fill(dt);
            Data.Tables.Add(dt);
        }

        private static string EnumToString(Enum en)
        {
            return Enum.GetName(en.GetType(), en);
        }

        /// <summary>
        /// A failover cluster instance that can be monitored as one.  Azure DB doesn't have them, and Microsoft manages the cluster of a managed instance.
        /// is_current_owner and sys.dm_os_cluster_properties were added in SQL 2012.  A contained availability group is monitored as an instance of its own.
        /// It moves between instances when the AG fails over, which isn't a failover of a cluster instance.
        /// </summary>
        private bool IsFailoverClusterInstance => IsClustered && !IsAzureDB && !IsContainedAG && engineEdition != DatabaseEngineEdition.SqlManagedInstance && SQLVersion.Major >= 11;

        private bool CollectionTypeIsApplicable(CollectionType collectionType)
        {
            var collectionTypeString = EnumToString(collectionType);
            if (collectionType == CollectionType.DatabaseQueryStoreOptions && !IsQueryStoreSupported)
            {
                // Query store not supported on this instance
                return false;
            }
            else if (Data.Tables.Contains(collectionTypeString))
            {
                // Already collected
                return false;
            }
            else if (IsAzureDB && (!azureCollectionTypes.Contains(collectionType)))
            {
                // Collection Type doesn't apply to AzureDB
                return false;
            }
            else if (!IsAzureDB && azureOnlyCollectionTypes.Contains(collectionType))
            {
                // Collection Type doesn't apply to normal standalone instance
                return false;
            }
            else if (azureMasterOnlyCollectionTypes.Contains(collectionType) && !isAzureMasterDB)
            {
                // Collection type only applies to Azure master db
                return false;
            }
            else if (!IsHadrEnabled & (collectionType == CollectionType.AvailabilityGroups || collectionType == CollectionType.AvailabilityReplicas || collectionType == CollectionType.DatabasesHADR || collectionType == CollectionType.AGHealthEvents))
            {
                // Availability group collection and Hadr isn't enabled.
                return false;
            }
            else if (collectionType == CollectionType.FailoverClusterNodeEvents)
            {
                // Reads the event logs of the Windows cluster nodes - with the event log API, or WMI if that fails.  Not where the connection is set not to use WMI.
                return !noWMI && OperatingSystem.IsWindows() && platform == HostPlatform.Windows && IsFailoverClusterInstance;
            }
            else if (collectionType == CollectionType.RestartEvents)
            {
                // Reads the event logs of the server - with the event log API, or WMI if that fails.  Not where the connection is set not to use WMI.
                // Failover cluster instances have FailoverClusterNodeEvents.  A contained availability group moves between instances.
                return !noWMI && OperatingSystem.IsWindows() && platform == HostPlatform.Windows && !IsClustered && !IsContainedAG
                       && engineEdition != DatabaseEngineEdition.SqlManagedInstance && SQLVersion?.Major >= 10;
            }
            else if (collectionType == CollectionType.FailoverCluster)
            {
                return IsFailoverClusterInstance;
            }
            else if (collectionType == CollectionType.SchemaSnapshot)
            {
                //Schema snapshots are not handled via DBCollector
                return false;
            }
            else if (collectionType == CollectionType.ResourceGovernorConfiguration)
            {
                return IsResourceGovernorApplicable();
            }
            else if ((new[] { CollectionType.Backups, CollectionType.DatabaseMirroring, CollectionType.LogRestores, CollectionType.AvailabilityGroups, CollectionType.AvailabilityReplicas, CollectionType.DatabasesHADR, CollectionType.AGHealthEvents }).Contains(collectionType)
                        && engineEdition == DatabaseEngineEdition.SqlManagedInstance)
            {
                // Don't need to collect these types for Azure MI
                return false;
            }
            else if ((new[] { CollectionType.JobHistory, CollectionType.AgentJobs, CollectionType.Jobs, CollectionType.RunningJobs }).Contains(collectionType) && engineEdition == DatabaseEngineEdition.Express)
            {
                // SQL Agent not supported on express
                return false;
            }
            else if (collectionType == CollectionType.Drives && platform != HostPlatform.Windows) // drive collection not supported on linux
            {
                return false;
            }
            else if (collectionType == CollectionType.SlowQueries)
            {
                return Source.IsSlowQueryCollectionEnabled && (!(IsAzureDB && isAzureMasterDB)); // Threshold must be set.  Azure master DB is excluded
            }
            else if (collectionType == CollectionType.Deadlocks)
            {
                // Reads an XE session, so it needs extended events and a session name to read.  Azure DB is
                // included: the session there is database scoped and reads from a ring buffer, which the
                // collector handles.  The Azure master database is not - it has no user workload to deadlock
                // and cannot hold a database scoped session.
                //
                // An on-demand session name stands in for the configured one where the collection is switched
                // off, which is what lets the user run it once from the GUI - see OnDemandDeadlockXESessionName.
                return IsXESupported && !isAzureMasterDB &&
                       (Source.IsDeadlockCollectionEnabled || !string.IsNullOrWhiteSpace(OnDemandDeadlockXESessionName));
            }
            else if (collectionType == CollectionType.AGHealthEvents)
            {
                // Reads the AlwaysOn_health XE session.  HADR and Azure checks are above.
                return IsXESupported;
            }
            else if (collectionType == CollectionType.QueryStats)
            {
                // Reads the plan cache, so the cost scales with the size of that cache rather than with
                // anything we can filter on.  Off until a top N is configured, for the same reason the slow
                // query collection is off until a threshold is set.  The Azure master database has no user
                // workload to account for.  Not supported on SQL 2005 (the query uses DATETIME2 and query_hash,
                // both added in SQL 2008).
                return Source.IsQueryStatsCollectionEnabled && !isAzureMasterDB && SQLVersion.Major >= 10;
            }
            else if (collectionType == CollectionType.Instance)
            {
                return false; // Required & collected by default
            }
            else if (collectionType == CollectionType.TableSize && SQLVersion.Major <= 12 && !IsAzureDB
                && engineEdition != DatabaseEngineEdition.SqlManagedInstance)
            {
                return false; // Table size collection not supported on SQL 2014 and below
            }
            else if (collectionType == CollectionType.TableSize && !IsAzureDB
                && engineEdition != DatabaseEngineEdition.SqlManagedInstance
                && connectionDBCompatibilityLevel is int compatLevel && compatLevel < TableSizeMinCompatibilityLevel)
            {
                // 2016+ engine, but the connection database (initial catalog) is at a compatibility level below 130.
                // The collection query uses STRING_SPLIT, which requires compatibility level 130, so it would fail
                // with "Invalid object name 'STRING_SPLIT'".  Skip the collection and log a clear, actionable error
                // rather than letting the query fail cryptically every cycle.  See issue #1196.
                // Recorded as a failed run, so Collection Health shows the collection failing rather than leaving it out
                // as a collection that doesn't apply here - the error says what to change.
                var run = BeginRun(collectionTypeString);
                run.Failed = true;
                var (database, resolveDatabase) = GetConnectionDatabasePhrasing();
                LogDBError(collectionTypeString, $"Table size collection was skipped.  {database} is at compatibility level {compatLevel}.  Table size collection requires compatibility level {TableSizeMinCompatibilityLevel} (SQL Server 2016) or higher because it uses the STRING_SPLIT function.  To resolve, increase the compatibility level of {resolveDatabase}, or change the initial catalog of the source connection to a database with a supported compatibility level.");
                EndRun(run, null);
                return false;
            }
            else if (collectionType == CollectionType.ServerServices && SQLVersion.Major < 11)
            {
                return false;
            }
            else if (collectionType == CollectionType.ServiceBroker && SQLVersion.Major < 11)
            {
                // SQLServiceBroker.sql uses CONCAT, which needs SQL Server 2012. On 2008/R2 the per-database
                // batch fails and is caught, so the collection date would advance with no queue data.
                // += in the same script also fails the whole collection on SQL Server 2005.
                return false;
            }
            else if (collectionType == CollectionType.MemoryUsage)
            {
                // Memory clerks (sys.dm_os_memory_clerks) work on Azure SQL Database too.  Not the Azure master database, which has no user workload.
                return !isAzureMasterDB;
            }
            else if (collectionType == CollectionType.MissingIndexes)
            {
                // Instance wide DMVs - nothing to account for in the Azure master database.  SQL 2008 and later.
                return !isAzureMasterDB && SQLVersion.Major >= 10;
            }
            else if (collectionType == CollectionType.IndexDefinitions)
            {
                // Filtered indexes (filter_definition) are SQL 2008 and later.  No user indexes in the Azure master database.
                return !isAzureMasterDB && SQLVersion.Major >= 10;
            }
            else if (collectionType == CollectionType.IndexUsage)
            {
                // sys.dm_os_sys_info.sqlserver_start_time is SQL 2008 and later.  No user indexes in the Azure master database.
                return !isAzureMasterDB && SQLVersion.Major >= 10;
            }
            else if (collectionType == CollectionType.SpinlockStats && SQLVersion.Major < 10)
            {
                return false; // sys.dm_os_spinlock_stats was added in SQL 2008
            }
            else if (collectionType == CollectionType.InstanceMetadata && (IsAzureDB || IsRDS || noWMI))
            {
                return false;
            }
            else if (collectionType == CollectionType.TLSCertificate && (engineEdition == DatabaseEngineEdition.SqlManagedInstance || SQLVersion.Major < 10))
            {
                // Microsoft manages the certificate of a managed instance.  CONNECTIONPROPERTY was added in SQL 2008.
                return false;
            }
            else if (collectionType == CollectionType.SecurityConfig && SQLVersion.Major < 10)
            {
                // Not Azure DB (see above).  SQLSecurityConfig.sql reads sys.server_audits, which was added in SQL 2008.
                return false;
            }
            else if (collectionType == CollectionType.ElasticJobs)
            {
                // Azure only (see above).  The job database of an elastic job agent is an ordinary Azure SQL database
                // with the jobs schema, so the collection is on by default and runs where that schema can be read.
                return !isAzureMasterDB && IsElasticJobDatabase();
            }
            else if (collectionType == CollectionType.ScheduleInfo)
            {
                // Reported independently of the monitored instance (see ScheduleInfoReporter) - should
                // never reach the normal per-instance collection pipeline.
                return false;
            }
            if (collectionType == CollectionType.ResourceGovernorWorkloadGroups || collectionType == CollectionType.ResourceGovernorResourcePools)
            {
                return IsResourceGovernorApplicable() && IsResourceGovernorInUse();
            }
            else
            {
                return true;
            }
        }

        public async Task CollectAsync(CollectionType collectionType)
        {
            var collectionTypeString = EnumToString(collectionType);

            if (!CollectionTypeIsApplicable(collectionType))
            {
                return;
            }

            swatch.Reset();
            var run = BeginRun(collectionTypeString);
            // For collectors that open their own connections - slow queries, deadlocks - see SessionUsageMeasurement.ForRun
            using var runMeter = SessionUsageMeasurement.ForRun(run.Meter);
            try
            {
                await TryCollectAsync(async _ =>
                    {
                        StartCollection(collectionType.ToString());
                        await ExecuteCollectionAsync(collectionType);
                        StopCollection();
                    },
                    collectionTypeString,
                    run
                );
            }
            catch (Exception ex)
            {
                run.Failed = true;
                LogError(ex, collectionTypeString);
                StopCollection();
            }
            EndRun(run, swatch.Elapsed.TotalMilliseconds);
            // Text is shared between the two collections that need it, and fetched once per handle.  Query
            // stats keeps only the statements it stored, so a row in that grid has text to show; running
            // queries keeps everything it sampled.
            if (collectionType is CollectionType.RunningQueries or CollectionType.QueryStats)
            {
                await CollectStepAsync(collectionType, "Text", $"Error collecting text for {collectionTypeString}", () =>
                {
                    CollectText();
                    return Task.CompletedTask;
                });
            }
            if (collectionType == CollectionType.QueryStats)
            {
                await CollectStepAsync(collectionType, "Templates", "Error collecting query shape templates for QueryStats", () =>
                {
                    CollectQueryStatsTemplates();
                    return Task.CompletedTask;
                });
                await CollectStepAsync(collectionType, "Plans", "Error collecting plans for QueryStats", CollectQueryStatsPlansAsync);
            }
            if (collectionType == CollectionType.RunningQueries)
            {
                await CollectStepAsync(collectionType, "Plans", "Error collecting plans for Running Queries", CollectPlansAsync);
                // Opt in, so a source that hasn't turned it on doesn't log a duration for a step it never runs
                if (Source.LiveProfileCollectionEnabled)
                {
                    await CollectStepAsync(collectionType, "LiveProfiles", "Error collecting live query profiles for Running Queries", CollectLiveProfilesAsync);
                }
            }
        }

        /// <summary>
        /// One of the steps that follow a collection - fetching the text, templates or plans it needs - timed as a
        /// Collection Duration of its own, for the collection and step together: "QueryStats Plans", say.  Not part
        /// of the collection's own duration, which covers the collection and stops before these start, so that
        /// figure stays comparable with its history and a slow step shows up as itself.  Every step is timed, work
        /// or not, so the counters for a collection add up to the time it took.
        /// </summary>
        private async Task CollectStepAsync(CollectionType collectionType, string step, string errorMessage, Func<Task> collectStep)
        {
            var run = BeginRun(EnumToString(collectionType), step);
            using var runMeter = SessionUsageMeasurement.ForRun(run.Meter);
            var timer = Stopwatch.StartNew();
            try
            {
                await collectStep();
            }
            catch (Exception ex)
            {
                run.Failed = true;
                LogError(new Exception(errorMessage, ex), EnumToString(collectionType));
            }
            EndRun(run, timer.Elapsed.TotalMilliseconds);
        }

        private async Task CollectPlansAsync()
        {
            if (!Data.Tables.Contains("RunningQueries") || !Source.PlanCollectionEnabled) return;
            var plans = GetPlansToCollect();
            DataTable dt = null;
            if (plans.Count > 0)
            {
                dt = await Plan.GetPlansAsync(plans, ConnectionString, activeMeter);
                if (dt is { Rows.Count: > 0 })
                {
                    Data.Tables.Add(dt);
                }
            }
            LogInternalPerformanceCounter("DBADash", "Count of plans collected", "", dt?.Rows.Count ?? 0); // Count of plans actually collected - might be less than the list of plans we wanted to collect
        }

        ///<summary>
        ///The statements in RunningQueries whose plans meet the plan collection threshold - collected or not, as a plan collected before is cached rather than collected again.
        ///</summary>
        private List<Plan> GetPlansMeetingThreshold()
        {
            if (!Data.Tables.Contains("RunningQueries") || Source.RunningQueryPlanThreshold is not { } threshold) return [];
            var dt = Data.Tables["RunningQueries"];
            return (from r in dt!.AsEnumerable()
                    where r["plan_handle"] != DBNull.Value
                    && r["query_plan_hash"] != DBNull.Value
                    && r["statement_start_offset"] != DBNull.Value
                    && r["statement_end_offset"] != DBNull.Value
                    && ((byte[])r["query_plan_hash"]).Any(b => b != 0) // Not 0x00000000
                    group r by new Plan((byte[])r["plan_handle"], (byte[])r["query_plan_hash"], (int)r["statement_start_offset"], (int)r["statement_end_offset"]) into g
                    where g.Sum(r => Convert.ToInt64(r["cpu_time"])) >= threshold.CPUThreshold || g.Sum(r => Convert.ToInt64(r["granted_query_memory"])) >= threshold.MemoryGrantThreshold || g.Count() >= threshold.CountThreshold || g.Max(r => ((DateTime)r["SnapshotDateUTC"]).Subtract((DateTime)r["last_request_start_time_utc"])).TotalMilliseconds >= threshold.DurationThreshold
                    select g.Key).Distinct().ToList();
        }

        /// <summary>
        /// Keep the operator counters of the long running queries in this snapshot - see <see cref="LiveProfileCollector"/>.
        /// Only for statements whose plan meets the plan collection threshold as well as the live profile one: the
        /// counters are shown on the plan, so without it they are no use.  The highest CPU requests first, up to the
        /// limit per collection.
        /// </summary>
        private async Task CollectLiveProfilesAsync()
        {
            if (!Data.Tables.Contains("RunningQueries") || !Source.LiveProfileCollectionEnabled) return;
            var threshold = Source.RunningQueryLiveProfileThreshold;
            var planKeys = GetPlansMeetingThreshold().Select(p => p.Key).ToHashSet();
            if (planKeys.Count == 0) return;

            var requests = LiveProfileCollector.SelectRequests(Data.Tables["RunningQueries"], planKeys, threshold);

            var dt = await LiveProfileCollector.CollectAsync(requests, ConnectionString, activeMeter);
            if (dt.Rows.Count > 0)
            {
                Data.Tables.Add(dt);
            }
            LogInternalPerformanceCounter("DBADash", "Count of live query profiles requested", "", requests.Count); // Requests meeting both thresholds, up to the limit per collection
            LogInternalPerformanceCounter("DBADash", "Count of live query profiles collected", "", dt.Rows.Count); // Less where a request finished or moved on, or lightweight profiling is off
        }

        ///<summary>
        ///Get a list of plan handles from RunningQueries including statement start/end offsets as we want to capture plans at the statement level. Query plan hash is used to detect changes in the plan for caching purposes <br/>
        ///Capture a distinct list so we collect the plan for each statement once even if there are multiple instances of statements running with the same plan.<br/>
        ///Filter for plans matching the specified threshold to limit the plans captured to the ones that are likely to be of interest<br/>
        ///</summary>
        private List<Plan> GetPlansToCollect()
        {
            if (Data.Tables.Contains("RunningQueries"))
            {
                var plans = GetPlansMeetingThreshold();

                // Already have a distinct list by plan handle, hash and offsets.
                // Filter this list by plans not already collected and get a distinct list by handle and offsets (excluding the hash as this can cause duplicates in rare cases)
                var collectList = plans.Where(p => !cache.Contains(p.Key))
                    .GroupBy(p => Convert.ToBase64String(p.PlanHandle.Concat(BitConverter.GetBytes(p.StartOffset)).Concat(BitConverter.GetBytes(p.EndOffset)).ToArray()))
                    .Select(p => p.First())
                    .ToList();

                Log.Information("Plans {Count}, {ToCollect} to collect from {Instance}", plans.Count, collectList.Count, instanceName);

                LogInternalPerformanceCounter("DBADash", "Count of plans meeting threshold for collection", "", plans.Count); // Total number of plans that meet the threshold for collection
                LogInternalPerformanceCounter("DBADash", "Count of plans to collect", "", collectList.Count); // Total number of plans we want to collect (plans that meet the threshold that are not cached)
                LogInternalPerformanceCounter("DBADash", "Count of plans from cache", "", plans.Count - collectList.Count); // Plan count we didn't collect because they have been collected previously and we cached the handles/hashes.

                return collectList;
            }
            else
            {
                return new List<Plan>();
            }
        }

        ///<summary>
        ///Collect query text associated with captured running queries
        ///</summary>
        private void CollectText()
        {
            var handles = TextHandles();
            if (handles.Count == 0) return;
            var handlesSQL = GetTextFromHandlesSQL(handles);
            if (string.IsNullOrEmpty(handlesSQL)) return;
            using var cn = new SqlConnection(ConnectionString);
            using var da = new SqlDataAdapter(handlesSQL, cn);
            cn.Open();
            using var usage = Measure(cn);
            var dt = new DataTable("QueryText");
            da.Fill(dt);
            if (dt.Rows.Count > 0)
            {
                // Both collections that need text can run in the same batch, and the second call must add to
                // what the first fetched rather than adding a second table the import would never look at.
                // A handle is only ever requested once per run, so the merged table cannot hold duplicates -
                // which matters, because QueryText_Upd would fail on a primary key violation if it did.
                var existing = Data.Tables["QueryText"];
                if (existing == null)
                {
                    Data.Tables.Add(dt);
                }
                else
                {
                    existing.Merge(dt);
                }
            }
            LogInternalPerformanceCounter("DBADash", "Count of text collected", "", dt.Rows.Count); // Count of text collected from sql_handles
            if (Data.Tables.Contains("RunningQueries"))
            {
                LogInternalPerformanceCounter("DBADash", "Count of running queries", "", Data.Tables["RunningQueries"]!.Rows.Count); // Total number of running queries
            }
        }

        /// <summary>
        /// Make the templates of the ad hoc shapes this collection stored and has not yet sent one for: fetch each
        /// one's example batch, cut the statement out of it and take its literal values out - see
        /// <see cref="QueryTemplate"/>.  The template and the batch travel on the shape's own rows, and the
        /// repository keeps the first it is sent, so a shape costs a fetch a day rather than one per interval - see
        /// <see cref="QueryStatsTemplateLifetime"/>.
        ///
        /// <para>Not through <see cref="CollectText"/>: that would store the example's batch whether or not the
        /// repository already had a template, so every shape sent again - after a restart, or once its cache entry
        /// lapses - would leave behind a batch text that nothing refers to.  The repository stores the batch only
        /// when it takes the template.</para>
        /// </summary>
        private void CollectQueryStatsTemplates()
        {
            if (queryStats == null || queryStats.Shapes.Count == 0) return;

            // Heaviest first, as the processor ordered them, so a capped collection templates the shapes that matter
            var needed = queryStats.Shapes
                .Where(s => s.SqlHandle is { Length: > 0 } && !cache.Contains(QueryStatsTemplateCacheKey(s)))
                .Take(Source.QueryStatsTextHandlesPerCollection)
                .ToList();
            if (needed.Count == 0) return;

            var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var cn = new SqlConnection(ConnectionString))
            using (var cmd = new SqlCommand(GetBatchTextSQL(needed.Select(s => s.SqlHandle.ToHexString()).Distinct(StringComparer.OrdinalIgnoreCase)), cn))
            {
                cn.Open();
                using var usage = Measure(cn);
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    if (!rdr.IsDBNull(1)) texts[((byte[])rdr[0]).ToHexString()] = rdr.GetString(1);
                }
            }

            foreach (var shape in needed)
            {
                // Evicted since the read: the next interval the shape is kept tries again, most likely with another
                // variant as its example
                if (!texts.TryGetValue(shape.SqlHandle.ToHexString(), out var batch)) continue;
                var statementText = QueryTemplate.GetStatementText(batch, shape.StartOffset, shape.EndOffset);
                var template = QueryTemplate.Create(statementText, shape.QuotedIdentifier);
                if (string.IsNullOrWhiteSpace(template)) continue;

                // One row is enough: the repository takes a shape's template from whichever of its rows carries one
                var row = shape.Rows[0];
                row["StatementTemplate"] = template;
                row["ExampleBatchText"] = batch;
                queryStatsTemplatesCollected.Add(QueryStatsTemplateCacheKey(shape));
            }
            LogInternalPerformanceCounter("DBADash", "Count of query shape templates collected", "", queryStatsTemplatesCollected.Count);
        }

        private string QueryStatsTemplateCacheKey(ShapeExample shape) =>
            $"QueryStatsTemplate|{ConnectionID}|{shape.DatabaseName}|{shape.QueryHash.ToHexString()}";

        /// <summary>
        /// Fetch the plans of the plan shapes this collection stored and has not sent a plan for in the last day,
        /// heaviest first and capped per collection, and write each onto the row of the plan shape it is the plan
        /// for.  The repository keeps the first plan it is sent for each statement and plan shape - see
        /// dbo.QueryStats_Upd.
        ///
        /// <para>After the statistics rather than with them: the read stays a scan of the plan cache, and only the
        /// rows that survived the ranking are worth a plan.  Seconds after it, so the entries the processor chose
        /// are still cached.  The fetch is the one running queries use - see <see cref="Plan.GetPlansAsync"/> - but
        /// what has been sent is remembered by statement and plan shape rather than by cache entry, which for an ad
        /// hoc shape is a different variant almost every interval.</para>
        /// </summary>
        private async Task CollectQueryStatsPlansAsync()
        {
            if (queryStats == null || queryStats.Plans.Count == 0 || Source.QueryStatsPlansPerCollection <= 0) return;

            var threshold = (long)Source.QueryStatsPlanCPUThresholdMs * 1000; // worker time is in microseconds
            var needed = queryStats.Plans
                .Where(p => p.WorkerTime >= threshold)
                .Where(p => !cache.Contains(QueryStatsPlanCacheKey(p)) && !cache.Contains(QueryStatsPlanRetryKey(p)))
                .Take(Source.QueryStatsPlansPerCollection)
                .ToList();
            LogInternalPerformanceCounter("DBADash", "Count of query stats plans to collect", "", needed.Count);
            if (needed.Count == 0) return;

            var fetched = new Dictionary<string, DataRow>(StringComparer.Ordinal);
            // In batches: the fetch lists its entries in a VALUES clause, which takes at most 1000 rows
            foreach (var batch in needed.Chunk(500))
            {
                var plans = await Plan.GetPlansAsync(
                    batch.Select(p => new Plan(p.PlanHandle, p.PlanHash, p.StartOffset, p.EndOffset)).ToList(),
                    ConnectionString, activeMeter, analyse: true);
                foreach (DataRow r in plans.Rows)
                {
                    fetched[PlanEntryKey((byte[])r["plan_handle"], (int)r["statement_start_offset"], (int)r["statement_end_offset"])] = r;
                }
            }

            var retryPolicy = new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.Add(QueryStatsPlanRetryDelay) };
            foreach (var plan in needed)
            {
                // The hash is read from the plan itself, so a different one means the entry recompiled to another
                // shape since the read, and its plan belongs to some other row if to any
                if (fetched.TryGetValue(PlanEntryKey(plan.PlanHandle, plan.StartOffset, plan.EndOffset), out var row)
                    && row["query_plan_hash"] is byte[] hash && hash.AsSpan().SequenceEqual(plan.PlanHash)
                    && row["query_plan_compressed"] is byte[] compressed)
                {
                    plan.Row["query_plan_compressed"] = compressed;
                    plan.Row["PlanAnalysis"] = row["plan_analysis"];
                    queryStatsPlansCollected.Add(QueryStatsPlanCacheKey(plan));
                }
                else
                {
                    cache.Set(QueryStatsPlanRetryKey(plan), "", retryPolicy);
                }
            }
            LogInternalPerformanceCounter("DBADash", "Count of query stats plans collected", "", queryStatsPlansCollected.Count);
        }

        private string QueryStatsPlanCacheKey(PlanExample plan) =>
            $"QueryStatsPlan|{ConnectionID}|{plan.StatementKey}|{plan.PlanHash.ToHexString()}";

        private string QueryStatsPlanRetryKey(PlanExample plan) => "Retry|" + QueryStatsPlanCacheKey(plan);

        private static string PlanEntryKey(byte[] planHandle, int startOffset, int endOffset) =>
            $"{planHandle.ToHexString()}|{startOffset}|{endOffset}";

        /// <summary>
        /// The batch text for each of <paramref name="handles"/>, cached or not - unlike
        /// <see cref="GetTextFromHandlesSQL"/>, whose cache is of texts already sent to the repository.
        /// </summary>
        private string GetBatchTextSQL(IEnumerable<string> handles)
        {
            var sb = new StringBuilder();
            sb.Append(@"DECLARE @handles TABLE(sql_handle VARBINARY(64))
INSERT INTO @handles(sql_handle)");
            var cnt = 0;
            if (IsTableValuedConstructorsSupported)
            {
                sb.Append("\nVALUES");
            }
            foreach (var strHandle in handles)
            {
                if (IsTableValuedConstructorsSupported)
                {
                    if (cnt > 0) sb.Append(',');
                    sb.Append($"(0x{strHandle})");
                }
                else
                {
                    if (cnt > 0) sb.Append("\nUNION ALL");
                    sb.Append($"\nSELECT 0x{strHandle}");
                }
                cnt++;
            }
            sb.AppendLine("OPTION(RECOMPILE)"); // Plan caching is not beneficial.  RECOMPILE hint to avoid polluting the plan cache
            sb.AppendLine();
            sb.Append(@"SELECT H.sql_handle,
    txt.text
FROM @handles H
CROSS APPLY sys.dm_exec_sql_text(H.sql_handle) txt
OPTION(RECOMPILE)");
            return sb.ToString();
        }

        ///<summary>
        ///Once written to the destination, call this function to cache the plan handles and query plan hash. If the plan is cached it won't be collected in future.<br/>
        ///Note: We are just caching the plan handle and hash with the statement offsets.<br/>
        ///The query stats plan shapes this run sent a plan for are cached here too, by statement and plan shape.
        ///</summary>
        public void CacheCollectedPlans()
        {
            var queryStatsPlanPolicy = new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.Add(QueryStatsPlanLifetime) };
            foreach (var key in queryStatsPlansCollected)
            {
                cache.Set(key, "", queryStatsPlanPolicy);
            }
            if (!Data.Tables.Contains("QueryPlans")) return;
            var dt = Data.Tables["QueryPlans"];
            foreach (DataRow r in dt!.Rows)
            {
                if (r["query_plan_hash"] != DBNull.Value)
                {
                    var plan = new Plan((byte[])r["plan_handle"], (byte[])r["query_plan_hash"], (int)r["statement_start_offset"], (int)r["statement_end_offset"]);
                    cache.Add(plan.Key, "", policy);
                }
            }
        }

        ///<summary>
        ///Once written to the destination, call this function to move the deadlock read position forward. Until it is
        ///called the position stays where the previous run left it, so a run whose data never reached a destination is
        ///retried by re-reading the same events rather than stepping over them.<br/>
        ///Note: the repository dedups on DeadlockHash, so a re-read that turns out to be a duplicate costs only the
        ///read.  The ring buffer flush is deliberately not deferred this way - emptying the buffer is what frees it,
        ///and a flush held back until the write completed would drop whatever arrived in the meantime.  That path can
        ///lose a deadlock either way, which is why flushing it is opt in.
        ///</summary>
        public void CommitDeadlockCursor()
        {
            if (pendingDeadlockCursor == null) return;
            var (key, state) = pendingDeadlockCursor.Value;
            DeadlockCursorStore.Commit(key, state);
            pendingDeadlockCursor = null;
        }

        /// <summary>
        /// Once written to the destination, moves every read position this run holds forward - the deadlock cursor
        /// (see <see cref="CommitDeadlockCursor"/>) and the slow query one.  The slow query repository import only
        /// inserts events newer than those it holds, so a re-read after a failed write costs only the read.  The
        /// default ring buffer mode has no position: its buffer is emptied as it is read, as it always has been.
        /// The query stats baseline is not here: it moves before the write, because a delta can't be re-read
        /// harmlessly - see <see cref="QueryStatsBaselineStore"/>.
        /// </summary>
        /// <param name="includeAGHealthEvents">
        /// False when the data hasn't been durably written yet - see the S3 path in <see cref="Messaging.CollectionMessage"/>.
        /// The AlwaysOn_health position is then left where it was, so the next run reads those events again rather than
        /// losing them if the upload fails.  Cheap: the session is quiet, and the repository discards events it already holds.
        /// The failover cluster diagnostics log is treated the same way.
        /// </param>
        public void CommitReadPositions(bool includeAGHealthEvents = true)
        {
            CommitDeadlockCursor();
            if (!includeAGHealthEvents)
            {
                pendingAGHealthEventCursor = null;
            }
            else if (pendingAGHealthEventCursor != null)
            {
                var (agKey, agState) = pendingAGHealthEventCursor.Value;
                AGHealthEventCursorStore.Commit(agKey, agState);
                pendingAGHealthEventCursor = null;
            }
            if (includeAGHealthEvents && pendingFailoverClusterLog is { } clusterLog)
            {
                FailoverClusterLogCollector.MarkComplete(clusterLog.Key, clusterLog.StartTicks);
            }
            pendingFailoverClusterLog = null;
            if (includeAGHealthEvents)
            {
                foreach (var (node, startTicks, readAgain) in pendingFailoverClusterNodes)
                {
                    FailoverClusterNodeEventCollector.MarkComplete(ConnectionID, node, startTicks, readAgain);
                }
            }
            pendingFailoverClusterNodes = new();
            if (includeAGHealthEvents && pendingRestartEvents is { } restart)
            {
                RestartEventCollector.MarkComplete(ConnectionID, restart.Computer, restart.StartTicks, restart.ReadAgain);
            }
            pendingRestartEvents = null;
            if (pendingSlowQueryCursor == null) return;
            var (key, state) = pendingSlowQueryCursor.Value;
            SlowQueryCursorStore.Commit(key, state);
            pendingSlowQueryCursor = null;
        }

        /// <summary>
        /// True when this instance's system_health backfill has been scheduled by a Deadlocks run and has not yet run.
        /// The caller that sees it runs <see cref="CollectDeadlockBackfillAsync"/> on a collector of its own.
        /// </summary>
        public bool IsDeadlockBackfillPending => DeadlockCursorStore.IsBackfillPending(ConnectionID);

        private bool IsManagedInstance => engineEdition == DatabaseEngineEdition.SqlManagedInstance;

        /// <summary>
        /// Adds the deadlocks system_health holds from before the configured session started, for an instance whose
        /// backfill is pending.  Returns false, adding nothing, when there is nothing to write: the backfill no longer
        /// applies - configuration has changed since it was scheduled, and it is completed without a read - or the
        /// configured session isn't running, and it is left pending for a later run to schedule again.
        ///
        /// <para>A collection of its own rather than part of the Deadlocks run, so a read of the whole of
        /// system_health can wait in the low priority queue instead of holding a worker the scheduled collections
        /// need.  See <see cref="DeadlockCollector.BackfillAsync"/> for why the two can safely run at once.</para>
        ///
        /// <para>Once the result has been written, call <see cref="CompleteDeadlockBackfill"/>.</para>
        /// </summary>
        public async Task<bool> CollectDeadlockBackfillAsync(CancellationToken cancellationToken)
        {
            var backfillSessionName = IsXESupported ? Source.GetDeadlockBackfillSessionName(IsAzureDB) : null;
            if (backfillSessionName == null)
            {
                Log.Information("Deadlock backfill for {Instance} no longer applies; marking it complete", instanceName);
                CompleteDeadlockBackfill();
                return false;
            }

            var result = await DeadlockCollector.BackfillAsync(ConnectionString, backfillSessionName,
                Source.DeadlockXESessionName, IsAzureDB, DeadlockBackfillTimeLimitSeconds, cancellationToken,
                IsManagedInstance);
            if (result == null) return false;

            AddDT(result.Deadlocks);
            AddDT(result.Processes);
            AddDT(result.Resources);
            return true;
        }

        /// <summary>
        /// Records that the backfill has run, so it isn't scheduled again.  Called once its result has been written -
        /// or has failed to be, and gone to the failed message folder, since a second full read of system_health
        /// would be no more likely to get it there.
        /// </summary>
        public void CompleteDeadlockBackfill() => DeadlockCursorStore.CompleteBackfill(ConnectionID);

        ///<summary>
        ///Once written to the destination, call this function to cache the sql_handles for captured query text. If the handle is cached it won't be collected in future.<br/>
        ///Note: We capture text at the batch level and can use the statement offsets to get the statement text.<br/>
        ///The query shapes this run sent a template for are cached here too, so their example isn't fetched again.
        ///</summary>
        public void CacheCollectedText()
        {
            var templatePolicy = new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.Add(QueryStatsTemplateLifetime) };
            foreach (var key in queryStatsTemplatesCollected)
            {
                cache.Set(key, "", templatePolicy);
            }
            if (!Data.Tables.Contains("QueryText")) return;
            var dt = Data.Tables["QueryText"];
            foreach (DataRow r in dt!.Rows)
            {
                cache.Add(((byte[])r["sql_handle"]).ToHexString(), "", policy);
            }
        }

        ///<summary>
        ///Generate a SQL query to get the query text associated with the plan handles for running queries
        ///</summary>
        private string GetTextFromHandlesSQL(List<string> handles)
        {
            int cnt = 0;
            int cacheCount = 0;
            var sb = new StringBuilder();
            sb.Append(@"DECLARE @handles TABLE(sql_handle VARBINARY(64))
INSERT INTO @handles(sql_handle)");

            if (IsTableValuedConstructorsSupported)
            {
                sb.Append("\nVALUES");
            }

            foreach (string strHandle in handles)
            {
                // Requested, not yet collected: a handle asked for once in a run must not be asked for again
                // by the other collection later in the same run.  Checked here rather than where the handles
                // are gathered, because the running queries handles are gathered from their tables again on
                // every call, and a handle fetched twice is a duplicate key in the table type QueryText_Upd takes.
                if (!cache.Contains(strHandle) && textHandlesRequested.Add(strHandle))
                {
                    if (IsTableValuedConstructorsSupported)
                    {
                        if (cnt > 0) sb.Append(',');
                        sb.Append($"(0x{strHandle})");
                    }
                    else
                    {
                        if (cnt > 0) sb.Append("\nUNION ALL");
                        sb.Append($"\nSELECT 0x{strHandle}");
                    }
                    cnt++;
                }
                else
                {
                    cacheCount += 1;
                }
            }

            LogInternalPerformanceCounter("DBADash", "Distinct count of text (sql_handle)", "", handles.Count); // Total number of distinct sql_handles
            LogInternalPerformanceCounter("DBADash", "Count of text (sql_handle) to collect", "", cnt); // Count of sql_handles we need to collect
            LogInternalPerformanceCounter("DBADash", "Count of text (sql_handle) from cache", "", handles.Count - cnt); // Count of sql_handles we didn't need to collect because they were collected previously and we cached the sql_handle.

            if ((cnt + cacheCount) > 0)
            {
                Log.Information("QueryText: {Cached} from cache, {ToCollect} to collect from {Instance}", cacheCount, cnt, instanceName);
            }
            if (cnt == 0)
            {
                return string.Empty;
            }
            else
            {
                sb.AppendLine("OPTION(RECOMPILE)"); // Plan caching is not beneficial.  RECOMPILE hint to avoid polluting the plan cache
                sb.AppendLine();
                sb.AppendLine();
                sb.Append(@"SELECT H.sql_handle,
    txt.dbid,
    txt.objectid as object_id,
    txt.encrypted,
    txt.text
FROM @handles H
CROSS APPLY sys.dm_exec_sql_text(H.sql_handle) txt
OPTION(RECOMPILE)"); // Plan caching is not beneficial.  RECOMPILE hint to avoid polluting the plan cache
                return sb.ToString();
            }
        }

        ///<summary>
        ///Get a distinct list of sql_handle for the collections that need query text: RunningQueries,
        ///RunningQueriesCursors and QueryStats (whichever of them ran).  The handles are later used to capture
        ///query text.
        ///</summary>
        private List<string> TextHandles()
        {
            var handles = new List<string>();

            if (Data.Tables.Contains("RunningQueries"))
            {
                var runningQueriesHandles = from r in Data.Tables["RunningQueries"]!.AsEnumerable()
                                            where r["sql_handle"] != DBNull.Value
                                            select ((byte[])r["sql_handle"]).ToHexString();
                handles.AddRange(runningQueriesHandles);
            }

            if (Data.Tables.Contains("RunningQueriesCursors"))
            {
                var cursorsHandles = from r in Data.Tables["RunningQueriesCursors"]!.AsEnumerable()
                                     where r["sql_handle"] != DBNull.Value
                                     select ((byte[])r["sql_handle"]).ToHexString();
                handles.AddRange(cursorsHandles);
            }

            if (queryStats != null)
            {
                // Capped, and only counting the handles that would actually be fetched, so a first collection
                // on a busy instance does not pull hundreds of batch texts in one go.  What the cap leaves
                // behind is collected over the following intervals: the statements are still stored, they
                // just show their text a few minutes later.
                var queryStatsHandles = queryStats.TextHandles
                    .Select(h => h.ToHexString())
                    .Where(h => !cache.Contains(h) && !textHandlesRequested.Contains(h))
                    .Take(Source.QueryStatsTextHandlesPerCollection);
                handles.AddRange(queryStatsHandles);
            }

            return handles.Distinct().ToList();
        }

        private async Task ExecuteCollectionAsync(CollectionType collectionType)
        {
            var collectionTypeString = EnumToString(collectionType);
            // Add params where required
            SqlParameter[] param = null;
            if (collectionType == CollectionType.JobHistory)
            {
                param = new[] { new SqlParameter { DbType = DbType.Int32, Value = Job_instance_id, ParameterName = "instance_id" }, new SqlParameter { DbType = DbType.Int32, ParameterName = "run_date", Value = Convert.ToInt32(DateTime.Now.AddDays(-7).ToString("yyyyMMdd")) } };
                Log.Debug("JobHistory From {JobInstanceID} on {Source}", Job_instance_id, Source.SourceConnection.ConnectionForPrint);
            }
            else if (collectionType is CollectionType.AzureDBResourceStats or CollectionType.AzureDBElasticPoolResourceStats)
            {
                param = new[] { new SqlParameter("Date", DateTime.UtcNow.AddMinutes(-PerformanceCollectionPeriodMins)) };
            }
            else if (collectionType == CollectionType.CPU)
            {
                param = new[] { new SqlParameter("TOP", PerformanceCollectionPeriodMins) };
            }
            else if (collectionType == CollectionType.IdentityColumns)
            {
                param = new[] { new SqlParameter("IdentityCollectionThreshold", IdentityCollectionThreshold) };
            }
            else if (collectionType == CollectionType.IOStats)
            {
                param = new[] { new SqlParameter("IOCollectionLevel", Source.IOCollectionLevel) };
            }
            else if (collectionType == CollectionType.TableSize)
            {
                param = new[] { new SqlParameter("SizeThresholdMB", Source.TableSizeCollectionThresholdMB ?? TableSizeCollectionThresholdMBDefault),
                    new SqlParameter("TableSizeDatabases", SqlDbType.NVarChar,-1) { Value =  Source.TableSizeDatabases ?? TableSizeDatabasesDefault},
                    new SqlParameter("MaxTables", Source.TableSizeMaxTableThreshold ?? TableSizeMaxTableThresholdDefault ),
                    new SqlParameter("MaxDatabases", Source.TableSizeMaxDatabaseThreshold ?? TableSizeMaxDatabaseThreshold)
                };
            }
            else if (collectionType == CollectionType.FailedLogins)
            {
                param = new[] { new SqlParameter("FailedLoginsBackfillMinutes", FailedLoginsBackfillMinutes) };
            }

            if (collectionType == CollectionType.Drives)
            {
                await CollectDrivesAsync();
            }
            else if (collectionType == CollectionType.ServerExtraProperties)
            {
                await CollectServerExtraPropertiesAsync();
            }
            else if (collectionType == CollectionType.Drivers)
            {
                CollectDriversWMI();
            }
            else if (collectionType == CollectionType.PerfmonCounters)
            {
                await CollectPerfmonCountersWMIAsync();
            }
            else if (collectionType == CollectionType.SlowQueries)
            {
                try
                {
                    await CollectSlowQueriesAsync();
                }
                catch (SqlException ex) when (ex.Message.StartsWith("Unable to create/alter extended events session: RDS for SQL Server supports extended events"))
                {
                    // RDS instances only support extended events for Standard and Enterprise editions.  If we encounter an error because it's not supported, log the error and continue
                    // Set IsExtendedEventsNotSupportedException which is used to disable the collection for future schedules
                    Log.Warning("Slow query capture relies on extended events which is not supported for {Instance}: {Error}", instanceName, ex.Message);
                    LogDBError(collectionTypeString, "Slow query capture relies on extended events which is not supported for this instance", "Collect[Warning]");
                    IsExtendedEventsNotSupportedException = true;
                }
            }
            else if (collectionType == CollectionType.Deadlocks)
            {
                await CollectDeadlocksAsync();
            }
            else if (collectionType == CollectionType.AGHealthEvents)
            {
                await CollectAGHealthEventsAsync();
            }
            else if (collectionType == CollectionType.PerformanceCounters)
            {
                await CollectPerformanceCountersAsync();
            }
            else if (collectionType == CollectionType.Jobs)
            {
                // Reset each attempt so the flag reflects only this run's outcome - guards against a stale
                // "skipped" leaking into a later run (or reused collector) and masking a real failure as a
                // heartbeat.  Only the "not modified" branch below sets it true.
                JobsSkippedNoChange = false;
                var currentJobModified = await GetJobLastModifiedAsync();
                if (currentJobModified > JobLastModified)
                {
                    var ss = new AgentJobs(Source.SourceConnection, new SchemaSnapshotDBOptions());
                    try
                    {
                        //ss.SnapshotJobs(ref Data);
                        await ss.CollectJobsAsync(Data, Source.ScriptAgentJobs, IsRDS);
                        JobLastModified = currentJobModified;
                    }
                    catch (Microsoft.SqlServer.Management.Smo.UnsupportedFeatureException ex)
                    {
                        Log.Warning("SnapshotJobs not supported: {Error}. From {Source}", ex.Message, Source.SourceConnection.ConnectionForPrint);
                    }
                    catch (AggregateException ex) // thrown if any issues scripting jobs
                    {
                        LogDBError(collectionTypeString, ex.ToString());
                    }
                }
                else
                {
                    JobsSkippedNoChange = true;
                    Log.Information("Skipping jobs collection for {Instance}.  Not Modified since {JobLastModified}.", instanceName, JobLastModified);
                }
            }
            else if (collectionType == CollectionType.ResourceGovernorConfiguration)
            {
                CollectResourceGovernor();
            }
            else if (collectionType == CollectionType.RunningQueries)
            {
                await CollectRunningQueriesAsync();
            }
            else if (collectionType == CollectionType.QueryStats)
            {
                await CollectQueryStatsAsync();
            }
            else if (collectionType == CollectionType.ServiceBroker)
            {
                await CollectServiceBrokerAsync();
            }
            else if (collectionType == CollectionType.FailoverCluster)
            {
                await CollectFailoverClusterAsync();
            }
            else if (collectionType == CollectionType.FailoverClusterNodeEvents)
            {
                await CollectFailoverClusterNodeEventsAsync();
            }
            else if (collectionType == CollectionType.RestartEvents)
            {
                await CollectRestartEventsAsync();
            }
            else if (collectionType == CollectionType.SecurityConfig)
            {
                await CollectSecurityConfigAsync();
            }
            else if (collectionType == CollectionType.MissingIndexes)
            {
                await CollectMissingIndexesAsync();
            }
            else if (collectionType == CollectionType.IndexDefinitions)
            {
                await CollectIndexDefinitionsAsync();
            }
            else if (collectionType == CollectionType.IndexUsage)
            {
                await CollectIndexUsageAsync();
            }
            else if (collectionType == CollectionType.ElasticJobs)
            {
                await CollectElasticJobsAsync();
            }
            else if (collectionType == CollectionType.RunningJobs)
            {
                await CollectRunningJobsAsync();
            }
            else if (collectionType == CollectionType.InstanceMetadata)
            {
                await CollectInstanceMetadataAsync();
            }
            else if (collectionType == CollectionType.TLSCertificate)
            {
                Data.Tables.Add(await TLSCertificateCollector.CollectAsync(ConnectionString, collectionType.GetCommandTimeout(), activeMeter));
            }
            else
            {
                await AddDataTableAsync(collectionTypeString, SqlStrings.GetSqlString(collectionType), collectionType.GetCommandTimeout(), param);
            }
        }

        private static DataTable GetRunningJobsSchema()
        {
            var dtRunningJobs = new DataTable("RunningJobs");
            dtRunningJobs.Columns.Add("job_id", typeof(Guid));
            dtRunningJobs.Columns.Add("run_requested_date_utc", typeof(DateTime));
            dtRunningJobs.Columns.Add("run_requested_source", typeof(string));
            dtRunningJobs.Columns.Add("queued_date_utc", typeof(DateTime));
            dtRunningJobs.Columns.Add("start_execution_date_utc", typeof(DateTime));
            dtRunningJobs.Columns.Add("last_executed_step_id", typeof(int));
            dtRunningJobs.Columns.Add("last_executed_step_date_utc", typeof(DateTime));
            dtRunningJobs.Columns.Add("SnapshotDate", typeof(DateTime));

            dtRunningJobs.Columns.Add("current_execution_step_id", typeof(int));
            dtRunningJobs.Columns.Add("current_execution_step_name", typeof(string));
            dtRunningJobs.Columns.Add("current_retry_attempt", typeof(int));
            dtRunningJobs.Columns.Add("current_execution_status", typeof(int));
            return dtRunningJobs;
        }

        private async Task CollectRunningJobsRDSAsync() //Permissions Issue with msdb.dbo.syssessions prevents usual collection.  Get the data we can from sp_help_job
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand("msdb.dbo.sp_help_job", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@execution_status", 0);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            await using var rdr = await cmd.ExecuteReaderAsync();
            var dtRunningJobs = GetRunningJobsSchema();
            var snapshotDate = DateTime.UtcNow;
            while (rdr.Read())
            {
                var row = dtRunningJobs.NewRow();
                row["job_id"] = rdr["job_id"];
                var step = rdr["current_execution_step"] as string;
                ParseJobStep(step, out int stepId, out string stepName);
                row["current_execution_step_id"] = stepId;
                row["current_execution_step_name"] = stepName;
                row["current_retry_attempt"] = rdr["current_retry_attempt"];
                row["current_execution_status"] = rdr["current_execution_status"];
                row["SnapshotDate"] = snapshotDate;
                dtRunningJobs.Rows.Add(row);
            }
            Data.Tables.Add(dtRunningJobs);
        }

        private async Task CollectRunningJobsAsync()
        {
            if (IsRDS)
            {
                await CollectRunningJobsRDSAsync();
                return;
            }

            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SqlStrings.RunningJobs, cn);
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            await using var rdr = await cmd.ExecuteReaderAsync();
            var dtRunningJobs = GetRunningJobsSchema();
            dtRunningJobs.Load(rdr);

            var spHelpJobInfo = new Dictionary<Guid, (int ExecutionStepID, string ExecutionStep, int RetryAttempts, int ExecutionStatus)>();

            while (rdr.Read())
            {
                var step = rdr["current_execution_step"] as string;
                var jobId = (Guid)rdr["job_id"];
                var retry = (int)rdr["current_retry_attempt"];
                var status = (int)rdr["current_execution_status"];

                ParseJobStep(step, out int stepId, out string stepName);
                spHelpJobInfo[jobId] = (stepId, stepName, retry, status);
            }

            foreach (DataRow row in dtRunningJobs.Rows)
            {
                var jobId = (Guid)row["job_id"];
                if (!spHelpJobInfo.TryGetValue(jobId, out var info)) continue;
                row["current_execution_step_id"] = info.ExecutionStepID;
                row["current_execution_step_name"] = info.ExecutionStep;
                row["current_retry_attempt"] = info.RetryAttempts;
                row["current_execution_status"] = info.ExecutionStatus;
            }
            Data.Tables.Add(dtRunningJobs);
        }

        private static bool ParseJobStep(string jobStepAndId, out int stepId, out string stepName)
        {
            stepId = -1;
            stepName = jobStepAndId;

            // Using regular expression to extract ID and name
            var pattern = @"(\d+) \(([^)]+)\)";
            var match = Regex.Match(jobStepAndId, pattern);

            if (!match.Success) return false;
            if (match.Groups.Count != 3) return false;
            if (!int.TryParse(match.Groups[1].Value, out stepId)) return false;
            stepName = match.Groups[2].Value;
            return true;
        }

        private async Task CollectRunningQueriesAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SqlStrings.RunningQueries, cn) { CommandTimeout = CollectionType.RunningQueries.GetCommandTimeout() };
            using var da = new SqlDataAdapter(cmd);
            cmd.Parameters.AddWithValue("CollectSessionWaits", Source.CollectSessionWaits);
            cmd.Parameters.AddWithValue("CollectTranBeginTime", Source.CollectTranBeginTime);
            cmd.Parameters.AddWithValue("CollectTempDB", Source.CollectTempDB);
            cmd.Parameters.AddWithValue("CollectTaskWaits", Source.CollectTaskWaits);
            cmd.Parameters.AddWithValue("CollectCursors", Source.CollectCursors);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            var dtRunningQueries = ds.Tables[0];
            dtRunningQueries.TableName = "RunningQueries";
            ds.Tables.Remove(dtRunningQueries);
            Data.Tables.Add(dtRunningQueries);
            while (ds.Tables.Count > 0)
            {
                var dt = ds.Tables[0];
                if (dt.Columns.Contains("waiting_tasks_count"))
                {
                    dt.TableName = "SessionWaits";
                }
                else if (dt.Columns.Contains("fetch_status"))
                {
                    dt.TableName = "RunningQueriesCursors";
                }
                ds.Tables.Remove(dt);
                Data.Tables.Add(dt);
            }
        }

        private void CollectResourceGovernor()
        {
            var ss = new SchemaSnapshotDB(Source.SourceConnection);
            var dtRG = ss.ResourceGovernorConfiguration();
            Data.Tables.Add(dtRG);
        }

        /// <summary>
        /// The interval assumed when there is no previous collection to measure from - a first run, or one
        /// following a lost baseline.  Kept short deliberately: nothing compiled before the window can be
        /// attributed anyway, so a longer one would return rows that could only be counted as unattributed
        /// while making the read more expensive.
        /// </summary>
        private static readonly TimeSpan QueryStatsDefaultInterval = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The longest normal gap between this connection's query stats collections, from the schedule it runs
        /// on - see <see cref="CollectionConfig.GetMaxScheduleInterval"/>.  Sets the floor under the lookback, so
        /// a slower schedule isn't taken for an outage.  Null where the schedule isn't known.
        /// </summary>
        public TimeSpan? QueryStatsScheduleInterval { get; set; }

        /// <summary>
        /// Read the plan cache, diff it against the baseline, and move the baseline on.  Unlike most
        /// collections what is sent is not what the source returned: see <see cref="QueryStatsProcessor"/> for
        /// why the diff has to happen here rather than in the repository, and why ranking happens after it
        /// rather than in the source query.
        /// </summary>
        private async Task CollectQueryStatsAsync()
        {
            // Held until the baseline has moved on, so a second collection for this connection - a triggered
            // one landing on the scheduled one - diffs against this one's result rather than reporting the
            // same interval again.
            using var baselineLock = await QueryStatsBaselineStore.LockAsync(ConnectionID);

            var maxEntries = Source.QueryStatsBaselineMaxEntries;
            var baseline = QueryStatsBaselineStore.Get(ConnectionID, maxEntries);
            var snapshotDate = DateTime.UtcNow;

            // A gap longer than the cap - a service stopped for hours or days - makes the baseline worse
            // than useless.  See Baseline.DiscardIfStale.  The run then behaves as a first collection: a
            // short window, whatever compiled inside it attributed, and the rest counted as unattributed.
            var gap = baseline.LastCollectionUtc == null
                ? TimeSpan.Zero
                : snapshotDate.Subtract(baseline.LastCollectionUtc.Value);
            var maxLookback = Baseline.GetMaxLookback(TimeSpan.FromMinutes(Source.QueryStatsMaxLookbackMinutes),
                QueryStatsScheduleInterval);
            if (baseline.DiscardIfStale(snapshotDate, maxLookback))
            {
                Log.Information(
                    "Query stats baseline for {Instance} discarded: the previous collection was {Gap} ago, over the {Max} lookback.  This interval reports what compiled inside it and counts the rest as unattributed.",
                    instanceName, gap, maxLookback);
            }

            var periodStart = baseline.LastCollectionUtc ?? snapshotDate.Subtract(QueryStatsDefaultInterval);

            // The previous read is the only available predictor of what this one will cost, and a plan cache
            // big enough to make it expensive is a property of the instance rather than a blip.  Skipping an
            // interval and clearing the recorded duration backs the collection off to every other interval
            // for as long as the problem lasts, rather than disabling it silently or hammering the instance.
            if (Source.QueryStatsMaxReadDurationMs > 0 && baseline.LastReadDurationMs > Source.QueryStatsMaxReadDurationMs)
            {
                Log.Warning(
                    "Skipping query stats collection for {Instance}. The previous read of sys.dm_exec_query_stats took {DurationMs}ms, over the {MaxDurationMs}ms limit.",
                    instanceName, baseline.LastReadDurationMs, Source.QueryStatsMaxReadDurationMs);
                var periodTime = (long)snapshotDate.Subtract(periodStart).TotalMilliseconds * 1000;
                Data.Tables.Add(QueryStatsProcessor.GetSkippedCollection(snapshotDate, periodTime, baseline.LastReadDurationMs));
                baseline.LastReadDurationMs = 0;
                return;
            }

            QueryStatsResult result;
            await using (var cn = new SqlConnection(ConnectionString))
            {
                await using var cmd = new SqlCommand(SqlStrings.QueryStats, cn)
                { CommandTimeout = CollectionType.QueryStats.GetCommandTimeout() };
                cmd.Parameters.AddWithValue("LastExecutionTimeFromUTC", periodStart);
                await cn.OpenAsync();
                await using var usage = await MeasureAsync(cn);
                var readStarted = Stopwatch.GetTimestamp();
                await using var rdr = await cmd.ExecuteReaderAsync();
                // Diffed as the rows arrive rather than loaded into a table first - see QueryStatsProcessor.Process
                result = QueryStatsProcessor.Process(rdr, baseline, Source.GetQueryStatsLimits(),
                    QueryStatsDefaultInterval, readStarted);
            }

            // Before the data is written, not after: a write that fails part way must cost this interval, not
            // have the next delta cover it again.  See QueryStatsBaselineStore.
            QueryStatsBaselineStore.Apply(ConnectionID, baseline, result);
            queryStats = result;

            // What the baseline holds and dropped once this collection is applied, which the processor can't know
            // when it writes the row - Apply makes the room for this collection's rows.
            var collectionRow = result.Collection.Rows[0];
            collectionRow["BaselineCount"] = baseline.Count;
            collectionRow["BaselineEvictions"] = baseline.Evictions;

            // Added even with no rows.  An interval where nothing ran still happened, and the import updates
            // the collection date from the table's presence rather than its contents, so dropping it here
            // would make a quiet instance look like a stale collection.  The DataSet is serialised with its
            // schema, so an empty table survives the file and S3 transports too.
            Data.Tables.Add(result.QueryStats);
            Data.Tables.Add(result.Collection);

            LogInternalPerformanceCounter("DBADash", "Query stats rows read", "", result.RowsRead);
            LogInternalPerformanceCounter("DBADash", "Query stats rows stored", "", result.QueryStats.Rows.Count);
            LogInternalPerformanceCounter("DBADash", "Query stats baseline size", "", baseline.Count);
            LogInternalPerformanceCounter("DBADash", "Query stats read duration (ms)", "", result.ReadDurationMs);

            Log.Debug("Query stats for {Instance}: {Read} rows read in {DurationMs}ms, {Stored} stored.",
                instanceName, result.RowsRead, result.ReadDurationMs, result.QueryStats.Rows.Count);
        }

        private static string PerformanceCountersSQL(string productVersion)
        {
            var xml = PerformanceCounters.PerformanceCountersXML;
            if (xml.Length <= 0) return string.Empty;
            var sql = SqlStrings.PerformanceCounters;
            if (productVersion.StartsWith("8") || productVersion.StartsWith("9"))
            {
                sql = sql.Replace("SYSUTCDATETIME()", "GETUTCDATE()").Replace("DATETIME2", "DATETIME");
            }
            return sql;
        }

        private static async Task<DataSet> GetPerformanceCountersAsync(string connectionString, string productVersion, string countersXML, CollectionRunMeter meter = null)
        {
            var sql = PerformanceCountersSQL(productVersion);
            if (sql == string.Empty) return null;
            await using var cn = new SqlConnection(connectionString);
            using var da = new SqlDataAdapter(SetArithAbortOn + sql, cn);
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, meter);
            var ds = new DataSet();
            SqlParameter pCountersXML = new("CountersXML", countersXML)
            {
                SqlDbType = SqlDbType.Xml
            };
            da.SelectCommand.CommandTimeout = CollectionType.PerformanceCounters.GetCommandTimeout();
            da.SelectCommand.Parameters.Add(pCountersXML);
            da.Fill(ds);
            return ds;
        }

        private static void MergeCustomPerformanceCounters(DataTable dt, DataTable userDT)
        {
            if (dt.Columns.Count == userDT.Columns.Count)
            {
                for (var i = 0; i < (dt.Columns.Count - 1); i++)
                {
                    if (dt.Columns[i].ColumnName != userDT.Columns[i].ColumnName)
                    {
                        throw new Exception(
                            $"Invalid schema for custom metrics.  Expected column '{dt.Columns[i].ColumnName}' in position {i + 1} instead of '{userDT.Columns[i].ColumnName}'");
                    }
                    if (dt.Columns[i].DataType != userDT.Columns[i].DataType)
                    {
                        throw new Exception(
                            $"Invalid schema for custom metrics.  Column {dt.Columns[i].ColumnName} expected data type is {dt.Columns[i].DataType.Name} instead of {userDT.Columns[i].DataType.Name}");
                    }
                }
                dt.Merge(userDT);
            }
            else
            {
                throw new Exception($"Invalid schema for custom metrics. Expected {dt.Columns.Count} columns instead of {userDT.Columns.Count}.");
            }
        }

        public async Task CollectPerformanceCountersAsync()
        {
            try
            {
                var dt = await GetPerformanceCountersDataTableAsync(ConnectionString, productVersion, PerformanceCounters.PerformanceCountersXML, activeMeter);
                if (dt == null) return;
                Data.Tables.Add(dt);
            }
            catch (Exception ex)
            {
                LogError(ex, "PerformanceCounters");
            }
        }

        public static async Task<DataTable> GetPerformanceCountersDataTableAsync(string connectionString, string productVersion, string countersXML, CollectionRunMeter meter = null)
        {
            var ds = await GetPerformanceCountersAsync(connectionString, productVersion, countersXML, meter);
            if (ds == null) return null;
            var dt = ds.Tables[0];
            if (ds.Tables.Count == 2)
            {
                var userDT = ds.Tables[1];
                MergeCustomPerformanceCounters(dt, userDT);
            }
            ds.Tables.Remove(dt);
            dt.TableName = "PerformanceCounters";
            return dt;
        }

        /// <summary>
        /// Reads availability group events from AlwaysOn_health - see <see cref="AGHealthEventCollector"/>.
        ///
        /// <para>An instance with no availability groups, or where AlwaysOn_health isn't running, is skipped until
        /// <see cref="AGHealthEventCollector.RecheckInterval"/> has passed, so it costs nothing between checks.  The
        /// table goes over either way - it is empty when there is nothing to collect - so the collection date advances and
        /// the collection isn't reported as overdue.</para>
        /// </summary>
        private async Task CollectAGHealthEventsAsync()
        {
            if (!ForceAGHealthEventsCheck && AGHealthEventCollector.IsSkipped(ConnectionID))
            {
                AddDT(AGHealthEventCollector.CreateTable());
                return;
            }

            var state = AGHealthEventCursorStore.GetPending(ConnectionID);
            var result = await AGHealthEventCollector.CollectAsync(ConnectionString, state, CancellationToken.None);
            var statusChanged = AGHealthEventCollector.RecordStatus(ConnectionID, result.Status);

            switch (result.Status)
            {
                case AGHealthEventCollector.CollectionStatus.Collected:
                    // Held rather than saved: the position moves once these events have reached a destination.
                    pendingAGHealthEventCursor = (ConnectionID, state);
                    break;
                case AGHealthEventCollector.CollectionStatus.NoAvailabilityGroups when statusChanged:
                    Log.Information("No availability groups on {Instance}.  AGHealthEvents collection will be checked again in {Interval}",
                        instanceName, AGHealthEventCollector.RecheckInterval);
                    break;
                case AGHealthEventCollector.CollectionStatus.SessionUnavailable when statusChanged:
                    LogDBError(CollectionType.AGHealthEvents.ToString(),
                        $"The {AGHealthEventCollector.SessionName} extended events session is not running or has no event_file target.  Failover times will be estimated from AvailabilityReplicas snapshots.  Start the session to capture exact failover times and reasons.  The session will be checked again every {AGHealthEventCollector.RecheckInterval.TotalMinutes:N0} minutes.",
                        "Collect[Warning]");
                    break;
            }

            AddDT(result.Events);
            if (result.Events.Rows.Count > 0)
            {
                Log.Debug("Collected {Count} AlwaysOn_health event(s) on {Instance}", result.Events.Rows.Count, instanceName);
            }
        }

        /// <summary>
        /// Service Broker queues, transmission queue, conversations, endpoint and counters.  One query returning a
        /// result set for each - see <see cref="ServiceBrokerTables"/> for the table names, which DBImporter keys off.
        /// </summary>
        private async Task CollectServiceBrokerAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SetArithAbortOn + SqlStrings.ServiceBroker, cn) { CommandTimeout = CollectionType.ServiceBroker.GetCommandTimeout() };
            cmd.Parameters.AddWithValue("MaxDatabases", ServiceBrokerMaxDatabases);
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != ServiceBrokerTables.TableNames.Length)
            {
                throw new Exception($"Service Broker collection returned {ds.Tables.Count} result sets.  Expected {ServiceBrokerTables.TableNames.Length}.");
            }

            for (var i = 0; i < ServiceBrokerTables.TableNames.Length; i++)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = ServiceBrokerTables.TableNames[i];
                AddDT(dt);
            }
        }

        /// <summary>
        /// The node a failover cluster instance is running on, its cluster properties, the cluster nodes and shared disks.  One query returning a
        /// result set for each - see <see cref="FailoverClusterTables"/> for the table names, which DBImporter keys off.
        /// </summary>
        private async Task CollectFailoverClusterAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SetArithAbortOn + SqlStrings.FailoverCluster, cn) { CommandTimeout = CollectionType.FailoverCluster.GetCommandTimeout() };
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != FailoverClusterTables.TableNames.Length)
            {
                throw new Exception($"Failover cluster collection returned {ds.Tables.Count} result sets.  Expected {FailoverClusterTables.TableNames.Length}.");
            }

            var cluster = ds.Tables[0].Rows[0];
            var startTicks = Convert.ToInt64(cluster["sqlserver_start_time_ms_ticks"]);
            var startTime = (DateTime)cluster["sqlserver_start_time_utc"];
            foreach (var tableName in FailoverClusterTables.TableNames)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = tableName;
                AddDT(dt);
            }
            await CollectFailoverClusterLogAsync(startTicks, startTime);
        }

        /// <summary>
        /// Why the instance last stopped, from the cluster's diagnostics log - see <see cref="FailoverClusterLogCollector"/>.  Only read after SQL Server
        /// has started, and once when this service does.  A failure to read it is logged, but doesn't fail the rest of the collection.
        /// </summary>
        private async Task CollectFailoverClusterLogAsync(long startTicks, DateTime startTime)
        {
            if (!FailoverClusterLogCollector.IsReadRequired(ConnectionID, startTicks)) return;
            var isComplete = DateTime.UtcNow - startTime > FailoverClusterLogCollector.SettleTime;
            try
            {
                var events = await FailoverClusterLogCollector.CollectAsync(ConnectionString, startTime, Math.Max(CollectionType.FailoverCluster.GetCommandTimeout(), 120), CancellationToken.None);
                if (events.Rows.Count > 0) AddDT(events);
                if (isComplete) pendingFailoverClusterLog = (ConnectionID, startTicks);
            }
            catch (Exception ex)
            {
                // Not LogError: the rest of the collection worked, so it shouldn't be reported as failed
                Log.Warning(ex, "Error reading the failover cluster diagnostics log on {Instance}", instanceName);
                LogDBError(CollectionType.FailoverCluster.ToString(), "Error reading the failover cluster diagnostics log, which has the reason for a failover or restart: " + ex, "Collect[Warning]");
                if (isComplete) FailoverClusterLogCollector.MarkComplete(ConnectionID, startTicks); // Not every minute until the next restart
            }
        }

        /// <summary>
        /// Network, quorum and server failures and role moves around the last start, from the event logs of each cluster node - see <see cref="FailoverClusterNodeEventCollector"/>.
        /// The table is added either way, so that the collection isn't reported as overdue.
        /// </summary>
        private async Task CollectFailoverClusterNodeEventsAsync()
        {
            var result = await FailoverClusterNodeEventCollector.CollectAsync(ConnectionString, ConnectionID, CollectionType.FailoverClusterNodeEvents.GetCommandTimeout(), CancellationToken.None);
            AddDT(result.Events);
            pendingFailoverClusterNodes = result.Completed;
            foreach (var (node, error) in result.Errors)
            {
                Log.Warning(error, "Error reading the System log of cluster node {Node} for {Instance}", node, instanceName);
                LogDBError(CollectionType.FailoverClusterNodeEvents.ToString(), $"Error reading the System log of cluster node {node}.  The cause of a failover might not be available.  The service account needs to be able to read the event logs of each node of the cluster (e.g. Event Log Readers), as Event Viewer does: {error}", "Collect[Warning]");
            }
            foreach (var (node, reason) in result.ReadWithWMI)
            {
                Log.Information("The event log of cluster node {Node} for {Instance} was read over WMI, as the event log API couldn't connect: {Reason}", node, instanceName, reason.Message);
            }
        }

        /// <summary>
        /// Why SQL Server last restarted, from the event logs of its server - see <see cref="RestartEventCollector"/>.
        /// The table is added either way, so that the collection isn't reported as overdue.
        /// </summary>
        private async Task CollectRestartEventsAsync()
        {
            var result = await RestartEventCollector.CollectAsync(ConnectionString, ConnectionID, computerName, CollectionType.RestartEvents.GetCommandTimeout(), CancellationToken.None);
            AddDT(result.Events);
            pendingRestartEvents = result.Completed;
            if (result.WmiReason != null)
            {
                Log.Information("The event logs of {Computer} for {Instance} were read over WMI, as the event log API couldn't connect: {Reason}", computerName, instanceName, result.WmiReason.Message);
            }
            if (result.Error == null) return;
            Log.Warning(result.Error, "Error reading the event logs of {Computer} for {Instance}", computerName, instanceName);
            // Once for each restart, as it's retried
            if (result.IsFirstError)
            {
                LogDBError(CollectionType.RestartEvents.ToString(), $"Error reading the event logs of {computerName}, which have the cause of the last restart.  It will be retried for a day.  The service account needs to be able to read the System and Application event logs (e.g. Event Log Readers), or use WMI: {result.Error}", "Collect[Warning]");
            }
        }

        /// <summary>
        /// Security settings the other collections don't cover, for the security health check: registry settings, SQL login password
        /// options, keys & certificates, server audits, linked server logins and endpoints.  One query returning a result set for each -
        /// see <see cref="SecurityConfigTables"/> for the table names, which DBImporter keys off.
        /// </summary>
        private async Task CollectSecurityConfigAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SetArithAbortOn + SqlStrings.SecurityConfig, cn) { CommandTimeout = CollectionType.SecurityConfig.GetCommandTimeout() };
            var today = DateTime.Today;
            cmd.Parameters.Add(new SqlParameter("WeakPasswords", SqlDbType.Xml) { Value = WeakPasswords.ToXml(WeakPasswords.Load(today), WeakPasswords.Suffixes(today.Year)) });
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != SecurityConfigTables.TableNames.Length)
            {
                throw new Exception($"Security configuration collection returned {ds.Tables.Count} result sets.  Expected {SecurityConfigTables.TableNames.Length}.");
            }

            for (var i = 0; i < SecurityConfigTables.TableNames.Length; i++)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = SecurityConfigTables.TableNames[i];
                if (i == 0)
                {
                    CollectSecurityConfigWMI(dt);
                }
                AddDT(dt);
            }
        }

        /// <summary>
        /// Missing index suggestions and their cumulative statistics - see <see cref="MissingIndexTables"/> for the table
        /// names, which DBImporter keys off.  The DMVs are instance wide, so they are read whole and the database filter
        /// (<see cref="DBADashSource.IndexDatabases"/>) applied here.
        /// </summary>
        private async Task CollectMissingIndexesAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SqlStrings.MissingIndexes, cn) { CommandTimeout = CollectionType.MissingIndexes.GetCommandTimeout() };
            cmd.Parameters.AddWithValue("MaxQueriesPerIndex", MissingIndexMaxQueriesPerIndex);
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != MissingIndexTables.TableNames.Length)
            {
                throw new Exception($"Missing indexes collection returned {ds.Tables.Count} result sets.  Expected {MissingIndexTables.TableNames.Length}.");
            }

            MissingIndexTables.ApplyFilter(ds.Tables[0], ds.Tables[1], DatabaseNameFilter.Parse(Source.IndexDatabases));
            for (var i = 0; i < MissingIndexTables.TableNames.Length; i++)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = MissingIndexTables.TableNames[i];
                AddDT(dt);
            }
        }

        /// <summary>
        /// Registry settings over WMI where the SecurityConfig collection couldn't read the registry (IsRegistryReadable = 0: the collection account
        /// isn't sysadmin) - see <see cref="SecurityConfigWmi"/>.  Each part is read whole or not at all, and a failure is logged and leaves it as the
        /// collection had it - those checks are Unknown, as without WMI:
        /// <list type="bullet">
        /// <item>SQL Browser's start mode and the installed instance count, setting IsBrowserReadFromWMI (checks 51 and 67).</item>
        /// <item>The instance's own settings, setting IsRegistryReadFromWMI.  Only those sys.dm_server_registry didn't have are filled in, and the
        /// TCP ports only where it had none.  A value that's still NULL then isn't in the registry - its default.</item>
        /// </list>
        /// Removes the collection's ServerInstanceName column, which is only for this.
        /// <para>Read from computerName, the computer hosting the instance (ComputerNamePhysicalNetBIOS).  For a failover cluster instance that's
        /// the node it's running on now: SQL Browser's start mode is that node's, which can differ on the others, and the instance count is the
        /// instances installed on that node (including other failover cluster instances it can host).  xp_regread reads the same node.</para>
        /// </summary>
        private void CollectSecurityConfigWMI(DataTable instanceConfig)
        {
            string serverInstanceName = null;
            if (instanceConfig.Columns.Contains("ServerInstanceName"))
            {
                if (instanceConfig.Rows.Count > 0) serverInstanceName = instanceConfig.Rows[0]["ServerInstanceName"] as string;
                instanceConfig.Columns.Remove("ServerInstanceName");
            }
            if (noWMI || !OperatingSystem.IsWindows() || IsManagedInstance || instanceConfig.Rows.Count == 0) return;
            var row = instanceConfig.Rows[0];
            if (row["IsRegistryReadable"] is true) return;

            CimSession session;
            try
            {
                session = CimSession.Create(computerName, WMISessionOptions);
            }
            catch (Exception ex)
            {
                LogError(ex, CollectionType.SecurityConfig.ToString(), "Collect:Registry WMI");
                return;
            }
            using (session)
            using (var stdRegProv = new CimInstance("StdRegProv", @"root\default"))
            {
                try
                {
                    CollectSecurityConfigBrowserWMI(row, session, stdRegProv);
                }
                catch (Exception ex)
                {
                    LogError(ex, CollectionType.SecurityConfig.ToString(), "Collect:SQL Browser WMI");
                    /* WMI can't be reached (or access is denied) - the instance's settings would fail the same way */
                    if (ex is CimException) return;
                }

                var registryInstanceName = SecurityConfigWmi.RegistryInstanceName(serverInstanceName);
                if (SecurityConfigWmi.IsLocalDB(registryInstanceName)) return;
                try
                {
                    CollectSecurityConfigInstanceRegistryWMI(row, session, stdRegProv, registryInstanceName);
                }
                catch (Exception ex)
                {
                    LogError(ex, CollectionType.SecurityConfig.ToString(), "Collect:Instance registry WMI");
                }
            }
        }

        /// <summary>SQL Browser's start mode and the installed instance count - see <see cref="CollectSecurityConfigWMI"/></summary>
        private static void CollectSecurityConfigBrowserWMI(DataRow row, CimSession session, CimInstance stdRegProv)
        {
            var (returnValue, value) = InvokeStdRegProv(session, stdRegProv, "GetDWORDValue", SecurityConfigWmi.BrowserKey, SecurityConfigWmi.BrowserStartValue, "uValue");
            var browserStartType = SecurityConfigWmi.BrowserStartType(returnValue, value);

            var instanceCount = 0;
            foreach (var key in SecurityConfigWmi.InstanceNamesKeys)
            {
                (returnValue, value) = InvokeStdRegProv(session, stdRegProv, "EnumValues", key, null, "sNames");
                instanceCount += SecurityConfigWmi.InstanceCount(returnValue, value as string[], key);
            }

            row["BrowserStartType"] = (object)browserStartType ?? DBNull.Value;
            row["InstalledInstanceCount"] = (object)SecurityConfigWmi.InstalledInstanceCount(instanceCount) ?? DBNull.Value;
            row["IsBrowserReadFromWMI"] = true;
        }

        /// <summary>
        /// The instance's registry settings, from the key its value under Instance Names\SQL names - the same values SQLSecurityConfig.sql reads with
        /// xp_instance_regread, and the TCP ports as it reads them from sys.dm_server_registry.  See <see cref="CollectSecurityConfigWMI"/>.
        /// </summary>
        private static void CollectSecurityConfigInstanceRegistryWMI(DataRow row, CimSession session, CimInstance stdRegProv, string registryInstanceName)
        {
            var (returnValue, value) = InvokeStdRegProv(session, stdRegProv, "GetStringValue", SecurityConfigWmi.InstanceNamesSqlKey, registryInstanceName, "sValue");
            var mssqlServerKey = SecurityConfigWmi.MSSQLServerKey(SecurityConfigWmi.InstanceId(returnValue, value, registryInstanceName));
            var netLibKey = mssqlServerKey + @"\SuperSocketNetLib";
            var tcpKey = netLibKey + @"\Tcp";

            int? DWord(string key, string valueName)
            {
                var (rv, v) = InvokeStdRegProv(session, stdRegProv, "GetDWORDValue", key, valueName, "uValue");
                return SecurityConfigWmi.DWordValue(rv, v, key, valueName);
            }

            string String(string key, string valueName)
            {
                var (rv, v) = InvokeStdRegProv(session, stdRegProv, "GetStringValue", key, valueName, "sValue");
                return SecurityConfigWmi.StringValue(rv, v, key, valueName);
            }

            /* Read everything before changing the row, so it's all or nothing */
            var values = new Dictionary<string, object>();
            void Read(string column, string key, string valueName)
            {
                if (row[column] == DBNull.Value) values[column] = DWord(key, valueName);
            }
            Read("NumErrorLogs", mssqlServerKey, "NumErrorLogs");
            Read("AuditLevel", mssqlServerKey, "AuditLevel");
            Read("HideInstance", netLibKey, "HideInstance");
            Read("ForceEncryption", netLibKey, "ForceEncryption");
            Read("ForceStrictEncryption", netLibKey, "ForceStrictEncryption");
            Read("TcpEnabled", tcpKey, "Enabled");
            Read("ListenOnAllIPs", tcpKey, "ListenOnAllIPs");
            Read("NpEnabled", netLibKey + @"\Np", "Enabled");
            Read("SmEnabled", netLibKey + @"\Sm", "Enabled");
            Read("ViaEnabled", netLibKey + @"\Via", "Enabled");

            /* Ports that are listened on: IPAll where TCP listens on all addresses, otherwise the addresses that are enabled */
            if (row["TcpPorts"] == DBNull.Value && row["TcpDynamicPorts"] == DBNull.Value)
            {
                var listenOnAllIPs = row["ListenOnAllIPs"] != DBNull.Value ? Convert.ToInt32(row["ListenOnAllIPs"]) : (int?)values["ListenOnAllIPs"];
                List<string> ipKeys;
                if ((listenOnAllIPs ?? 1) == 1)
                {
                    ipKeys = [tcpKey + @"\" + SecurityConfigWmi.IPAll];
                }
                else
                {
                    (returnValue, value) = InvokeStdRegProv(session, stdRegProv, "EnumKey", tcpKey, null, "sNames");
                    ipKeys = SecurityConfigWmi.SubKeys(returnValue, value as string[], tcpKey)
                        .Where(k => !string.Equals(k, SecurityConfigWmi.IPAll, StringComparison.OrdinalIgnoreCase))
                        .Select(k => tcpKey + @"\" + k)
                        .Where(k => DWord(k, "Enabled") == 1)
                        .ToList();
                }
                values["TcpPorts"] = SecurityConfigWmi.JoinPorts(ipKeys.Select(k => String(k, "TcpPort")), "TcpPort");
                values["TcpDynamicPorts"] = SecurityConfigWmi.JoinPorts(ipKeys.Select(k => String(k, "TcpDynamicPorts")), "TcpDynamicPorts");
            }

            foreach (var (column, v) in values)
            {
                row[column] = v ?? DBNull.Value;
            }
            row["IsRegistryReadFromWMI"] = true;
        }

        /// <summary>A StdRegProv method on HKEY_LOCAL_MACHINE: its return code (a Win32 error code) and out parameter</summary>
        private static (uint ReturnValue, object Value) InvokeStdRegProv(CimSession session, CimInstance stdRegProv, string method, string key, string valueName, string outParameter)
        {
            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", key, CimFlags.In)
            };
            if (valueName != null)
            {
                parameters.Add(CimMethodParameter.Create("sValueName", valueName, CimFlags.In));
            }
            using var result = session.InvokeMethod(stdRegProv, method, parameters);
            return (Convert.ToUInt32(result.ReturnValue.Value), result.OutParameters[outParameter]?.Value);
        }

        /// <summary>
        /// How often each index has been read and written - one instance wide query (SQLIndexUsage.sql).  The rows of the
        /// databases the connection's IndexDatabases leaves out, and those not used since the previous collection, are removed
        /// here - see <see cref="IndexUsageTables.Apply"/>.  The repository diffs the cumulative counters (dbo.IndexUsage_Upd).
        /// </summary>
        private async Task CollectIndexUsageAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SqlStrings.IndexUsage, cn) { CommandTimeout = CollectionType.IndexUsage.GetCommandTimeout() };
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != IndexUsageTables.TableNames.Length)
            {
                throw new Exception($"Index usage collection returned {ds.Tables.Count} result sets.  Expected {IndexUsageTables.TableNames.Length}.");
            }

            IndexUsageSent = IndexUsageTables.Apply(ds.Tables[0], ds.Tables[1], ds.Tables[2], DatabaseNameFilter.Parse(Source.IndexDatabases), IndexUsageSent);
            for (var i = 0; i < IndexUsageTables.TableNames.Length; i++)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = IndexUsageTables.TableNames[i];
                AddDT(dt);
            }
        }

        /// <summary>
        /// The indexes of each database - see <see cref="IndexDefinitionCollector"/>, which visits them within
        /// <see cref="IndexDefinitionLimits"/> and sends only the definitions that changed.  The status table is always sent, so
        /// the repository knows how each database went; a database that failed or was skipped is also logged as a collection
        /// error, and any not reached - visited first next run - as a warning.
        /// </summary>
        private async Task CollectIndexDefinitionsAsync()
        {
            await using var cn = new SqlConnection(ConnectionString);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var result = await IndexDefinitionCollector.CollectAsync(cn, IsAzureDB, DatabaseNameFilter.Parse(Source.IndexDatabases), IndexDefinitionLimits,
                IndexDefinitionsSent, DateTime.UtcNow);
            IndexDefinitionsSent = result.Sent;

            var source = CollectionType.IndexDefinitions.ToString();
            foreach (DataRow row in result.Databases.Rows)
            {
                var status = (IndexDefinitionStatus)(byte)row["status"];
                if (status is IndexDefinitionStatus.Error or IndexDefinitionStatus.TooManyIndexes)
                {
                    LogDBError(source, $"{row[IndexDefinitionTables.DatabaseNameColumn]}: {row["status_message"]}");
                }
            }

            // A warning, not an error: the limits are working as intended, and the next run carries on where this one stopped.
            // An instance with more databases than the limit would otherwise show a failing collection every run.
            if (result.NotVisited > 0)
            {
                LogDBError(source, result.TimeLimitReached
                    ? $"{result.NotVisited:N0} databases not visited: the collection's time limit ({IndexDefinitionLimits.TimeLimitSeconds:N0}s) was reached.  They are visited first next time."
                    : $"{result.NotVisited:N0} databases not visited: more than the {IndexDefinitionLimits.MaxDatabases:N0} the collection visits in a run.  They are visited first next time.",
                    "Collect[Warning]");
            }

            AddDT(result.Databases);
            AddDT(result.Indexes);
            AddDT(result.Columns);
        }

        /// <summary>
        /// Elastic job definitions and executions from the job database of an elastic job agent.  One query returning a
        /// result set for each - see <see cref="ElasticJobsTables"/> for the table names, which DBImporter keys off.
        /// </summary>
        private async Task CollectElasticJobsAsync()
        {
            var since = ElasticJobsFromUtc ?? DateTime.UtcNow.AddDays(-ElasticJobsTables.InitialLookbackDays);
            await using var cn = new SqlConnection(ConnectionString);
            await using var cmd = new SqlCommand(SqlStrings.ElasticJobs, cn) { CommandTimeout = CollectionType.ElasticJobs.GetCommandTimeout() };
            cmd.Parameters.Add(new SqlParameter("Since", SqlDbType.DateTime2) { Value = since });
            cmd.Parameters.Add(new SqlParameter("AllActive", SqlDbType.Bit) { Value = ElasticJobsCollectAllActive || ElasticJobsFromUtc == null });
            var definitionsHash = ElasticJobsTables.DefinitionsHashToCompare(ElasticJobsDefinitionsHash, ElasticJobsDefinitionsSentUtc, DateTime.UtcNow);
            cmd.Parameters.Add(new SqlParameter("DefinitionsHash", SqlDbType.VarBinary, 32) { Value = (object)definitionsHash ?? DBNull.Value });
            using var da = new SqlDataAdapter(cmd);
            await cn.OpenAsync();
            await using var usage = await MeasureAsync(cn);
            var ds = new DataSet();
            da.Fill(ds);
            if (ds.Tables.Count != ElasticJobsTables.TableNames.Length + 1)
            {
                throw new Exception($"Elastic Jobs collection returned {ds.Tables.Count} result sets.  Expected {ElasticJobsTables.TableNames.Length + 1}.");
            }

            var snapshot = ds.Tables[ElasticJobsTables.SnapshotDateResultIndex].Rows[0];
            var collectedAtUtc = (DateTime)snapshot["SnapshotDateUtc"];
            var definitionsIncluded = (bool)snapshot["DefinitionsIncluded"];
            for (var i = 0; i < ElasticJobsTables.TableNames.Length; i++)
            {
                var dt = ds.Tables[0];
                ds.Tables.Remove(dt);
                dt.TableName = ElasticJobsTables.TableNames[i];
                // Definitions that haven't changed aren't sent - an empty jobs table would say there are no jobs
                if (definitionsIncluded || dt.TableName == ElasticJobsTables.ExecutionsTableName)
                {
                    AddDT(dt);
                }
            }
            // The service only keeps these once the data has reached a destination - see WorkItem
            ElasticJobsFromUtc = ElasticJobsTables.NextFromUtc(Data.Tables[ElasticJobsTables.ExecutionsTableName], collectedAtUtc);
            if (definitionsIncluded)
            {
                ElasticJobsDefinitionsHash = snapshot["DefinitionsHash"] as byte[];
                ElasticJobsDefinitionsSentUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// The four views of the jobs schema the collection reads.  All four must be views: an application's own "jobs" schema with
        /// tables of these names (a job queue, say) isn't an elastic job database, and collecting from it would fail on every run.
        /// OBJECT_ID only returns what the login can see, so a job database the login can't read (no jobs_reader) isn't detected either.
        /// </summary>
        internal const string IsElasticJobDatabaseSql =@"SELECT CAST(CASE WHEN OBJECT_ID('jobs.jobs','V') IS NOT NULL
	AND OBJECT_ID('jobs.jobsteps','V') IS NOT NULL
	AND OBJECT_ID('jobs.target_group_members','V') IS NOT NULL
	AND OBJECT_ID('jobs.job_executions','V') IS NOT NULL
	THEN 1 ELSE 0 END AS BIT)";

        /// <summary>
        /// True if the database is the job database of an elastic job agent and the jobs schema can be read (membership of
        /// jobs_reader) - see <see cref="IsElasticJobDatabaseSql"/>.  Cached, as it's checked for every Azure database on each Elastic Jobs schedule.
        /// </summary>
        private bool IsElasticJobDatabase()
        {
            var cacheKey = $"ElasticJobDatabase_{ConnectionID}";
            if (cache.Get(cacheKey) is bool cachedResult)
            {
                return cachedResult;
            }

            bool isJobDatabase;
            try
            {
                using var cn = new SqlConnection(ConnectionString);
                using var cmd = new SqlCommand(IsElasticJobDatabaseSql, cn);
                cn.Open();
                isJobDatabase = (bool)cmd.ExecuteScalar();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error checking if {ConnectionID} is an elastic job database. Assuming it isn't.", ConnectionID);
                return false;
            }

            cache.Set(cacheKey, isJobDatabase, new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.AddMinutes(ElasticJobDatabaseCacheMinutes) });
            if (isJobDatabase)
            {
                Log.Information("{ConnectionID} is an elastic job database.  Elastic Jobs will be collected.", ConnectionID);
            }
            return isJobDatabase;
        }

        private async Task CollectDeadlocksAsync()
        {
            if (!IsXESupported) return;

            var sessionName = Source.DeadlockXESessionName;
            var manageSession = Source.IsDeadlockXESessionManaged;
            var backfillSessionName = Source.GetDeadlockBackfillSessionName(IsAzureDB);
            // Held outside the collector - one is built per run - and kept on disk so a service restart does
            // not send every instance back to the start of its event file set.  See DeadlockCursorStore.
            var cursorKey = ConnectionID;

            if (string.IsNullOrWhiteSpace(sessionName))
            {
                // Configuration has the collection switched off and the user has asked for it to run anyway.
                // system_health is what makes that worth doing: it is already running and already holds the
                // deadlocks this instance has had recently, so the request returns the history rather than
                // starting a capture and returning nothing.
                sessionName = OnDemandDeadlockXESessionName;
                manageSession = false;
                if (IsAzureDB)
                {
                    // No server scoped session there, so nothing is already capturing.  A database scoped
                    // session could be created, but it would start empty and the run would report success
                    // having collected nothing - say why instead.
                    throw new Exception(
                        "Deadlock collection can't be run on demand on Azure SQL Database - there is no system_health session to read.  Set a deadlock session for this connection in the service config tool and let it capture.");
                }
                // Kept apart from the configured session's position: the two read different file sets, and a
                // cursor from one is meaningless - and potentially a long way wrong - against the other.
                cursorKey = ConnectionID + "|" + sessionName;
            }

            var state = DeadlockCursorStore.GetPending(cursorKey);

            var result = await DeadlockCollector.CollectAsync(ConnectionString, sessionName, IsAzureDB, state,
                CancellationToken.None, manageSession, Source.FlushDeadlockXERingBuffer, DeadlockXERingBufferKB,
                IsManagedInstance);

            var backfillApplies = backfillSessionName != null && state.IsFirstRun;
            if (backfillApplies && ScheduleDeadlockBackfill)
            {
                // Only on the first run, and only once that run has read the configured session: it is now known to
                // be running, so the backfill has a start time to fill up to.  Scheduled rather than run here - see
                // CollectDeadlockBackfillAsync - and marked whether or not this run commits, so a failed write doesn't
                // schedule it again.
                DeadlockCursorStore.MarkBackfillPending(cursorKey);
                Log.Information("First deadlock collection for {Instance}: backfill from session {Backfill} scheduled",
                    instanceName, backfillSessionName);
            }

            // Held rather than saved: the position moves once these deadlocks have reached a destination, so a
            // write that fails is retried by reading them again.  See CommitDeadlockCursor.
            //
            // Not held at all by a triggered first run, which leaves the backfill to the scheduled collection: saving
            // its position would give the instance an entry, the scheduled run would no longer be a first run, and
            // the backfill would never be scheduled.  What that costs is each triggered run before the first
            // scheduled one reading the configured session from the start - little for a dedicated session - and
            // the repository discards what it has already stored.
            if (!backfillApplies || ScheduleDeadlockBackfill)
            {
                pendingDeadlockCursor = (cursorKey, state);
            }

            // The tables go over even when empty: the import advances the collection date from them, which is
            // what stops an instance that simply isn't deadlocking from being reported as overdue.
            AddDT(result.Deadlocks);
            AddDT(result.Processes);
            AddDT(result.Resources);

            if (result.GraphCount > 0)
            {
                Log.Debug("Collected {Count} deadlock(s) from session {SessionName} on {Instance}", result.GraphCount,
                    sessionName, instanceName);
            }
        }

        /// <summary>
        /// Captures slow queries in the mode configured for the connection - see <see cref="SlowQueryCollector"/>.  The
        /// ring buffer mode is the default and behaves exactly as it always has.
        /// </summary>
        private async Task CollectSlowQueriesAsync()
        {
            if (!IsXESupported) return;
            var mode = Source.GetEffectiveSlowQueryCaptureMode(IsAzureDB, IsManagedInstance);
            if (mode != Source.SlowQueryCaptureMode)
            {
                LogSlowQueryModeFallbackOnce();
            }
            if (!IsAzureDB)
            {
                await SlowQueryCollector.RemoveLeftoverSessionsOnceAsync(ConnectionString, ConnectionID,
                    mode == DBADashSource.SlowQueryCaptureModes.EventFile);
            }

            SlowQueryCollector.Result result;
            switch (mode)
            {
                case DBADashSource.SlowQueryCaptureModes.EventFile:
                    {
                        var collectGroupIDAndPoolID = IsResourceGovernorApplicable() && IsResourceGovernorInUse();
                        var cursorKey = ConnectionID + "|" + DBADashSource.ManagedSlowQueryXESessionName;
                        var state = SlowQueryCursorStore.GetPending(cursorKey);
                        result = await SlowQueryCollector.CollectEventFileAsync(ConnectionString,
                            Source.SlowQueryThresholdMs, Source.SlowQuerySessionMaxMemoryKB,
                            Math.Max(1, Source.SlowQueryEventFileMaxSizeMB), Math.Max(1, Source.SlowQueryEventFileMaxRolloverFiles),
                            Source.KeepSlowQueryXESessionRunning, collectGroupIDAndPoolID, state,
                            CancellationToken.None);
                        // Held until the data is written, as for deadlocks - see CommitReadPositions.
                        pendingSlowQueryCursor = (cursorKey, state);
                        break;
                    }
                case DBADashSource.SlowQueryCaptureModes.ExistingSession:
                    {
                        // Keyed by session as well as instance: a cursor in one session's file set means nothing in
                        // another's.
                        var cursorKey = ConnectionID + "|" + Source.SlowQueryXESessionName;
                        var state = SlowQueryCursorStore.GetPending(cursorKey);
                        result = await SlowQueryCollector.CollectExistingSessionAsync(ConnectionString,
                            Source.SlowQueryXESessionName, IsAzureDB, IsManagedInstance, Source.SlowQueryThresholdMs,
                            state, CancellationToken.None);
                        pendingSlowQueryCursor = (cursorKey, state);
                        break;
                    }
                default:
                    result = await SlowQueryCollector.CollectRingBufferAsync(ConnectionString, IsAzureDB,
                        Source.SlowQueryThresholdMs, Source.SlowQuerySessionMaxMemoryKB, Source.UseDualEventSession,
                        Source.SlowQueryTargetMaxMemoryKB,
                        IsResourceGovernorApplicable() && IsResourceGovernorInUse());
                    break;
            }

            var dt = result.SlowQueries;
            dt.TableName = "SlowQueries";
            AddDT(dt);
            var dtAtt = result.Stats;
            dtAtt.TableName = "SlowQueriesStats";
            AddDT(dtAtt);
        }

        /// <summary>Connections already warned that event file mode isn't available to them, so the warning isn't
        /// repeated on every collection for the life of the service.</summary>
        private static readonly ConcurrentDictionary<string, byte> SlowQueryModeFallbackLogged =
            new(StringComparer.OrdinalIgnoreCase);

        private void LogSlowQueryModeFallbackOnce()
        {
            if (!SlowQueryModeFallbackLogged.TryAdd(ConnectionID ?? string.Empty, 0)) return;
            Log.Warning("Slow query capture for {Instance} is set to {Mode}, which needs a local event file - not available on {Edition}.  Using the ring buffer instead.",
                instanceName, Source.SlowQueryCaptureMode,
                IsAzureDB ? "Azure SQL Database" : "Azure SQL Managed Instance");
        }

        private async Task CollectServerExtraPropertiesAsync()
        {
            if (IsAzureDB)
            {
                throw new Exception("ServerExtraProperties collection not supported on AzureDB");
            }
            if (!noWMI)
            {
                CollectComputerSystemWMI();
                CollectOperatingSystemWMI();
                CollectProcessorWMI();
            }
            var query = SqlStrings.ServerExtraProperties;
            if (SQLVersion.Major <= 9)
            {
                query = query.Replace("DATETIMEOFFSET", "DATETIME");
            }
            await AddDataTableAsync("ServerExtraProperties", query, CollectionType.ServerExtraProperties.GetCommandTimeout());
            Data.Tables["ServerExtraProperties"]!.Columns.Add("WindowsCaption");
            if (manufacturer != "") { Data.Tables["ServerExtraProperties"].Rows[0]["SystemManufacturer"] = manufacturer; }
            if (model != "") { Data.Tables["ServerExtraProperties"].Rows[0]["SystemProductName"] = model; }

            if (!string.IsNullOrEmpty(ProcessorName)) { Data.Tables["ServerExtraProperties"].Rows[0]["ProcessorNameString"] = ProcessorName; }
            Data.Tables["ServerExtraProperties"].Rows[0]["WindowsCaption"] = WindowsCaption;
            if (Data.Tables["ServerExtraProperties"].Rows[0]["ActivePowerPlanGUID"] == DBNull.Value && noWMI == false)
            {
                CollectPowerPlanWMI();
                Data.Tables["ServerExtraProperties"].Rows[0]["ActivePowerPlanGUID"] = activePowerPlanGUID;
                Data.Tables["ServerExtraProperties"].Rows[0]["ActivePowerPlan"] = activePowerPlan;
            }
            if (Data.Tables["ServerExtraProperties"].Rows[0]["IsWindowsUpdate"] == DBNull.Value && !noWMI)
            {
                CollectIsWindowsUpdateWMI();
                Data.Tables["ServerExtraProperties"].Rows[0]["IsWindowsUpdate"] = IsWindowsUpdate == null ? DBNull.Value : IsWindowsUpdate;
            }
        }

        public async Task<DataTable> GetDataTableAsync(string tableName, string SQL, int commandTimeout, SqlParameter[] param = null)
        {
            await using var cn = new SqlConnection(ConnectionString);
            var cmd = new SqlCommand(SetArithAbortOn + SQL, cn) { CommandTimeout = commandTimeout };
            using var da = new SqlDataAdapter(cmd);
            try
            {
                await cn.OpenAsync();
            }
            catch (Exception ex)
            {
                var builder = new SqlConnectionStringBuilder(ConnectionString);
                Log.Error(ex, "Unable to connect to the SQL instance {Instance}", builder.DataSource);
                throw new DatabaseConnectionException("Unable to connect to the SQL instance.", ex);
            }
            await using var usage = await MeasureAsync(cn);

            DataTable dt = new();
            if (param != null)
            {
                cmd.Parameters.AddRange(param);
            }
            da.Fill(dt);
            dt.TableName = tableName;
            return dt;
        }

        public async Task AddDataTableAsync(string tableName, string sql, int commandTimeout, SqlParameter[] param = null)
        {
            if (!Data.Tables.Contains(tableName))
            {
                Data.Tables.Add(await GetDataTableAsync(tableName, sql, commandTimeout, param));
            }
        }

        private void AddDT(DataTable dt)
        {
            if (!Data.Tables.Contains(dt.TableName))
            {
                Data.Tables.Add(dt);
            }
        }

        public async Task CollectDrivesSQLAsync()
        {
            try
            {
                await AddDataTableAsync("Drives", SqlStrings.Drives, CollectionType.Drives.GetCommandTimeout());
            }
            catch (Exception ex)
            {
                LogError(ex, "Drives");
            }
        }

        public async Task CollectDrivesAsync()
        {
            if (noWMI)
            {
                await CollectDrivesSQLAsync();
            }
            else
            {
                try
                {
                    CollectDrivesWMI();
                }
                catch (Exception ex)
                {
                    LogDBError("Drives", "Error collecting drives via WMI.  Drive info will be collected from SQL, but might be incomplete.  Use No WMI option to collect through SQL as default." + Environment.NewLine + ex.Message, "Collect:WMI");
                    Log.Warning(ex, "Error collecting drives via WMI.Drive info will be collected from SQL, but might be incomplete. Use NoWMI to collect through SQL as default.");
                    await CollectDrivesSQLAsync();
                }
            }
        }

        private string activePowerPlan;
        private Guid activePowerPlanGUID;
        private string manufacturer;
        private string model;
        private string WindowsCaption;
        private string ProcessorName;
        private bool? IsWindowsUpdate;

        #region "WMI"

        private async Task CollectInstanceMetadataAsync()
        {
            try
            {
                if (noWMI) return;
                if (InstanceMetadataProviders.EnabledProviders.Count == 0) return;
                var meta = await InstanceMetadataProviders.GetMetadataAsync(computerName, cancellationToken: CancellationToken.None);
                var dt = new DataTable("InstanceMetadata");
                dt.Columns.Add("Provider", typeof(string));
                dt.Columns.Add("Metadata", typeof(string));
                var row = dt.NewRow();
                row["Provider"] = meta.ProviderName;
                row["Metadata"] = meta.Json;
                dt.Rows.Add(row);
                Data.Tables.Add(dt);
            }
            catch (Exception ex)
            {
                LogError(ex, "InstanceMetadata", "Collect:InstanceMetadata");
            }
        }

        private void CollectIsWindowsUpdateWMI()
        {
            try
            {
                var allowMUUpdateService = GetIsWindowsUpdateAllowMUUpdateService(); //Group Policy
                if (allowMUUpdateService)
                {
                    IsWindowsUpdate = true;
                    return;
                }
                var regWithAU = GetIsWindowsUpdateRegisteredWithAU(); // UI
                var defaultService = GetWindowsUpdateDefaultService(); //UI
                IsWindowsUpdate = string.Equals(defaultService, "7971f918-a847-4430-9279-4a52d1efe18d", StringComparison.OrdinalIgnoreCase) && regWithAU;
            }
            catch (Exception ex)
            {
                LogError(ex, "ServerExtraProperties", "Collect:CollectIsWindowsUpdateWMI");
            }
        }

        private void CollectOperatingSystemWMI()
        {
            if (noWMI || !OperatingSystem.IsWindows()) return;
            try
            {
                using CimSession session = CimSession.Create(computerName, WMISessionOptions);
                IEnumerable<CimInstance> results = session.QueryInstances(@"root\cimv2", "WQL", "SELECT Caption FROM Win32_OperatingSystem");

                var item = results.SingleOrDefault();
                if (item == null)
                {
                    return;
                }
                var caption = item.CimInstanceProperties["Caption"].Value?.ToString();
                WindowsCaption = caption?.Truncate(256);
            }
            catch (Exception ex)
            {
                LogError(ex, "ServerExtraProperties", "Collect:Win32_OperatingSystem WMI");
            }
        }

        private CimSessionOptions localSessionOptions;
        public AggregateException WMIException;

        /// <summary>
        /// Cache the session options (DCom or WSMan) - avoid the need to test on the next run
        /// </summary>
        private void SetWMISessionOptions(CimSessionOptions options)
        {
            localSessionOptions = options;
            cache.Set("WMISessionOptions_" + computerName, localSessionOptions, new CacheItemPolicy() { AbsoluteExpiration = DateTime.Now.AddDays(1) });
            Log.Debug("Cache WMI options {Options} on {Computer}", localSessionOptions is DComSessionOptions ? "DCom" : "WSMan", computerName);
        }

        /// <summary>
        /// Get the session options (DCom or WSMan).  Avoid the need to test if it's previously cached
        /// </summary>
        private void GetWMISessionOptionsFromCache()
        {
            localSessionOptions = (CimSessionOptions)cache.Get("WMISessionOptions_" + computerName);
            if (localSessionOptions != null)
            {
                Log.Debug("Set WMISessionOptions from cache to {Options} on {Computer}", localSessionOptions is DComSessionOptions ? "DCom" : "WSMan", computerName);
            }
        }

        public CimSessionOptions WMISessionOptions
        {
            get
            {
                if (WMIException != null) // Throw previous error if connection attempts previously failed
                {
                    throw WMIException;
                }
                if (localSessionOptions == null) // Get session options from the cache.  Saves the need to re-test.
                {
                    GetWMISessionOptionsFromCache();
                }
                if (localSessionOptions == null)
                {
                    // Options are not in cache.  Try connection with WSMan then try DCom if this fails.
                    try
                    {
                        // Try to connect with WSMan first
                        TestWMI(new WSManSessionOptions());
                        SetWMISessionOptions(new WSManSessionOptions());
                        Log.Debug("WMI Connection succeeded using WSMan on {Computer}", computerName);
                    }
                    catch (Exception wsManEx)
                    {
                        // Connection failed, try again with DCom
                        Log.Debug(wsManEx, "WMI Connection failed using WSMan on {Computer}.  Connection will be attempted using DCom.", computerName);
                        try
                        {
                            TestWMI(new DComSessionOptions());
                            SetWMISessionOptions(new DComSessionOptions());
                            Log.Debug("WMI Connection succeeded using DCom on {Computer}", computerName);
                        }
                        catch (Exception dcomEx)
                        {
                            // WMI failed using WSMan and DCom
                            WMIException = new AggregateException($"Error connecting to WMI on {computerName}", wsManEx, dcomEx);
                            throw WMIException;
                        }
                    }
                }
                return localSessionOptions;
            }
            set => localSessionOptions = value;
        }

        private void TestWMI(CimSessionOptions sessionOptions)
        {
            using CimSession session = CimSession.Create(computerName, sessionOptions);
            // Changed from QueryInstances to GetClass which causes a failure on older OS when using WSMan.
            // This failure is desired as it will cause the session option to change to DCom.  If session option isn't switched to DCom for older OS, drivers collection will fail. #299
            using CimClass win32CS = session.GetClass(@"root\cimv2", "Win32_ComputerSystem");
        }

        private void CollectComputerSystemWMI()
        {
            if (noWMI || !OperatingSystem.IsWindows()) return;
            try
            {
                using CimSession session = CimSession.Create(computerName, WMISessionOptions);
                var result = session.QueryInstances(@"root\cimv2", "WQL", "SELECT Manufacturer, Model FROM Win32_ComputerSystem").SingleOrDefault();

                if (result == null) return;

                manufacturer = Convert.ToString(result.CimInstanceProperties["Manufacturer"].Value).Truncate(200);
                model = Convert.ToString(result.CimInstanceProperties["Model"].Value).Truncate(200);
            }
            catch (Exception ex)
            {
                LogError(ex, "ServerExtraProperties", "Collect:Win32_ComputerSystem WMI");
            }
        }

        private void CollectPowerPlanWMI()
        {
            if (noWMI || !OperatingSystem.IsWindows()) return;
            try
            {
                using CimSession session = CimSession.Create(computerName, WMISessionOptions);
                var results = session.QueryInstances(@"root\cimv2\power", "WQL", "SELECT InstanceID,ElementName FROM Win32_PowerPlan WHERE IsActive=1");
                var item = results.SingleOrDefault();

                if (item == null) return;

                var instanceId = Convert.ToString(item.CimInstanceProperties["InstanceID"].Value);
                activePowerPlan = Convert.ToString(item.CimInstanceProperties["ElementName"].Value);

                if (!string.IsNullOrEmpty(instanceId))
                {
                    activePowerPlanGUID = Guid.Parse(instanceId.AsSpan(instanceId.Length - 38, 38));
                }
            }
            catch (Exception ex)
            {
                LogError(ex, "ServerExtraProperties", "Collect:Win32_PowerPlan WMI");
            }
        }

        private void CollectDriversWMI()
        {
            if (noWMI || !OperatingSystem.IsWindows()) return;
            try
            {
                if (Data.Tables.Contains("Drivers")) return;
                DataTable dtDrivers = new("Drivers");
                string[] selectedProperties = new[] { "ClassGuid", "DeviceClass", "DeviceID", "DeviceName", "DriverDate", "DriverProviderName", "DriverVersion", "FriendlyName", "HardWareID", "Manufacturer", "PDO" };
                foreach (string p in selectedProperties)
                {
                    Type columnType = p switch
                    {
                        "DriverDate" => typeof(DateTime),
                        "ClassGuid" => typeof(Guid),
                        _ => typeof(string)
                    };

                    dtDrivers.Columns.Add(p, columnType);
                }

                string query = "SELECT " + string.Join(",", selectedProperties) + " FROM Win32_PnPSignedDriver";

                using CimSession session = CimSession.Create(computerName, WMISessionOptions);
                IEnumerable<CimInstance> results = session.QueryInstances(@"root\cimv2", "WQL", query);

                foreach (CimInstance itm in results)
                {
                    var r = dtDrivers.NewRow();
                    foreach (DataColumn col in dtDrivers.Columns)
                    {
                        object value = itm.CimInstanceProperties[col.ColumnName].Value;
                        if (col.DataType == typeof(DateTime))
                        {
                            r[col.ColumnName] = Convert.ToDateTime(value) == DateTime.MinValue ? DBNull.Value : Convert.ToDateTime(value);
                        }
                        else if (col.DataType == typeof(Guid))
                        {
                            if (Guid.TryParse(Convert.ToString(value), out Guid g))
                            {
                                r[col.ColumnName] = g;
                            }
                        }
                        else
                        {
                            r[col.ColumnName] = Convert.ToString(value).Truncate(200);
                        }
                    }
                    dtDrivers.Rows.Add(r);
                }
                // Get AWS PV Driver from registry
                AddPVDriverVersion(ref dtDrivers);

                Data.Tables.Add(dtDrivers);
            }
            catch (Exception ex)
            {
                LogError(ex, "Drivers", "Collect:WMI");
            }
        }

        // Perfmon (PERF_*) counter types we normalise to.  The raw WMI CounterType is mapped to one of
        // these; dbo.PerfmonCounters_Upd cooks each one (see that proc for the formulas).
        private const int PerfLargeRawCount = 65792;   // value as-is
        private const int PerfBulkCount = 272696576;   // rate: Δvalue/Δseconds
        private const int PerfLargeRawFraction = 537003264; // value*100/base
        private const int Perf100NsTimer = 542180608;  // 0x20510500 - % over interval
        private const int Perf100NsTimerInv = 558957824; // 0x21510500 - inverse % over interval
        private const int PerfAverageTimer = 805438464; // (Δvalue/1e7)/Δbase - value pre-scaled to 100ns
        private const int PerfLargeRawBase = 1073939712; // base row marker
        private const int PerfMultiCounter = 0x02000000; // flag: value is summed across instances (_Total)

        // Per-class WMI query timeout.  A wedged perf provider must not hang the collection (and its
        // Task.WhenAll) indefinitely - the collection runs on a 1-minute schedule, so this is a generous
        // backstop that still frees the worker well within the next collection.
        private static readonly TimeSpan PerfmonQueryTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Collect OS-level (perfmon) performance counters from the host via WMI - the RAW
        /// (Win32_PerfRawData_*) classes.  Emits raw accumulators (plus a "&lt;counter&gt; Base" row and,
        /// for timer counters, a 100ns-scaled value) into a "PerfmonCounters" table which
        /// dbo.PerfmonCounters_Upd cooks over the collection interval.  Uses the same WSMan/DCom
        /// session as the other WMI collections.  Distinct from the DMV PerformanceCounters collection.
        /// </summary>
        private async Task CollectPerfmonCountersWMIAsync()
        {
            if (noWMI || !OperatingSystem.IsWindows()) return;
            var counters = PerfmonCounters;
            if (counters == null || counters.Count == 0) return; // no counters configured => nothing to collect
            if (Data.Tables.Contains("PerfmonCounters")) return; // already collected this batch

            try
            {
                var dt = new DataTable("PerfmonCounters");
                dt.Columns.Add("SnapshotDate", typeof(DateTime));
                dt.Columns.Add("object_name", typeof(string));
                dt.Columns.Add("counter_name", typeof(string));
                dt.Columns.Add("instance_name", typeof(string));
                dt.Columns.Add("cntr_value", typeof(decimal));
                dt.Columns.Add("cntr_type", typeof(int));
                dt.Columns.Add("timebase", typeof(decimal)); // Timestamp_Sys100NS for 100ns timers, else 0
                // Stable WMI identity (persisted on dbo.Counters).  Appended last to keep the TVP ordinals stable.
                dt.Columns.Add("WmiClass", typeof(string));
                dt.Columns.Add("WmiProperty", typeof(string));

                var snapshotDate = DateTime.UtcNow;

                var debug = Log.IsEnabled(LogEventLevel.Debug);
                var swSession = debug ? Stopwatch.StartNew() : null;
                using CimSession session = CimSession.Create(computerName, WMISessionOptions);
                if (debug) Log.Debug("Perfmon {Computer}: CimSession created in {Elapsed} ms", computerName, swSession.ElapsedMilliseconds);

                // Build a query plan per class (metadata resolve + projection) - cheap and synchronous.
                var plans = counters
                    .Where(c => !string.IsNullOrEmpty(c.WmiClass) && !string.IsNullOrEmpty(c.WmiProperty))
                    .GroupBy(c => c.WmiClass, StringComparer.OrdinalIgnoreCase)
                    .Select(g => BuildPerfmonClassPlan(session, g))
                    .Where(p => p != null)
                    .ToList();
                if (plans.Count == 0) return;

                // Each class query is an independent WSMan round-trip, and cost is dominated by that
                // round-trip (not row count), so run them concurrently via native async I/O.  Awaiting
                // (rather than blocking) releases the collection worker thread for the duration of the
                // WMI wait instead of parking it.
                var perClassRows = await Task.WhenAll(plans.Select(p => CollectPerfmonClassAsync(session, p, snapshotDate)))
                    .ConfigureAwait(false);

                foreach (var rows in perClassRows)
                    foreach (var row in rows)
                        dt.Rows.Add(row);

                if (dt.Rows.Count > 0) Data.Tables.Add(dt);
            }
            catch (Exception ex)
            {
                LogError(ex, "PerfmonCounters", "Collect:WMI");
            }
        }

        /// <summary>A resolved plan to collect one WMI perf class: the narrowed WQL query and, per configured
        /// counter, the metadata (PERF type + base property) needed to cook it.</summary>
        private sealed class PerfmonClassPlan
        {
            public string WmiClass;
            public string Query;
            public List<(PerfmonCounter Ctr, PerfmonCounterDiscovery.DiscoveredCounter Meta)> Resolved;
        }

        private PerfmonClassPlan BuildPerfmonClassPlan(CimSession session, IGrouping<string, PerfmonCounter> classGroup)
        {
            // Resolve each counter's PERF type + base property.  Prefer the values persisted in config
            // (no WMI round-trip); only fall back to the class schema (process-cached) for counters that
            // lack a persisted type - e.g. a hand-edited config.
            Dictionary<string, PerfmonCounterDiscovery.DiscoveredCounter> schema = null;
            var resolved = new List<(PerfmonCounter Ctr, PerfmonCounterDiscovery.DiscoveredCounter Meta)>();
            foreach (var ctr in classGroup)
            {
                PerfmonCounterDiscovery.DiscoveredCounter cm;
                if (ctr.CounterType != 0)
                {
                    cm = new PerfmonCounterDiscovery.DiscoveredCounter
                    {
                        WmiProperty = ctr.WmiProperty,
                        CounterType = ctr.CounterType,
                        BaseWmiProperty = ctr.BaseWmiProperty
                    };
                }
                else
                {
                    schema ??= GetCachedPerfmonMetadata(session, classGroup.Key);
                    if (!schema.TryGetValue(ctr.WmiProperty, out cm)) continue;
                }
                resolved.Add((ctr, cm));
            }
            if (resolved.Count == 0) return null;

            // Only project the columns we actually read (plus the always-present timing columns), rather
            // than SELECT * which marshals every counter the class exposes.
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "Name", "Frequency_PerfTime", "Timestamp_Sys100NS" };
            foreach (var (_, cm) in resolved)
            {
                columns.Add(cm.WmiProperty);
                if (!string.IsNullOrEmpty(cm.BaseWmiProperty)) columns.Add(cm.BaseWmiProperty);
            }
            return new PerfmonClassPlan
            {
                WmiClass = classGroup.Key,
                Query = "SELECT " + string.Join(", ", columns) + " FROM " + classGroup.Key,
                Resolved = resolved
            };
        }

        /// <summary>Query one perf class asynchronously and cook its rows.  Never throws - a class absent on
        /// this OS (or any other per-class failure) is logged and yields no rows, so it can't fail the batch
        /// (or the Task.WhenAll).</summary>
        private async Task<List<object[]>> CollectPerfmonClassAsync(CimSession session, PerfmonClassPlan plan, DateTime snapshotDate)
        {
            var rows = new List<object[]>();
            // dbo.Counters key is (object_name, counter_name, instance_name); dedupe overlapping config
            // within the class (cross-class collisions can't happen - object_name is class-derived).
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<CimInstance> instances = null;
            // Per-class timing: which WMI class dominates varies by host, so log it to pinpoint slow classes
            // (some perf providers are far slower to enumerate on certain machines).  Gated so the Stopwatch
            // and the 4-arg log (which allocates + boxes) cost nothing when Debug isn't enabled.
            var debug = Log.IsEnabled(LogEventLevel.Debug);
            var swClass = debug ? Stopwatch.StartNew() : null;
            try
            {
                instances = await QueryInstancesAsync(session, plan.Query).ConfigureAwait(false);
                if (debug) Log.Debug("Perfmon {Computer}: {Class} queried {Instances} instance(s) in {Elapsed} ms",
                    computerName, plan.WmiClass, instances.Count, swClass.ElapsedMilliseconds);

                foreach (var itm in instances)
                {
                    // Single-instance classes (e.g. Memory, System) return a null Name.
                    // The raw _Total for timer counters is already the per-core average (not a sum),
                    // so no instance-count division is needed.
                    var wmiName = Convert.ToString(itm.CimInstanceProperties["Name"]?.Value) ?? string.Empty;
                    var freqPerfTime = ToDecimalOrZero(itm.CimInstanceProperties["Frequency_PerfTime"]?.Value);
                    // The counter's own 100ns timestamp, sampled atomically with the values - used as the
                    // exact time base for 100ns-timer counters instead of wall-clock time.
                    var timestampSys100Ns = ToDecimalOrZero(itm.CimInstanceProperties["Timestamp_Sys100NS"]?.Value);

                    foreach (var (ctr, cm) in plan.Resolved)
                    {
                        // "*" => every instance; otherwise match the WMI Name property.
                        if (ctr.InstanceName != "*" &&
                            !string.Equals(ctr.InstanceName ?? string.Empty, wmiName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var rawValue = itm.CimInstanceProperties[ctr.WmiProperty]?.Value;
                        if (rawValue == null) continue;

                        // Resolve the display names deterministically from the WMI identity (not from the
                        // per-config names) so the same WMI counter always stores under one identity.  The
                        // stable key (WmiClass / WmiProperty) is persisted alongside for the app to key off.
                        var (resolvedObject, counterName) = PerfmonCounter.ResolveStorageNames(ctr.WmiClass, ctr.WmiProperty);
                        // Namespace the stored object_name so perfmon counters can never collide with DMV
                        // counters in dbo.Counters (see ObjectNamePrefix).
                        var objectName = PerfmonCounter.ObjectNamePrefix + resolvedObject;
                        if (!seen.Add(objectName + "|" + counterName + "|" + wmiName)) continue;

                        var value = ToDecimalOrZero(rawValue);
                        decimal? baseValue = null;
                        int emitType;
                        // Some timers carry the MULTI flag (0x02000000); clear it to reduce to the base
                        // type we cook (harmless for non-multi types).
                        switch (cm.CounterType & ~PerfMultiCounter)
                        {
                            case 65536: case 65792: // RAWCOUNT / LARGE_RAWCOUNT
                                emitType = PerfLargeRawCount; break;
                            case 272696320: case 272696576: // COUNTER / BULK_COUNT (rate)
                                emitType = PerfBulkCount; break;
                            case 537003008: case 537003264: // RAW_FRACTION / LARGE_RAW_FRACTION
                                // Fraction counters can't be cooked without their base (value*100/base).
                                // A base-less config (e.g. stale Win32_PerfFormattedData_* data) is skipped.
                                if (string.IsNullOrEmpty(cm.BaseWmiProperty)) continue;
                                emitType = PerfLargeRawFraction;
                                baseValue = ToDecimalOrZero(itm.CimInstanceProperties[cm.BaseWmiProperty]?.Value);
                                break;
                            case 542180608: emitType = Perf100NsTimer; break;    // 100NSEC_TIMER (+ MULTI)
                            case 558957824: emitType = Perf100NsTimerInv; break; // 100NSEC_TIMER_INV (+ MULTI)
                            case 805438464: // AVERAGE_TIMER (e.g. disk latency)
                                // Average-timer counters need their base too (Δvalue/Δbase); skip if absent.
                                if (string.IsNullOrEmpty(cm.BaseWmiProperty)) continue;
                                emitType = PerfAverageTimer;
                                baseValue = ToDecimalOrZero(itm.CimInstanceProperties[cm.BaseWmiProperty]?.Value);
                                if (freqPerfTime > 0) value = value * 10000000m / freqPerfTime; // ticks -> 100ns units
                                break;
                            default: // unhandled type: collect raw as-is, but flag it so it's not silently wrong
                                Log.Warning("Perfmon counter {Object}\\{Counter} has unhandled CounterType {Type} - collected as a raw value",
                                    objectName, counterName, cm.CounterType);
                                emitType = PerfLargeRawCount; break;
                        }

                        var timebase = emitType is Perf100NsTimer or Perf100NsTimerInv ? timestampSys100Ns : 0m;
                        // Column order must match the DataTable schema built in CollectPerfmonCountersWMIAsync.
                        rows.Add(new object[] { snapshotDate, objectName, counterName, wmiName, value, emitType, timebase, ctr.WmiClass, ctr.WmiProperty });
                        if (baseValue.HasValue)
                        {
                            // Base rows aren't registered as counters (excluded by cntr_type), so their WMI
                            // identity carries the base property for traceability only.
                            rows.Add(new object[] { snapshotDate, objectName, counterName.TrimEnd() + " Base", wmiName, baseValue.Value, PerfLargeRawBase, 0m, ctr.WmiClass, cm.BaseWmiProperty });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // A class absent on this OS shouldn't fail the whole collection.
                LogError(ex, "PerfmonCounters", $"Collect:WMI {plan.WmiClass}");
            }
            finally
            {
                if (instances != null) foreach (var itm in instances) itm.Dispose();
            }
            return rows;
        }

        /// <summary>
        /// Bridge the MI async query (an IObservable&lt;CimInstance&gt;) to a Task that completes with all
        /// instances.  Lets several class queries overlap their WSMan round-trips without a thread each.
        /// A server-side operation timeout (<see cref="PerfmonQueryTimeout"/>) bounds a wedged provider so
        /// it can't hang the collection forever, and the subscription is disposed once the operation ends.
        /// </summary>
        private static Task<List<CimInstance>> QueryInstancesAsync(CimSession session, string query)
        {
            var tcs = new TaskCompletionSource<List<CimInstance>>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Not a 'using': keep the options alive for the whole operation, not just until this method
            // returns, in case MI reads them past Subscribe.  Disposed in the completion continuation below.
            var options = new CimOperationOptions { Timeout = PerfmonQueryTimeout };
            IObservable<CimInstance> op = session.QueryInstancesAsync(@"root\cimv2", "WQL", query, options);
            IDisposable subscription = op.Subscribe(new CimInstanceObserver(tcs));
            // Release the subscription and options once the operation finishes (completed, faulted, or timed out).
            _ = tcs.Task.ContinueWith(_ =>
            {
                subscription.Dispose();
                options.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return tcs.Task;
        }

        private sealed class CimInstanceObserver : IObserver<CimInstance>
        {
            private readonly List<CimInstance> results = new();
            private readonly TaskCompletionSource<List<CimInstance>> tcs;
            public CimInstanceObserver(TaskCompletionSource<List<CimInstance>> tcs) => this.tcs = tcs;
            public void OnNext(CimInstance value) => results.Add(value); // delivered sequentially per operation

            public void OnError(Exception error)
            {
                // On the error path the buffered instances are never handed to the consumer (it awaits the
                // faulted task), so nothing else can dispose them - do it here.  Only when we win the race to
                // complete the task, otherwise OnCompleted already handed ownership to the consumer.
                if (tcs.TrySetException(error))
                    foreach (var itm in results) itm.Dispose();
            }

            public void OnCompleted() => tcs.TrySetResult(results);
        }

        private static decimal ToDecimalOrZero(object value)
        {
            try { return value == null ? 0m : Convert.ToDecimal(value); }
            catch { return 0m; }
        }

        /// <summary>
        /// Resolve a perf class's counter metadata, cached for the life of the process (schema never
        /// changes).  A transient empty result is not cached, so a failed lookup is retried next time.
        /// </summary>
        private Dictionary<string, PerfmonCounterDiscovery.DiscoveredCounter> GetCachedPerfmonMetadata(CimSession session, string wmiClass)
        {
            var key = (computerName ?? string.Empty) + "|" + wmiClass;
            if (PerfmonMetadataCache.TryGetValue(key, out var cached)) return cached;
            var meta = PerfmonCounterDiscovery.GetCounterMetadata(session, computerName, wmiClass);
            if (meta.Count > 0) PerfmonMetadataCache[key] = meta;
            return meta;
        }

        private void AddPVDriverVersion(ref DataTable dtDrivers)
        {
            try
            {
                var PVVersion = PVDriverVersion();
                if (string.IsNullOrEmpty(PVVersion)) return;
                var rDriver = dtDrivers.NewRow();
                rDriver["DeviceID"] = "HKEY_LOCAL_MACHINE\\SOFTWARE\\Amazon\\PVDriver";
                rDriver["Manufacturer"] = "Amazon Inc.";
                rDriver["DriverProviderName"] = "Amazon Inc.";
                rDriver["DeviceName"] = "AWS PV Driver";
                rDriver["DriverVersion"] = PVVersion;
                dtDrivers.Rows.Add(rDriver);
            }
            catch (Exception ex)
            {
                LogError(ex, "Drivers", "Collect:AWSPVDriver");
            }
        }

        private const uint LOCAL_MACHINE = 2147483650;

        private void CollectProcessorWMI()
        {
            try
            {
                ProcessorName = GetProcessorName();
            }
            catch (Exception ex)
            {
                LogError(ex, "ServerExtraProperties", "Collect:Processor WMI");
            }
        }

        private string GetWindowsUpdateDefaultService()
        {
            using CimMethodParametersCollection CimParams = new()
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Services", CimFlags.In),
                CimMethodParameter.Create("sValueName", "DefaultService", CimFlags.In)
            };

            using var session = CimSession.Create(computerName, WMISessionOptions);
            using var results = session.InvokeMethod(new CimInstance("StdRegProv", @"root\default"), "GetStringValue", CimParams);

            return Convert.ToString(results.OutParameters["sValue"].Value);
        }

        private bool GetIsWindowsUpdateRegisteredWithAU()
        {
            using CimMethodParametersCollection CimParams = new()
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Services\7971F918-A847-4430-9279-4A52D1EFE18D", CimFlags.In),
                CimMethodParameter.Create("sValueName", "RegisteredWithAU", CimFlags.In)
            };

            using var session = CimSession.Create(computerName, WMISessionOptions);
            using var results = session.InvokeMethod(new CimInstance("StdRegProv", @"root\default"), "GetDWORDValue", CimParams);

            return Convert.ToUInt32(results.OutParameters["uValue"].Value) == 1;
        }

        private bool GetIsWindowsUpdateAllowMUUpdateService()
        {
            using CimMethodParametersCollection CimParams = new()
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", CimFlags.In),
                CimMethodParameter.Create("sValueName", "AllowMUUpdateService", CimFlags.In)
            };

            using var session = CimSession.Create(computerName, WMISessionOptions);
            using var results = session.InvokeMethod(new CimInstance("StdRegProv", @"root\default"), "GetDWORDValue", CimParams);

            return Convert.ToUInt32(results.OutParameters["uValue"].Value) == 1;
        }

        private string GetProcessorName()
        {
            using CimMethodParametersCollection CimParams = new()
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", CimFlags.In),
                CimMethodParameter.Create("sValueName", "ProcessorNameString", CimFlags.In)
            };

            using CimSession session = CimSession.Create(computerName, WMISessionOptions);
            using CimMethodResult results = session.InvokeMethod(new CimInstance("StdRegProv", @"root\default"), "GetStringValue", CimParams);

            return Convert.ToString(results.OutParameters["sValue"].Value);
        }

        private string PVDriverVersion()
        {
            using CimMethodParametersCollection CimParams = new()
            {
                CimMethodParameter.Create("hDefKey", LOCAL_MACHINE, CimFlags.In),
                CimMethodParameter.Create("sSubKeyName", @"SOFTWARE\Amazon\PVDriver", CimFlags.In),
                CimMethodParameter.Create("sValueName", "Version", CimFlags.In)
            };

            using CimSession session = CimSession.Create(computerName, WMISessionOptions);
            using CimMethodResult results = session.InvokeMethod(new CimInstance("StdRegProv", @"root\default"), "GetStringValue", CimParams);

            return Convert.ToString(results.OutParameters["sValue"].Value);
        }

        private void CollectDrivesWMI()
        {
            if (Data.Tables.Contains("Drives") || !OperatingSystem.IsWindows()) return;
            DataTable drives = new("Drives")
            {
                Columns =
                {
                    new DataColumn("Name", typeof(string)),
                    new DataColumn("Capacity", typeof(long)),
                    new DataColumn("FreeSpace", typeof(long)),
                    new DataColumn("Label", typeof(string))
                }
            };

            using CimSession session = CimSession.Create(computerName, WMISessionOptions);
            IEnumerable<CimInstance> results = session.QueryInstances(@"root\cimv2", "WQL", @"SELECT FreeSpace,Name,Capacity,Caption,Label FROM Win32_Volume WHERE DriveType=3 AND NOT Name LIKE '%?%'");

            foreach (CimInstance vol in results)
            {
                var rDrive = drives.NewRow();
                rDrive["FreeSpace"] = Convert.ToInt64(vol.CimInstanceProperties["FreeSpace"].Value);
                rDrive["Name"] = (string)vol.CimInstanceProperties["Name"].Value;
                rDrive["Capacity"] = Convert.ToInt64(vol.CimInstanceProperties["Capacity"].Value);
                rDrive["Label"] = (string)vol.CimInstanceProperties["Label"].Value;
                drives.Rows.Add(rDrive);
            }
            Data.Tables.Add(drives);
        }

        #endregion "WMI"
    }
}