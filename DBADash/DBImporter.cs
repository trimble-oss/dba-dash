using DBADash.Deadlocks;
using DBADash.EventLogs;
using DBADash.QueryStats;
using Microsoft.Data.SqlClient;
using Polly;
using Polly.Retry;
using Serilog;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash
{
    public class DBImporter
    {
        private readonly DataSet data;
        private readonly string connectionString;
        private static readonly ResiliencePipeline pipeline = CreatePipeline();
        private int? instanceID;
        private DateTime snapshotDate;
        private readonly int CommandTimeout;
        private readonly DBADashAgent importAgent;
        /// <summary>Tables that couldn't be imported - the runs of those collections are recorded as import failures</summary>
        private readonly HashSet<string> failedImports = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How long each table took to import and what it cost the repository - added to the collection runs</summary>
        private readonly List<ImportTableStats> importStats = new();
        /// <summary>
        /// Where the repository connections opened for the table being imported add their CPU and reads.  Null when not
        /// measuring - only with LogInternalPerformanceCounters on for the service that collected the data, as for collections.
        /// </summary>
        private CollectionRunMeter activeMeter;
        private bool measureImport;
        private DateTime importStartUtc;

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
                            1 => TimeSpan.FromSeconds(5),
                            _ => TimeSpan.FromSeconds(30)
                        };
                        return new ValueTask<TimeSpan?>(delay);
                    },
                    MaxRetryAttempts = 2,
                })
                .Build();
        }

        /// <summary>
        /// The collection runs as sent to this repository - with how the import of each went and what it cost.  A copy of the
        /// batch's table, which is shared with the other destinations.  Null until the runs have been sent.
        /// </summary>
        public DataTable ImportedCollectionRuns { get; private set; }

        public DBImporter(DataSet data, string connectionString, DBADashAgent importAgent, int commandTimeout = 60)
        {
            CommandTimeout = commandTimeout;
            this.importAgent = importAgent;
            this.data = data;
            UpdatePreviousImportErrors();
            UpgradeDS();
            this.connectionString = connectionString;
        }

        public async Task TestConnectionAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync();
        }

        // Adds error to Errors DataTable to be imported into CollectionErrorLog table later.
        private void LogError(string errorSource, Exception ex, string errorContext = "Import")
        {
            DataTable dtErrors;
            if (data.Tables.Contains("Errors"))
            {
                dtErrors = data.Tables["Errors"];
                if (dtErrors!.Columns.Count == 0)
                {
                    dtErrors.Columns.Add("ErrorSource");
                    dtErrors.Columns.Add("ErrorMessage");
                    dtErrors.Columns.Add("ErrorContext");
                }
                if (dtErrors.Columns.Count == 2)
                {
                    dtErrors.Columns.Add("ErrorContext");
                }
            }
            else
            {
                dtErrors = new DataTable("Errors");
                dtErrors.Columns.Add("ErrorSource");
                dtErrors.Columns.Add("ErrorMessage");
                dtErrors.Columns.Add("ErrorContext");
                data.Tables.Add(dtErrors);
            }

            Log.Error(ex, "Error from {ErrorContext} {ErrorSource}", errorContext, errorSource);
            var source = ImportErrorSource(errorSource);
            var rError = dtErrors.NewRow();
            rError["ErrorSource"] = source;
            rError["ErrorMessage"] = source == errorSource ? ex.ToString() : $"Importing {errorSource}: {ex}";
            rError["ErrorContext"] = errorContext;
            dtErrors.Rows.Add(rError);
        }

        /// <summary>
        /// The source an import error is logged against: the collection whose run the table belongs to
        /// (<see cref="CollectionRunsTable.GetImportTarget"/>) - JobSteps against Jobs, say - so the errors for a collection,
        /// and the Import Failed and Last Failure links from Collection Health, include its tables'.  Steps log against their
        /// collection, as the collector's do.  The table name otherwise, as for a batch without runs (an older service).
        /// </summary>
        private string ImportErrorSource(string tableName)
        {
            if (data.Tables[CollectionRunsTable.TableName] is not { Rows.Count: > 0 } runs) return tableName;
            var keys = runs.Rows.Cast<DataRow>()
                .Select(r => (Reference: r["Reference"] as string ?? "", Step: r["Step"] as string ?? ""))
                .ToList();
            bool HasRun((string Reference, string Step) run) => keys.Any(k =>
                k.Reference.Equals(run.Reference, StringComparison.OrdinalIgnoreCase) && k.Step.Equals(run.Step, StringComparison.OrdinalIgnoreCase));
            var target = CollectionRunsTable.GetImportTarget(tableName, HasRun);
            return HasRun(target) ? target.Reference : tableName;
        }

        private void UpdatePreviousImportErrors()
        {
            if (!data.Tables.Contains("Errors") || !data.Tables["Errors"]!.Columns.Contains("ErrorContext")) return;
            var dtErrors = data.Tables["Errors"];
            foreach (var row in dtErrors.Rows.Cast<DataRow>().Where(r => r.Field<string>("ErrorContext") == "Import"))
            {
                row["ErrorContext"] = "Import[Existing]";
            }
        }

        // handle schema changes between agent versions
        private void UpgradeDS()
        {
            // Sent as table-valued parameters, which bind by ordinal: an older collector's tables must have every column
            if (data.Tables.Contains(QueryStatsTables.QueryStatsTableName))
            {
                QueryStatsTables.AddMissingColumns(data.Tables[QueryStatsTables.QueryStatsTableName]!, QueryStatsTables.GetQueryStatsSchema());
            }
            if (data.Tables.Contains(QueryStatsTables.CollectionTableName))
            {
                QueryStatsTables.AddMissingColumns(data.Tables[QueryStatsTables.CollectionTableName]!, QueryStatsTables.GetCollectionSchema());
            }

            if (data.Tables.Contains("BlockingSnapshot"))
            {
                var bss = data.Tables["BlockingSnapshot"];
                if (!bss!.Columns.Contains("session_status"))
                {
                    bss.Columns.Add("session_status");
                }
                if (!bss.Columns.Contains("transaction_isolation_level"))
                {
                    bss.Columns.Add("transaction_isolation_level", typeof(short));
                }
            }
            if (data.Tables.Contains("DatabasesHADR"))
            {
                var dtDatabasesHADR = data.Tables["DatabasesHADR"];
                if (!dtDatabasesHADR!.Columns.Contains("replica_id"))
                {
                    dtDatabasesHADR.Columns.Add("replica_id", typeof(Guid));
                    dtDatabasesHADR.Columns.Add("group_id", typeof(Guid));
                    dtDatabasesHADR.Columns.Add("is_commit_participant", typeof(bool));
                    dtDatabasesHADR.Columns.Add("database_state", typeof(short));
                    dtDatabasesHADR.Columns.Add("is_local", typeof(bool));
                    dtDatabasesHADR.Columns.Add("secondary_lag_seconds", typeof(long));
                }

                if (!dtDatabasesHADR!.Columns.Contains("last_sent_time"))
                {
                    dtDatabasesHADR.Columns.Add("last_sent_time", typeof(DateTimeOffset));
                    dtDatabasesHADR.Columns.Add("last_received_time", typeof(DateTimeOffset));
                    dtDatabasesHADR.Columns.Add("last_hardened_time", typeof(DateTimeOffset));
                    dtDatabasesHADR.Columns.Add("last_redone_time", typeof(DateTimeOffset));
                    dtDatabasesHADR.Columns.Add("log_send_queue_size", typeof(long));
                    dtDatabasesHADR.Columns.Add("log_send_rate", typeof(long));
                    dtDatabasesHADR.Columns.Add("redo_queue_size", typeof(long));
                    dtDatabasesHADR.Columns.Add("redo_rate", typeof(long));
                    dtDatabasesHADR.Columns.Add("filestream_send_rate", typeof(long));
                    dtDatabasesHADR.Columns.Add("last_commit_time", typeof(DateTimeOffset));
                }
                if (!dtDatabasesHADR.Columns.Contains("database_name"))
                {
                    dtDatabasesHADR.Columns.Add("database_name", typeof(string));
                }
            }
            if (data.Tables.Contains("AvailabilityReplicas"))
            {
                var dtReplicas = data.Tables["AvailabilityReplicas"];
                if (!dtReplicas!.Columns.Contains("role"))
                {
                    dtReplicas.Columns.Add("is_local", typeof(bool));
                    dtReplicas.Columns.Add("role", typeof(byte));
                    dtReplicas.Columns.Add("operational_state", typeof(byte));
                    dtReplicas.Columns.Add("connected_state", typeof(byte));
                    dtReplicas.Columns.Add("recovery_health", typeof(byte));
                    dtReplicas.Columns.Add("synchronization_health", typeof(byte));
                }
            }
            if (data.Tables.Contains("Databases"))
            {
                var dtDB = data.Tables["Databases"];
                if (dtDB!.Columns["owner_sid"]!.DataType == typeof(string))
                {
                    var pos = dtDB.Columns["owner_sid"].Ordinal;
                    dtDB.Columns["owner_sid"].ColumnName = "owner_sid_string";
                    var newCol = dtDB.Columns.Add("owner_sid", typeof(byte[]));
                    foreach (DataRow r in dtDB.Rows)
                    {
                        r["owner_sid"] = Convert.FromBase64String((string)r["owner_sid_string"]);
                    }
                    dtDB.Columns.Remove("owner_sid_string");
                    newCol.SetOrdinal(pos);
                }
                if (!dtDB.Columns.Contains("is_ledger_on"))
                {
                    dtDB.Columns.Add("is_ledger_on", typeof(bool));
                }

                if (!dtDB.Columns.Contains("catalog_collation_type"))
                {
                    dtDB.Columns.Add("catalog_collation_type", typeof(int));
                    dtDB.Columns.Add("is_accelerated_database_recovery_on", typeof(bool));
                    dtDB.Columns.Add("is_change_feed_enabled", typeof(bool));
                    dtDB.Columns.Add("is_event_stream_enabled", typeof(bool));
                    dtDB.Columns.Add("is_memory_optimized_enabled", typeof(bool));
                    dtDB.Columns.Add("is_temporal_history_retention_enabled", typeof(bool));
                    dtDB.Columns.Add("is_optimized_locking_on", typeof(bool));
                }
                if (!dtDB.Columns.Contains("service_broker_guid"))
                {
                    dtDB.Columns.Add("service_broker_guid", typeof(Guid));
                }
                if (!dtDB.Columns.Contains("family_guid"))
                {
                    dtDB.Columns.Add("family_guid", typeof(Guid));
                }
            }
            if (data.Tables.Contains("Backups"))
            {
                var dtBackups = data.Tables["Backups"];
                if (dtBackups!.Columns.Contains("LastBackup"))
                {
                    dtBackups.Columns["LastBackup"]!.ColumnName = "backup_start_date";
                    dtBackups.Columns.Add("backup_finish_date", typeof(DateTime));
                    dtBackups.Columns.Add("backup_set_id", typeof(int));
                    dtBackups.Columns.Add("time_zone", typeof(short));
                    dtBackups.Columns.Add("backup_size", typeof(decimal));
                    dtBackups.Columns.Add("is_password_protected", typeof(bool));
                    dtBackups.Columns.Add("recovery_model", typeof(string));
                    dtBackups.Columns.Add("has_bulk_logged_data", typeof(bool));
                    dtBackups.Columns.Add("is_snapshot", typeof(bool));
                    dtBackups.Columns.Add("is_readonly", typeof(bool));
                    dtBackups.Columns.Add("is_single_uiser", typeof(bool));
                    dtBackups.Columns.Add("has_backup_checksums", typeof(bool));
                    dtBackups.Columns.Add("is_damaged", typeof(bool));
                    dtBackups.Columns.Add("has_incomplete_metadata", typeof(bool));
                    dtBackups.Columns.Add("is_force_offline", typeof(bool));
                    dtBackups.Columns.Add("is_copy_only", typeof(bool));
                    dtBackups.Columns.Add("database_guid", typeof(Guid));
                    dtBackups.Columns.Add("family_guid", typeof(Guid));
                    dtBackups.Columns.Add("compressed_backup_size", typeof(decimal));
                    dtBackups.Columns.Add("key_algorithm", typeof(string));
                    dtBackups.Columns.Add("encryptor_type", typeof(string));
                }
                if (!dtBackups.Columns.Contains("compression_algorithm"))
                {
                    dtBackups.Columns.Add("compression_algorithm", typeof(string));
                }
            }
            if (data.Tables.Contains("LogRestores"))
            {
                var dtLR = data.Tables["LogRestores"];
                if (!dtLR!.Columns.Contains("backup_time_zone"))
                {
                    dtLR.Columns.Add("backup_time_zone", typeof(short));
                }
            }
            if (data.Tables.Contains("SlowQueries"))
            {
                var dtSlowQueries = data.Tables["SlowQueries"];
                if (!dtSlowQueries!.Columns.Contains("session_id"))
                {
                    dtSlowQueries.Columns.Add("session_id", typeof(int));
                }
                if (!dtSlowQueries.Columns.Contains("context_info"))
                {
                    dtSlowQueries.Columns.Add("context_info", typeof(byte[]));
                }
                if (!dtSlowQueries.Columns.Contains("row_count"))
                {
                    dtSlowQueries.Columns.Add("row_count", typeof(long));
                }
                if (!dtSlowQueries!.Columns.Contains("session_resource_group_id"))
                {
                    dtSlowQueries.Columns.Add("session_resource_group_id", typeof(int));
                    dtSlowQueries.Columns.Add("session_resource_pool_id", typeof(int));
                }
            }

            if (data.Tables.Contains("RunningQueries"))
            {
                var dtRunningQueries = data.Tables["RunningQueries"];
                if (!dtRunningQueries!.Columns.Contains("login_time_utc"))
                {
                    dtRunningQueries.Columns.Add("login_time_utc", typeof(DateTime));
                }
                if (!dtRunningQueries.Columns.Contains("last_request_end_time_utc"))
                {
                    dtRunningQueries.Columns.Add("last_request_end_time_utc", typeof(DateTime));
                }
                if (!dtRunningQueries.Columns.Contains("context_info"))
                {
                    dtRunningQueries.Columns.Add("context_info", typeof(byte[]));
                }
                if (!dtRunningQueries.Columns.Contains("transaction_begin_time_utc"))
                {
                    dtRunningQueries.Columns.Add("transaction_begin_time_utc", typeof(DateTime));
                }
                if (!dtRunningQueries.Columns.Contains("is_implicit_transaction"))
                {
                    dtRunningQueries.Columns.Add("is_implicit_transaction", typeof(bool));
                }
                if (!dtRunningQueries.Columns.Contains("total_elapsed_time"))
                {
                    dtRunningQueries.Columns.Add("total_elapsed_time", typeof(int));
                    dtRunningQueries.Columns.Add("tempdb_alloc_page_count", typeof(long));
                    dtRunningQueries.Columns.Add("tempdb_dealloc_page_count", typeof(long));
                }
                if (!dtRunningQueries.Columns.Contains("task_wait_type_1"))
                {
                    dtRunningQueries.Columns.Add("task_wait_type_1", typeof(string));
                    dtRunningQueries.Columns.Add("task_wait_time_1", typeof(long));
                    dtRunningQueries.Columns.Add("task_wait_type_2", typeof(string));
                    dtRunningQueries.Columns.Add("task_wait_time_2", typeof(long));
                    dtRunningQueries.Columns.Add("task_wait_type_3", typeof(string));
                    dtRunningQueries.Columns.Add("task_wait_time_3", typeof(long));
                    dtRunningQueries.Columns.Add("dop", typeof(int));
                }
                if (!dtRunningQueries.Columns.Contains("group_id"))
                {
                    dtRunningQueries.Columns.Add("group_id", typeof(int));
                }
            }

            if (data.Tables.Contains("IdentityColumns"))
            {
                var dtIdentityColumns = data.Tables["IdentityColumns"];
                if (!dtIdentityColumns!.Columns.Contains("schema_name"))
                {
                    dtIdentityColumns.Columns.Add("schema_name", typeof(string));
                }
            }
            if (data.Tables.Contains("ServerPrincipals"))
            {
                var dtServerPrincipals = data.Tables["ServerPrincipals"];
                if (!dtServerPrincipals!.Columns.Contains("password_last_set_time"))
                {
                    dtServerPrincipals.Columns.Add("password_last_set_time", typeof(DateTime));
                }
            }
            if (data.Tables.Contains("Corruption"))
            {
                var dtCorruption = data.Tables["Corruption"];
                if (!dtCorruption!.Columns.Contains("CountOfRows"))
                {
                    dtCorruption.Columns.Add("CountOfRows", typeof(int));
                }
            }
            if (data.Tables.Contains("IOStats"))
            {
                var dtIOStats = data.Tables["IOStats"];
                if (!dtIOStats!.Columns.Contains("drive"))
                {
                    dtIOStats.Columns.Add("drive", typeof(char));
                    foreach (DataRow row in dtIOStats.Rows)
                    {
                        row["drive"] = "*";
                    }
                }
            }

            if (data.Tables.Contains("ServerProperties"))
            {
                var dtServerProperties = data.Tables["ServerProperties"];
                if (!dtServerProperties!.Columns.Contains("ProductMinorVersion")) // Check we haven't already processed table
                {
                    if (dtServerProperties.Columns.Contains("ProductMajorVersion")) // Remove old string columns
                    {
                        dtServerProperties.Columns.Remove("ProductMajorVersion");
                        dtServerProperties.Columns.Remove("ProductBuild");
                    }

                    dtServerProperties.Columns.Add("ProductMajorVersion", typeof(int));
                    dtServerProperties.Columns.Add("ProductMinorVersion", typeof(int));
                    dtServerProperties.Columns.Add("ProductBuild", typeof(int));
                    dtServerProperties.Columns.Add("ProductRevision", typeof(int));

                    foreach (DataRow row in dtServerProperties.Rows)
                    {
                        var sVersion = row["ProductVersion"] as string;
                        if (string.IsNullOrEmpty(sVersion)) continue;
                        try
                        {
                            var version = new Version(sVersion);
                            row["ProductMajorVersion"] = version.Major;
                            row["ProductMinorVersion"] = version.Minor;
                            row["ProductBuild"] = version.Build;
                            row["ProductRevision"] = version.Revision;
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Error parsing version info");
                        }
                    }
                }
            }
            if (data.Tables.Contains("ObjectExecutionStats") && !data.Tables["ObjectExecutionStats"]!.Columns.Contains("database_name"))
            {
                data.Tables["ObjectExecutionStats"].TableName = "ObjectExecutionStatsLegacy"; // Call ObjectExecutionStatsLegacy_Upd which will add the database_name column and call ObjectExecutionStats_Upd
            }
        }

        private static readonly FrozenSet<string> tablesToProcess =
        [
            "Databases", "Drives", "ServerProperties", "Backups", "AgentJobs", "LogRestores", "DBFiles", "DBConfig",
            "Corruption", "DatabasesHADR", "SysConfig", "OSInfo", "TraceFlags", "CPU", "Drivers",
            "BlockingSnapshot", "IOStats", "Waits", "OSLoadedModules", "DBTuningOptions", "AzureDBResourceStats",
            "AzureDBServiceObjectives", "AzureDBElasticPoolResourceStats", "SlowQueries",
            "SlowQueriesStats", "LastGoodCheckDB", "Alerts", "ObjectExecutionStats", "ServerPrincipals",
            "ServerRoleMembers", "ServerPermissions", "DatabasePrincipals", "DatabaseRoleMembers",
            "DatabasePermissions", "CustomChecks", "PerformanceCounters", "PerfmonCounters", "VLF", "DatabaseMirroring",
            "Jobs", "JobHistory", "AvailabilityReplicas", "AvailabilityGroups", "JobSteps",
            "DatabaseQueryStoreOptions", "ResourceGovernorConfiguration", "AzureDBResourceGovernance",
            "RunningQueries", "QueryText", "QueryPlans", "RunningQueryLiveProfiles", "InternalPerformanceCounters", "MemoryUsage",
            "SessionWaits", "IdentityColumns", "RunningJobs", "TableSize", "ServerServices","ObjectExecutionStatsLegacy",
            "AvailableProcs", "FailedLogins", "RunningQueriesCursors","ResourceGovernorWorkloadGroups", "ResourceGovernorResourcePools",
            "DatabaseExtendedProperties", "AGHealthEvents", "LatchStats", "SpinlockStats", TLSCertificateCollector.TableName
        ];

        private async Task UpdateOfflineAsync()
        {
            var agentRow = data.Tables["DBADash"]!.Rows[0];
            var collectAgent = GetAgent(agentRow);
            snapshotDate = (DateTime)agentRow["SnapshotDateUTC"];
            var dt = data.Tables["OfflineInstances"];
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("OfflineInstances_Add", cn) { CommandTimeout = CommandTimeout, CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync();
            if (dt.Rows.Count > 0)
            {
                cmd.Parameters.AddWithValue("OfflineInstances", dt);
            }

            cmd.Parameters.AddWithValue("CollectAgentID", collectAgent.GetDBADashAgentID(connectionString));
            cmd.Parameters.AddWithValue("ImportAgentID", importAgent.GetDBADashAgentID(connectionString));
            cmd.Parameters.AddWithValue("SnapshotDate", DateTime.UtcNow);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Schedule info is reported independently of a full instance snapshot (see ScheduleInfoReporter) -
        /// resolved/created by ConnectionID rather than requiring a pre-resolved InstanceID, since it must
        /// work even when the instance has never had a normal collection succeed (offline, or an Azure DB
        /// discovered on the fly).
        /// </summary>
        private async Task UpdateScheduleInfoAsync()
        {
            var agentRow = data.Tables["DBADash"]!.Rows[0];
            var collectAgent = GetAgent(agentRow);
            snapshotDate = (DateTime)agentRow["SnapshotDateUTC"];
            var connectionID = (string)agentRow["ConnectionID"];
            var dt = data.Tables["ScheduleInfo"];
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.ScheduleInfo_Upd", cn) { CommandTimeout = CommandTimeout, CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync();
            cmd.Parameters.AddWithValue("ConnectionID", connectionID);
            cmd.Parameters.AddWithValue("CollectAgentID", collectAgent.GetDBADashAgentID(connectionString));
            cmd.Parameters.AddWithValue("ImportAgentID", importAgent.GetDBADashAgentID(connectionString));
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            // A table-valued parameter is matched by column position, so a file from an older service that predates
            // temporary schedules needs the column adding before it fits the type.
            if (!dt.Columns.Contains("TemporaryUntil"))
            {
                dt.Columns.Add("TemporaryUntil", typeof(DateTime));
            }
            if (dt.Rows.Count > 0)
            {
                cmd.Parameters.AddWithValue("ScheduleInfo", dt);
            }
            // Not sent by older services - leave the instance's pause state alone rather than clearing it
            if (agentRow.Table.Columns.Contains("CollectionsPausedUntil"))
            {
                cmd.Parameters.AddWithValue("HasPauseInfo", true);
                cmd.Parameters.AddWithValue("CollectionsPausedUntil", agentRow["CollectionsPausedUntil"]);
            }
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Applies a "collection ran, nothing changed" heartbeat (see CollectionHeartbeatReporter) - resolved
        /// by ConnectionID like schedule info, and a no-op if the instance/reference hasn't collected before.
        /// </summary>
        private async Task UpdateCollectionDatesHeartbeatAsync()
        {
            var agentRow = data.Tables["DBADash"]!.Rows[0];
            snapshotDate = (DateTime)agentRow["SnapshotDateUTC"];
            var connectionID = (string)agentRow["ConnectionID"];
            var dt = data.Tables["CollectionDatesHeartbeat"];
            if (dt == null || dt.Rows.Count == 0) return;
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.CollectionDatesHeartbeat_Upd", cn) { CommandTimeout = CommandTimeout, CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync();
            cmd.Parameters.AddWithValue("ConnectionID", connectionID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            cmd.Parameters.AddWithValue("Heartbeat", dt);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// The service's own resource usage (see ServiceStatsReporter) - recorded against the service that took the samples,
        /// which for a file from S3 or a folder isn't the one importing it.
        /// </summary>
        private async Task UpdateServiceStatsAsync()
        {
            var dt = data.Tables[ServiceStatsSampler.TableName];
            if (dt == null || dt.Rows.Count == 0) return;
            var collectAgent = GetAgent(data.Tables["DBADash"]!.Rows[0]);
            // As UpdateInstanceAsync - the import agent's own registration when it's the same service
            var agentID = collectAgent.Equals(importAgent) ? importAgent.GetDBADashAgentID(connectionString) : collectAgent.GetDBADashAgentID(connectionString);
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.ServiceStats_Upd", cn) { CommandTimeout = CommandTimeout, CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync();
            cmd.Parameters.AddWithValue("DBADashAgentID", agentID);
            cmd.Parameters.AddWithValue("ServiceStats", dt);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        public async Task UpdateAsync()
        {
            if (data.DataSetName == "OfflineInstances")
            {
                await UpdateOfflineAsync();
                return;
            }
            if (data.DataSetName == "ScheduleInfo")
            {
                await UpdateScheduleInfoAsync();
                return;
            }
            if (data.DataSetName == "CollectionDatesHeartbeat")
            {
                await UpdateCollectionDatesHeartbeatAsync();
                return;
            }
            if (data.DataSetName == ServiceStatsSampler.DataSetName)
            {
                await UpdateServiceStatsAsync();
                return;
            }
            List<Exception> exceptions = new();
            var rInstance = data.Tables["DBADash"]?.Rows[0];
            // Imports from a folder or S3 bucket come from many connections - this one is the data's own
            using var logConnection = LogScope.Connection(rInstance?["ConnectionID"] as string);
            snapshotDate = (DateTime)rInstance!["SnapshotDateUTC"];
            importStartUtc = DateTime.UtcNow;
            measureImport = data.Tables[CollectionRunsTable.TableName] is { } runs && CollectionRunsTable.GetStoreDetail(runs);

            // we need to get the instanceID to continue further.  retry based on policy then exception will be thrown to catch higher up
            var instanceTimer = Stopwatch.StartNew();
            activeMeter = measureImport ? new CollectionRunMeter() : null;
            instanceID = await pipeline.ExecuteAsync(async token =>
            {
                try
                {
                    return await UpdateInstanceAsync(rInstance);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error updating instance");
                    throw;
                }
            });
            importStats.Add(new ImportTableStats("DBADash", instanceTimer.Elapsed.TotalMilliseconds, activeMeter?.CpuMs, activeMeter?.LogicalReads));
            activeMeter = null;

            var tablesInDataSet = new HashSet<string>(data.Tables
                .Cast<DataTable>()
                .Select(dt => dt.TableName));

            // Process Databases first as some collections will need the list of databases to be populated.
            if (tablesInDataSet.Contains("Databases"))
            {
                await TryUpdateAsync("Databases", exceptions);
            }
            foreach (var tableName in tablesInDataSet.Where(tableName => tableName != "Databases"))
            {
                if (tablesToProcess.Contains(tableName) || tableName.StartsWith("UserData."))
                {
                    await TryUpdateAsync(tableName, exceptions);
                }
            }

            // Process tables that are database schema snapshots
            const string snapshotPrefix = "Snapshot_";
            foreach (var tableName in tablesInDataSet.Where(t => t.StartsWith(snapshotPrefix)))
            {
                var databaseName = tableName[snapshotPrefix.Length..];
                await TryUpdateAsync(async _ => await UpdateSnapshotAsync(tableName, databaseName), tableName, exceptions);
            }
            await TryUpdateAsync(async _ => await UpdateServerExtraPropertiesAsync(), "ServerExtraProperties", exceptions);
            await TryUpdateAsync(async _ => await UpdateInstanceMetadata_Async(), "InstanceMetadata", exceptions);
            if (tablesInDataSet.Contains(DeadlockTables.DeadlocksTableName))
            {
                await TryUpdateAsync(async _ => await UpdateDeadlocksAsync(), DeadlockTables.DeadlocksTableName, exceptions);
            }
            if (tablesInDataSet.Contains(QueryStatsTables.CollectionTableName))
            {
                await TryUpdateAsync(async _ => await UpdateQueryStatsAsync(), QueryStatsTables.QueryStatsTableName, exceptions);
            }
            if (tablesInDataSet.Contains(ServiceBrokerTables.QueuesTableName))
            {
                await TryUpdateAsync(async _ => await UpdateServiceBrokerAsync(), CollectionType.ServiceBroker.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(FailoverClusterTables.ClusterTableName))
            {
                await TryUpdateAsync(async _ => await UpdateFailoverClusterAsync(), CollectionType.FailoverCluster.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(FailoverClusterTables.EventsTableName))
            {
                await TryUpdateAsync(async _ => await UpdateFailoverClusterEventsAsync(FailoverClusterTables.EventsTableName), FailoverClusterTables.EventsTableName, exceptions);
            }
            if (tablesInDataSet.Contains(FailoverClusterTables.NodeEventsTableName))
            {
                await TryUpdateAsync(async _ => await UpdateFailoverClusterEventsAsync(FailoverClusterTables.NodeEventsTableName), FailoverClusterTables.NodeEventsTableName, exceptions);
            }
            if (tablesInDataSet.Contains(RestartEventCollector.TableName))
            {
                await TryUpdateAsync(async _ => await UpdateRestartEventsAsync(), RestartEventCollector.TableName, exceptions);
            }
            if (tablesInDataSet.Contains(ElasticJobsTables.ExecutionsTableName))
            {
                await TryUpdateAsync(async _ => await UpdateElasticJobsAsync(), CollectionType.ElasticJobs.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(SecurityConfigTables.InstanceTableName))
            {
                await TryUpdateAsync(async _ => await UpdateSecurityConfigAsync(), CollectionType.SecurityConfig.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(MissingIndexTables.StatsTableName))
            {
                await TryUpdateAsync(async _ => await UpdateMissingIndexesAsync(data.Tables[MissingIndexTables.StatsTableName], data.Tables[MissingIndexTables.QueriesTableName],
                    instanceID!.Value, snapshotDate, connectionString, CommandTimeout, activeMeter), CollectionType.MissingIndexes.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(IndexDefinitionTables.DatabasesTableName))
            {
                await TryUpdateAsync(async _ => await UpdateIndexDefinitionsAsync(data.Tables[IndexDefinitionTables.DatabasesTableName], data.Tables[IndexDefinitionTables.IndexesTableName],
                    data.Tables[IndexDefinitionTables.ColumnsTableName], instanceID!.Value, snapshotDate, connectionString, CommandTimeout, activeMeter), CollectionType.IndexDefinitions.ToString(), exceptions);
            }
            if (tablesInDataSet.Contains(IndexUsageTables.CollectionTableName))
            {
                await TryUpdateAsync(async _ => await UpdateIndexUsageAsync(data.Tables[IndexUsageTables.CollectionTableName], data.Tables[IndexUsageTables.DatabasesTableName],
                    data.Tables[IndexUsageTables.UsageTableName], instanceID!.Value, snapshotDate, connectionString, CommandTimeout, activeMeter), CollectionType.IndexUsage.ToString(), exceptions);
            }

            // After everything else, so the runs of a collection whose data couldn't be imported are recorded as failures
            if (tablesInDataSet.Contains(CollectionRunsTable.TableName))
            {
                await TryUpdateAsync(async _ => await UpdateCollectionRunsAsync(), CollectionRunsTable.TableName, exceptions);
            }

            // After the data the checks read is imported.  A no-op unless the instance needs evaluating
            await TryUpdateAsync(async _ => await EvaluateSecurityChecksAsync(), "SecurityCheck", exceptions);

            // retry based on policy then let caller handle the exception

            await TryUpdateAsync(async _ => await InsertErrorsAsync(), "InsertErrors", exceptions);

            if (exceptions.Count > 0)
            {
                throw new AggregateException(exceptions);
            }
        }

        private async Task UpdateCollectionRunsAsync()
        {
            var shared = data.Tables[CollectionRunsTable.TableName];
            if (shared == null || shared.Rows.Count == 0) return;
            // A copy for this destination: the batch is imported into every destination, in parallel, from the same
            // DataSet - an import that failed here mustn't be recorded as failed in another repository, or the cost of
            // importing into this one overwrite another's while it's being sent.  Copy keeps the extended properties.
            var dt = shared.Copy();
            CollectionRunsTable.ApplyImport(dt, importStats, failedImports);
            ImportedCollectionRuns = dt;
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.CollectionRuns_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            cmd.Parameters.AddWithValue("CollectionRuns", dt);
            cmd.Parameters.AddWithValue("StoreDetail", CollectionRunsTable.GetStoreDetail(dt));
            // The lag recorded against each run: from the batch being handed to a destination to its import starting
            cmd.Parameters.AddWithValue("ImportStartDate", importStartUtc);
            cmd.Parameters.AddWithValue("SentDate", (object)CollectionRunsTable.GetSent(dt) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("BatchID", (object)CollectionRunsTable.GetBatchId(dt) ?? DBNull.Value);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        private async Task UpdateInstanceMetadata_Async()
        {
            if (!data.Tables.Contains("InstanceMetadata")) return;
            var metadataTable = data.Tables["InstanceMetadata"];
            if (metadataTable == null || metadataTable.Rows.Count == 0) return; // nothing to do
            var r = metadataTable.Rows[0];
            var metadata = r["Metadata"] as string;
            var provider = r["Provider"] as string;
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.InstanceMetadata_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            cmd.Parameters.AddWithValue("Metadata", metadata);
            cmd.Parameters.AddWithValue("Provider", provider);
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task UpdateSnapshotAsync(string tableName, string databaseName)
        {
            var dtSS = data.Tables[tableName];
            try
            {
                await using var cn = new SqlConnection(connectionString);
                await using var cmd = new SqlCommand("DDLSnapshot_Add", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
                await cn.OpenAsync();
                await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
                DateTime StartTime;
                DateTime EndTime;
                if (dtSS!.ExtendedProperties.ContainsKey("StartTime"))
                {
                    // legacy
                    StartTime = Convert.ToDateTime(dtSS.ExtendedProperties["StartTime"]);
                    EndTime = Convert.ToDateTime(dtSS.ExtendedProperties["EndTime"]);
                }
                else if (dtSS.ExtendedProperties.Contains("StartTimeBin"))
                {
                    StartTime = DateTime.FromBinary(long.Parse(((string)dtSS.ExtendedProperties["StartTimeBin"])!));
                    EndTime = DateTime.FromBinary(long.Parse(((string)dtSS.ExtendedProperties["EndTimeBin"])!));
                }
                else
                {
                    throw new Exception("Extended properties missing from schema snapshot");
                }
                var snapshotOptions = (string)dtSS.ExtendedProperties["SnapshotOptions"];
                var snapshotOptionsHash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(snapshotOptions!));
                cmd.Parameters.AddWithValue("ss", dtSS);
                cmd.Parameters.AddWithValue("InstanceID", instanceID);
                cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
                cmd.Parameters.AddWithValue("DB", databaseName);
                cmd.Parameters.AddWithValue("StartTime", StartTime);
                cmd.Parameters.AddWithValue("EndTime", EndTime);
                cmd.Parameters.AddWithValue("SnapshotOptions", snapshotOptions);
                cmd.Parameters.AddWithValue("SnapshotOptionsHash", snapshotOptionsHash);
                await cmd.ExecuteNonQueryWithTvpFallbackAsync();
            }
            catch (SqlException ex) when (ex.Number == 2627)
            {
                throw new Exception($"DDLSnapshot:{databaseName}. Primary key violation.  This can occur if you have a case sensitive database collation that contains tables, SPs or other database objects with names that are no longer unique with a case insensitive comparison.", ex);
            }
        }

        /// <summary>
        /// Imports the deadlock collection.
        ///
        /// <para>Special cased rather than driven by <see cref="tablesToProcess"/> because the header, the
        /// graph, the participants and the resources have to be written together: the children may only be
        /// inserted for the headers that survived dedup, which is known only inside the proc.  One call, one
        /// transaction, no ordering assumptions.</para>
        ///
        /// <para>Runs whenever the collection ran, including when it found nothing - the proc still advances
        /// the collection date, which is what stops a healthy instance with no deadlocks looking overdue.</para>
        /// </summary>
        private async Task UpdateDeadlocksAsync()
        {
            var dtDeadlocks = data.Tables[DeadlockTables.DeadlocksTableName];
            if (dtDeadlocks == null) return;

            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.Deadlocks_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            if (dtDeadlocks.Rows.Count > 0)
            {
                // Collected by an agent on an older signature version, the rows would be stored under it.
                var upgraded = DeadlockSignatureRecompute.UpgradeCollectedSignatures(dtDeadlocks);
                if (upgraded > 0)
                {
                    Log.Debug("Recomputed {Count} deadlock signature(s) collected under an older signature version", upgraded);
                }

                cmd.Parameters.AddWithValue("Deadlocks", dtDeadlocks);

                var dtProcesses = data.Tables[DeadlockTables.ProcessesTableName];
                if (dtProcesses is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue("DeadlockProcesses", dtProcesses);
                }
                var dtResources = data.Tables[DeadlockTables.ResourcesTableName];
                if (dtResources is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue("DeadlockResources", dtResources);
                }
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Imports the query stats collection: the deltas and the row describing the collection that produced
        /// them.
        ///
        /// <para>Special cased rather than driven by <see cref="tablesToProcess"/> because the two have to be
        /// written together.  The reports divide one by the other's covered time, so storing one without the
        /// other gets a window's rates wrong rather than leaving them incomplete - and the proc refuses a
        /// collection that overlaps one already stored, a decision that has to cover both.</para>
        ///
        /// <para>Keyed on the collection table, which is sent for every collection that ran, including one that
        /// found nothing or was skipped.</para>
        /// </summary>
        private async Task UpdateQueryStatsAsync()
        {
            var dtCollection = data.Tables[QueryStatsTables.CollectionTableName];
            if (dtCollection == null) return;

            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.QueryStats_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            if (dtCollection.Rows.Count > 0)
            {
                cmd.Parameters.AddWithValue("QueryStatsCollection", dtCollection);
            }
            var dtQueryStats = data.Tables[QueryStatsTables.QueryStatsTableName];
            if (dtQueryStats is { Rows.Count: > 0 })
            {
                cmd.Parameters.AddWithValue("QueryStats", dtQueryStats);
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Imports the MissingIndexes collection: the suggestions and, on SQL 2019 and later, the queries that wanted them,
        /// written together by dbo.MissingIndexStats_Upd.  The statistics are cumulative since the instance started and
        /// are diffed in the repository against the previous collection.
        ///
        /// <para>Keyed on the suggestions table, sent for every collection that ran - empty where the instance has none,
        /// which still marks what was there before as no longer suggested and advances the collection date.</para>
        /// </summary>
        public static async Task UpdateMissingIndexesAsync(DataTable stats, DataTable queries, int instanceID, DateTime snapshotDate,
            string connectionString, int commandTimeout = 60, CollectionRunMeter meter = null)
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.MissingIndexStats_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = commandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, meter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            if (stats is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(MissingIndexTables.StatsTableName, stats);
            if (queries is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(MissingIndexTables.QueriesTableName, queries);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Imports the IndexUsage collection, written together by dbo.IndexUsage_Upd: when it ran, the databases collected, and
        /// the usage of the indexes that changed.  The counters are cumulative, so the import diffs them.
        /// </summary>
        public static async Task UpdateIndexUsageAsync(DataTable collection, DataTable databases, DataTable usage, int instanceID, DateTime snapshotDate,
            string connectionString, int commandTimeout = 60, CollectionRunMeter meter = null)
        {
            await using var cn = new SqlConnection(connectionString);
            // Every row on the first collection of a busy instance - longer than the usual import
            await using var cmd = new SqlCommand("dbo.IndexUsage_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Math.Max(commandTimeout, 300) };
            await cn.OpenAsync();
            await using var usageMeasurement = await SessionUsageMeasurement.StartAsync(cn, meter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            cmd.Parameters.AddWithValue(IndexUsageTables.CollectionTableName, collection);
            if (databases is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(IndexUsageTables.DatabasesTableName, databases);
            if (usage is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(IndexUsageTables.UsageTableName, usage);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Imports the IndexDefinitions collection, written together by dbo.IndexDefinitions_Upd: how each database visited went,
        /// and the indexes and their columns of the databases whose definitions changed.  Keyed on the databases table, sent
        /// for every collection that ran.
        /// </summary>
        public static async Task UpdateIndexDefinitionsAsync(DataTable databases, DataTable indexes, DataTable columns, int instanceID, DateTime snapshotDate,
            string connectionString, int commandTimeout = 60, CollectionRunMeter meter = null)
        {
            await using var cn = new SqlConnection(connectionString);
            // Tens of thousands of indexes on a busy instance - longer than the usual import
            await using var cmd = new SqlCommand("dbo.IndexDefinitions_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Math.Max(commandTimeout, 300) };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, meter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            if (databases is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(IndexDefinitionTables.DatabasesTableName, databases);
            if (indexes is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(IndexDefinitionTables.IndexesTableName, indexes);
            if (columns is { Rows.Count: > 0 }) cmd.Parameters.AddWithValue(IndexDefinitionTables.ColumnsTableName, columns);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Imports the Service Broker collection.
        ///
        /// <para>Special cased rather than driven by <see cref="tablesToProcess"/> because the tables describe one
        /// snapshot and are written together: each replaces the current state for the instance, and the counters are
        /// diffed against the previous snapshot alongside the queue depths they are charted with.</para>
        ///
        /// <para>Keyed on the queues table, which is sent for every collection that ran - empty where there are no
        /// user queues, which still clears what was there before and advances the collection date.
        /// DatabaseNames is sent only when a visit failed; those databases keep their last collected state.</para>
        /// </summary>
        private async Task UpdateServiceBrokerAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.ServiceBroker_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            foreach (var tableName in ServiceBrokerTables.TableNames)
            {
                var dt = data.Tables[tableName];
                if (dt is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue(tableName, dt);
                }
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Failover cluster instance, sent to dbo.FailoverCluster_Upd together as the tables describe one snapshot.  Keyed on the cluster table,
        /// which has a row for every collection that ran.  The others are only sent where they have rows: a table-valued parameter that isn't
        /// supplied is empty, which clears what was there before.
        /// </summary>
        private async Task UpdateFailoverClusterAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.FailoverCluster_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            foreach (var tableName in FailoverClusterTables.TableNames)
            {
                var dt = data.Tables[tableName];
                if (dt is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue(tableName, dt);
                }
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Events from the failover cluster diagnostics log, or the System log of the nodes.  Only the second is a collection of its own with a collection date.
        /// </summary>
        private async Task UpdateFailoverClusterEventsAsync(string tableName)
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
            if (data.Tables[tableName] is { Rows.Count: > 0 } dt) cmd.Parameters.AddWithValue("FailoverClusterEvents", dt);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            if (tableName == FailoverClusterTables.NodeEventsTableName)
            {
                cmd.Parameters.AddWithValue("Reference", tableName);
                cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            }
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>Events around the last start of SQL Server.  Most collections don't have any, and only update the collection date.</summary>
        private async Task UpdateRestartEventsAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.RestartEvents_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
            if (data.Tables[RestartEventCollector.TableName] is { Rows.Count: > 0 } dt) cmd.Parameters.AddWithValue("RestartEvents", dt);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Security configuration, sent to SecurityCheck.SecurityConfig_Upd together - each table replaces the instance's current state.  Keyed on the
        /// instance table, which has a row for every collection that ran.  The others are only sent where they have rows: a table-valued
        /// parameter that isn't supplied is empty, which clears what was there before.
        /// </summary>
        private async Task UpdateSecurityConfigAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("SecurityCheck.SecurityConfig_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            foreach (var tableName in SecurityConfigTables.TableNames)
            {
                var dt = data.Tables[tableName];
                if (dt is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue(tableName, dt);
                }
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        /// <summary>
        /// Evaluates the security health check for the instance (SecurityCheck.Results_Upd), so it's done as the data arrives rather than when
        /// someone opens the Summary tab.  Results_Upd returns straight away unless the instance needs it: data the checks read has been
        /// imported since it was last evaluated, its configuration has changed, the repository has been upgraded, or it's been 24hrs.
        /// </summary>
        private async Task EvaluateSecurityChecksAsync()
        {
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceID);
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("SecurityCheck.Results_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            cmd.Parameters.Add(new SqlParameter("@InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Elastic job definitions and executions, sent to dbo.ElasticJobs_Upd together.  Keyed on the executions table, which is sent for
        /// every collection that ran.  The definitions (jobs, steps, target group members) are only sent when they've changed: without the
        /// jobs table they're left as they are.  With it, an empty one marks every job deleted.
        /// </summary>
        private async Task UpdateElasticJobsAsync()
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("dbo.ElasticJobs_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);

            // A table-valued parameter that isn't supplied defaults to an empty table, so only send what we have.
            foreach (var tableName in ElasticJobsTables.TableNames)
            {
                var dt = data.Tables[tableName];
                if (dt is { Rows.Count: > 0 })
                {
                    cmd.Parameters.AddWithValue(tableName, dt);
                }
            }

            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            cmd.Parameters.AddWithValue("DefinitionsIncluded", data.Tables.Contains(ElasticJobsTables.JobsTableName));
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        private async Task UpdateServerExtraPropertiesAsync()
        {
            if (data.Tables.Contains("ServerExtraProperties") && data.Tables["ServerExtraProperties"]!.Rows.Count == 1)
            {
                var r = data.Tables["ServerExtraProperties"].Rows[0];
                await using var cn = new SqlConnection(connectionString);
                await using var cmd = new SqlCommand("ServerExtraProperties_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };

                await cn.OpenAsync();
                await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
                cmd.Parameters.AddWithValue("InstanceID", instanceID);
                cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
                cmd.Parameters.AddWithValue("ActivePowerPlanGUID", r["ActivePowerPlanGUID"]);
                cmd.Parameters.AddWithValue("ActivePowerPlan", r["ActivePowerPlan"]);
                cmd.Parameters.AddWithValue("ProcessorNameString", r["ProcessorNameString"]);
                cmd.Parameters.AddWithValue("SystemManufacturer", r["SystemManufacturer"]);
                cmd.Parameters.AddWithValue("SystemProductName", r["SystemProductName"]);
                cmd.Parameters.AddWithValue("IsAgentRunning", r["IsAgentRunning"]);
                cmd.Parameters.AddWithValue("InstantFileInitializationEnabled", r["InstantFileInitializationEnabled"]);
                cmd.Parameters.AddWithValue("OfflineSchedulers", r["OfflineSchedulers"]);
                cmd.Parameters.AddWithValue("ResourceGovernorEnabled", r["ResourceGovernorEnabled"]);
                if (r.Table.Columns.Contains("WindowsRelease"))
                { // older version of the agent.  no longer collected here
                    cmd.Parameters.AddWithValue("WindowsRelease", r["WindowsRelease"]);
                    cmd.Parameters.AddWithValue("WindowsSP", r["WindowsServicePackLevel"]);
                    cmd.Parameters.AddWithValue("WindowsSKU", r["WindowsSKU"]);
                }
                cmd.Parameters.AddWithValue("LastMemoryDump", r["LastMemoryDump"]);
                cmd.Parameters.AddWithValue("MemoryDumpCount", r["MemoryDumpCount"]);
                cmd.Parameters.AddWithValue("WindowsCaption", r["WindowsCaption"]);
                if (r.Table.Columns.Contains("DBMailStatus")) // Backward compatibility with older agent versions
                {
                    cmd.Parameters.AddWithValue("DBMailStatus", r["DBMailStatus"]);
                }
                if (r.Table.Columns.Contains("IsWindowsUpdate"))
                {
                    cmd.Parameters.AddWithValue("IsWindowsUpdate", r["IsWindowsUpdate"]);
                }
                await cmd.ExecuteNonQueryAsync();
            }
        }

        private async Task TryUpdateAsync(string tableName, List<Exception> exceptions)
        {
            await TryUpdateAsync(async _ => await UpdateAsync(tableName), tableName, exceptions);
        }

        /// <summary>
        /// Runs action with retry logic.  Exceptions are handled and added to exceptions
        /// </summary>
        /// <param name="action"></param>
        /// <param name="tableName">Table associated with collection being imported</param>
        /// <param name="exceptions">Exception list to append to</param>
        /// <returns></returns>
        private async Task TryUpdateAsync(Func<CancellationToken, ValueTask> action, string tableName, ICollection<Exception> exceptions)
        {
            var exceptionCount = exceptions.Count;
            var timer = Stopwatch.StartNew();
            activeMeter = measureImport ? new CollectionRunMeter() : null;
            try
            {
                await TryUpdateCoreAsync(action, tableName, exceptions);
            }
            finally
            {
                importStats.Add(new ImportTableStats(tableName, timer.Elapsed.TotalMilliseconds, activeMeter?.CpuMs, activeMeter?.LogicalReads));
                activeMeter = null;
                if (exceptions.Count > exceptionCount)
                {
                    failedImports.Add(tableName);
                }
            }
        }

        private async Task TryUpdateCoreAsync(Func<CancellationToken, ValueTask> action, string tableName, ICollection<Exception> exceptions)
        {
            List<Exception> retryErrors = new();
            try
            {
                await pipeline.ExecuteAsync(async _ =>
                {
                    try
                    {
                        await action(CancellationToken.None);
                    }
                    catch (SqlException ex) when (ex.Number == 2812 && tableName.StartsWith("UserData."))
                    {
                        var ex2 = new Exception(
                            "Warning: The stored procedure for custom collection not found.  Please create the stored procedure. ",
                            ex);
                        LogError(tableName, ex2);
                        exceptions.Add(ex2);
                        // Exception handled, skipping re-try logic
                    }
                    catch (SqlException ex) when (ex.Number == 349 && tableName.StartsWith("UserData."))
                    {
                        var ex2 = new Exception(
                            "Warning: The stored procedure for custom collection does not have the required parameters.  Please update the stored procedure. ",
                            ex);
                        LogError(tableName, ex2);
                        exceptions.Add(ex2);
                        // Exception handled, skipping re-try logic
                    }
                    catch (SqlException ex) when (ex.Number == 500 && tableName.StartsWith("UserData."))
                    {
                        var ex2 = new Exception(
                            "Warning: The associated used defined table type for the custom collection does not have the correct number of columns. ",
                            ex);
                        LogError(tableName, ex2);
                        exceptions.Add(ex2);
                        // Exception handled, skipping re-try logic
                    }
                    catch (Exception ex)
                    {
                        if (Utility.ShouldRetry(ex))
                        {
                            Log.Warning(ex, "Error importing {TableName}.", tableName);
                            retryErrors.Add(ex); // Add to retryErrors so we can capture all the errors when logging to DB (The first exception in particular could be useful)
                            throw; // Exception is re-thrown for Polly pipeline to retry
                        }
                        LogError(tableName, ex);
                        exceptions.Add(ex);
                    }
                });
                if (retryErrors.Count > 0) // Import succeeded after retry.  We don't add to exceptions as this is considered a successful import if it succeeds after a retry.
                {
                    LogError(tableName, new AggregateException($"{tableName} collection succeeded after {retryErrors.Count} failed attempts", retryErrors), "Import[Retry]");
                }
            }
            catch (Exception ex)
            {
                if (!retryErrors.Contains(ex))
                {
                    retryErrors.Add(ex);
                }
                var aggEx = new AggregateException($"{tableName} collection import failed after {retryErrors.Count} attempts", retryErrors);
                exceptions.Add(aggEx);
                LogError(tableName, aggEx);
            }
        }

        private async Task UpdateAsync(string tableName)
        {
            var dt = data.Tables[tableName];
            if (dt == null) return;
            await UpdateCollectionAsync(dt, instanceID, snapshotDate, connectionString, CommandTimeout, activeMeter);
        }

        public static async Task UpdateCollectionAsync(DataTable dt, int? instanceID, DateTime snapshotDate, string connectionString, int timeOut = 30, CollectionRunMeter meter = null)
        {
            var tableName = dt.TableName;
            var procName = (tableName.StartsWith("UserData.") ? "" : "dbo.") + tableName + "_Upd";
            var paramName = tableName.Replace("UserData.", "");
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand(procName, cn) { CommandTimeout = timeOut, CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, meter);
            if (dt.Rows.Count > 0)
            {
                cmd.Parameters.AddWithValue(paramName, dt);
            }
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            if (tableName.StartsWith("UserData."))
            {
                // A custom collection's type is the user's own: a column count that doesn't match is reported for them to fix (TryUpdateCoreAsync)
                await cmd.ExecuteNonQueryAsync();
            }
            else
            {
                await cmd.ExecuteNonQueryWithTvpFallbackAsync();
            }
        }

        public async Task InsertErrorsAsync()
        {
            await InsertErrorsAsync(connectionString, instanceID, snapshotDate, data, CommandTimeout);
        }

        public static async Task InsertErrorsAsync(string connectionString, int? instanceID, DateTime SnapshotDate, DataSet ds, int commandTimeout)
        {
            if (!ds.Tables.Contains("Errors") || ds.Tables["Errors"]!.Rows.Count <= 0) return;
            var dt = ds.Tables["Errors"];
            await InsertErrorsAsync(connectionString, instanceID, SnapshotDate, dt, commandTimeout);
        }

        public static async Task InsertErrorsAsync(string connectionString, int? instanceID, DateTime SnapshotDate, DataTable dt,
            int commandTimeout = 30)
        {
            if (dt.Rows.Count == 0) return;
            if (dt.Columns.Count == 2)
            {
                dt.Columns.Add("ErrorContext");
            }

            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("CollectionErrorLog_Add", cn)
            { CommandType = CommandType.StoredProcedure, CommandTimeout = commandTimeout };

            await cn.OpenAsync();

            cmd.Parameters.AddWithValue("Errors", dt);
            if (instanceID == null)
            {
                cmd.Parameters.AddWithValue("InstanceID", DBNull.Value);
            }
            else
            {
                cmd.Parameters.AddWithValue("InstanceID", instanceID);
            }
            cmd.Parameters.AddWithValue("ErrorDate", SnapshotDate);
            await cmd.ExecuteNonQueryWithTvpFallbackAsync();
        }

        private static DBADashAgent GetAgent(DataRow row)
        {
            return new DBADashAgent()
            {
                AgentHostName = (string)row["AgentHostName"],
                AgentVersion = (string)row["AgentVersion"],
                AgentPath = row.Table.Columns.Contains("AgentPath") ? (string)row["AgentPath"] : "",
                AgentServiceName = row.Table.Columns.Contains("AgentServiceName") ? (string)row["AgentServiceName"] : "{DBADashService}",
                ServiceSQSQueueUrl = row.Table.Columns.Contains("ServiceSQSQueueUrl") && row["ServiceSQSQueueUrl"] != DBNull.Value ? (string)row["ServiceSQSQueueUrl"] : null,
                S3Path = row.Table.Columns.Contains("S3Path") && row["S3Path"] != DBNull.Value ? (string)row["S3Path"] : null,
                MessagingEnabled = row.Table.Columns.Contains("MessagingEnabled") && row["MessagingEnabled"] != DBNull.Value && (bool)row["MessagingEnabled"],
                KillSessionEnabled = row.Table.Columns.Contains("KillSessionEnabled") && row["KillSessionEnabled"] != DBNull.Value && (bool)row["KillSessionEnabled"],
                PlanForcingEnabled = row.Table.Columns.Contains("PlanForcingEnabled") && row["PlanForcingEnabled"] != DBNull.Value && (bool)row["PlanForcingEnabled"],
                AdhocXEMaxDurationSeconds = row.Table.Columns.Contains("AdhocXEMaxDurationSeconds") && row["AdhocXEMaxDurationSeconds"] != DBNull.Value
                    ? (int)row["AdhocXEMaxDurationSeconds"]
                    : CollectionConfig.DefaultAdhocXEMaxDurationSeconds,
                AllowedScriptsCSV = row.Table.Columns.Contains("AllowedScripts") && row["AllowedScripts"] != DBNull.Value ? (string)row["AllowedScripts"] : string.Empty,
                AllowedCustomProcsCSV = row.Table.Columns.Contains("AllowedCustomProcs") && row["AllowedCustomProcs"] != DBNull.Value ? (string)row["AllowedCustomProcs"] : string.Empty,
                ManageXESessions = row.Table.Columns.Contains("ManageXESessions") && row["ManageXESessions"] != DBNull.Value ? (string)row["ManageXESessions"] : null,
                WatchXESessions = row.Table.Columns.Contains("WatchXESessions") && row["WatchXESessions"] != DBNull.Value ? (string)row["WatchXESessions"] : null,
                AdhocXEEnabled = row.Table.Columns.Contains("AdhocXEEnabled") && row["AdhocXEEnabled"] != DBNull.Value && (bool)row["AdhocXEEnabled"],
                ScheduleChangesEnabled = row.Table.Columns.Contains("ScheduleChangesEnabled") && row["ScheduleChangesEnabled"] != DBNull.Value && (bool)row["ScheduleChangesEnabled"],
                ConnectionChangesEnabled = row.Table.Columns.Contains("ConnectionChangesEnabled") && row["ConnectionChangesEnabled"] != DBNull.Value && (bool)row["ConnectionChangesEnabled"],
                PublicKey = row.Table.Columns.Contains("PublicKey") && row["PublicKey"] != DBNull.Value ? (string)row["PublicKey"] : null,
                PublicKeyCreatedUtc = row.Table.Columns.Contains("PublicKeyCreated") && row["PublicKeyCreated"] != DBNull.Value ? DateTime.SpecifyKind((DateTime)row["PublicKeyCreated"], DateTimeKind.Utc) : null
            };
        }

        private async Task<int> UpdateInstanceAsync(DataRow rInstance)
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand("Instance_Upd", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };

            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, activeMeter);
            var connectionID = (string)rInstance["ConnectionID"];
            cmd.Parameters.AddWithValue("ConnectionID", connectionID);
            cmd.Parameters.AddWithValue("Instance", (string)rInstance["Instance"]);
            cmd.Parameters.AddWithValue("SnapshotDate", (DateTime)rInstance["SnapshotDateUTC"]);

            var importAgentID = importAgent.GetDBADashAgentID(connectionString);
            var collectAgent = GetAgent(rInstance);
            var collectAgentID = collectAgent.Equals(importAgent) ? importAgentID : collectAgent.GetDBADashAgentID(connectionString);

            cmd.Parameters.AddWithValue("CollectAgentID", collectAgentID);
            cmd.Parameters.AddWithValue("ImportAgentID", importAgentID);
            if (rInstance.Table.Columns.Contains("host_platform"))
            {
                cmd.Parameters.AddWithValue("HostPlatform", rInstance["host_platform"]);
                cmd.Parameters.AddWithValue("HostDistribution", rInstance["host_distribution"]);
                cmd.Parameters.AddWithValue("HostRelease", rInstance["host_release"]);
                cmd.Parameters.AddWithValue("HostServicePackLevel", rInstance["host_service_pack_level"]);
                cmd.Parameters.AddWithValue("HostSKU", rInstance["host_sku"]);
                cmd.Parameters.AddWithValue("OSLanguageVersion", rInstance["os_language_version"]);
            }
            cmd.Parameters.AddWithValue("EditionID", (long)rInstance["EditionID"]);
            if (rInstance.Table.Columns.Contains("UTCOffset"))
            {
                cmd.Parameters.AddWithValue("UTCOffset", Convert.ToInt32(rInstance["UTCOffset"]));
            }
            if (rInstance.Table.Columns.Contains("contained_availability_group_id"))
            {
                cmd.Parameters.AddWithValue("contained_availability_group_id", rInstance["contained_availability_group_id"]);
                cmd.Parameters.AddWithValue("contained_availability_group_name", rInstance["contained_availability_group_name"]);
            }
            if (rInstance.Table.Columns.Contains("EngineEdition"))
            {
                cmd.Parameters.AddWithValue("EngineEdition", rInstance["EngineEdition"]);
            }
            if (rInstance.Table.Columns.Contains("IsRDS"))
            {
                cmd.Parameters.AddWithValue("IsRDS", rInstance["IsRDS"]);
            }
            if (rInstance.Table.Columns.Contains("IsReadOnlyReplica"))
            {
                cmd.Parameters.AddWithValue("IsReadOnlyReplica", rInstance["IsReadOnlyReplica"]);
            }
            var pInstanceID = cmd.Parameters.Add(new SqlParameter("InstanceID", SqlDbType.Int) { Direction = ParameterDirection.Output });
            var pIsActive = cmd.Parameters.Add(new SqlParameter("IsActive", SqlDbType.Bit) { Direction = ParameterDirection.Output });
            await cmd.ExecuteNonQueryAsync();
            if (!(bool)pIsActive.Value)
            {
                Log.Warning("Connection {ConnectionID} is marked deleted in the repository database.  Remove the connection from the service config tool and restart the service or use the recycle bin folder to restore the instance.", connectionID);
            }
            return (int)pInstanceID.Value;
        }
    }
}
