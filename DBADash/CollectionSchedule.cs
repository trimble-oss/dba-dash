using DBADash;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADashService
{
    [JsonConverter(typeof(CollectionSchedulesJsonConverter))]
    public class CollectionSchedules : Dictionary<CollectionType, CollectionSchedule>
    {
        private const string every1min = "0 0/1 * * * ?";
        private const string every2min = "0 0/2 * * * ?";
        private const string every5min = "0 0/5 * * * ?";
        private const string hourly = "0 0 0/1 * * ?";
        private const string midnight = "0 0 0 * * ?";
        private const string elevenPm = "0 0 23 * * ?";
        private const string tenPm = "0 0 22 * * ?";
        private const string disabled = "";

        private static readonly CollectionSchedules collectionSchedules = new() {
                            {CollectionType.ServerProperties, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Databases, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.SysConfig, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Drives, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.DBFiles, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Backups, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.LogRestores, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.ServerExtraProperties, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.DBConfig, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Corruption, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.TraceFlags, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.DBTuningOptions, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.AzureDBServiceObjectives, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.LastGoodCheckDB, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Alerts, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.CustomChecks, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.DatabaseMirroring, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.Jobs, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.AzureDBResourceGovernance, new CollectionSchedule(){ Schedule = hourly } },
                            {CollectionType.ServerServices, new CollectionSchedule(){Schedule = hourly} },

                            {CollectionType.ObjectExecutionStats, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false } },
                            // Every 5 minutes rather than every minute: the read walks the plan cache, so its
                            // cost scales with the size of that cache.  Does nothing until a top N is
                            // configured for the connection.
                            {CollectionType.QueryStats, new CollectionSchedule(){ Schedule = every5min,RunOnServiceStart=false } },
                            {CollectionType.CPU, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.IOStats, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.Waits, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.AzureDBResourceStats, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.AzureDBElasticPoolResourceStats, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.SlowQueries, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            // Azure DB only, and only does anything where the database is an elastic job database (the jobs schema can be read).
                            // Every 2 minutes: elastic jobs are scheduled in minutes at the finest, and each collection reads what's changed.
                            {CollectionType.ElasticJobs, new CollectionSchedule(){ Schedule = every2min,RunOnServiceStart=false  } },
                            {CollectionType.PerformanceCounters, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false } },
                            {CollectionType.PerfmonCounters, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false } },
                            {CollectionType.JobHistory, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.RunningQueries, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.DatabasesHADR, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.AvailabilityGroups, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.AvailabilityReplicas, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            // Only runs on failover cluster instances.  On service start so that the Failover Cluster tab is available as soon as an instance is added
                            {CollectionType.FailoverCluster, new CollectionSchedule(){ Schedule = every1min } },
                            // Checks for a SQL Server start.  The event logs of the nodes are only read once for each start.  Separate to FailoverCluster so that a slow node can't delay it
                            {CollectionType.FailoverClusterNodeEvents, new CollectionSchedule(){ Schedule = every2min, RunOnServiceStart=false } },
                            // Checks for a SQL Server start.  The event logs of the server are only read once for each start
                            {CollectionType.RestartEvents, new CollectionSchedule(){ Schedule = every2min, RunOnServiceStart=false } },
                            {CollectionType.MemoryUsage, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.RunningJobs, new CollectionSchedule(){ Schedule = every1min,RunOnServiceStart=false  } },
                            {CollectionType.OSInfo, new CollectionSchedule(){ Schedule = every1min } },
                            {CollectionType.ResourceGovernorWorkloadGroups, new CollectionSchedule(){ Schedule = every1min, RunOnServiceStart=false }  },
                            {CollectionType.ResourceGovernorResourcePools, new CollectionSchedule(){ Schedule = every1min, RunOnServiceStart=false }  },
                    
                            /* Deadlocks default schedule is every 5 minutes, but also requires enablement for each instance */
                            {CollectionType.Deadlocks, new CollectionSchedule() {Schedule = every5min, RunOnServiceStart = false} },
                            {CollectionType.AGHealthEvents, new CollectionSchedule() {Schedule = every5min, RunOnServiceStart = false} },

                            {CollectionType.ServerPrincipals, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.ServerRoleMembers, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.ServerPermissions, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.DatabasePrincipals, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.DatabaseRoleMembers, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.DatabasePermissions, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.VLF, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.Drivers, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.OSLoadedModules, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.ResourceGovernorConfiguration, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.DatabaseQueryStoreOptions, new CollectionSchedule(){ Schedule = midnight } },
                            {CollectionType.IdentityColumns, new CollectionSchedule(){ Schedule = midnight} },
                            {CollectionType.DatabaseExtendedProperties, new CollectionSchedule(){ Schedule = midnight} },
                            {CollectionType.TLSCertificate, new CollectionSchedule(){ Schedule = midnight} },
                            {CollectionType.SecurityConfig, new CollectionSchedule(){ Schedule = midnight} },
                            {CollectionType.SchemaSnapshot, new CollectionSchedule(){Schedule=elevenPm} },
                            {CollectionType.AvailableProcs, new CollectionSchedule(){Schedule = elevenPm}},
                            {CollectionType.InstanceMetadata, new CollectionSchedule(){Schedule = tenPm}},

                            {CollectionType.TableSize, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            {CollectionType.FailedLogins, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Latch stats are for investigating latch contention - enable when needed.  every1min is the suggested schedule. */
                            {CollectionType.LatchStats, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Spinlock stats are for investigating spinlock contention - enable when needed.  every1min is the suggested schedule. */
                            {CollectionType.SpinlockStats, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Service Broker monitoring - enable where Service Broker is in use.  every5min is the suggested schedule. */
                            {CollectionType.ServiceBroker, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Missing index suggestions from the DMVs - enable to track what the workload wants over time.  every1hour is the suggested schedule. */
                            {CollectionType.MissingIndexes, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Index definitions, for duplicate and overlapping indexes - visits every database, so enable with care.  Daily is the suggested schedule. */
                            {CollectionType.IndexDefinitions, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },
                            /* Index usage, for unused indexes - one instance wide DMV, only changed rows sent.  Enable with IndexDefinitions.  every1hour is the suggested schedule. */
                            {CollectionType.IndexUsage, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = false} },

                            {CollectionType.ScheduleInfo, new CollectionSchedule() {Schedule = disabled, RunOnServiceStart = true} },
        };

        /// <summary>The schedule to use when deadlock collection is switched on.  Not a default - see above.</summary>
        public const string DeadlocksSchedule = every5min;

        public static readonly CollectionSchedules DefaultSchedules
               = collectionSchedules;

        public CollectionSchedules CombineWithDefault()
        {
            return Combine(DefaultSchedules, this);
        }

        public static CollectionSchedules Combine(CollectionSchedules baseSchedule, CollectionSchedules overrideSchedule)
        {
            var combined = new CollectionSchedules();
            if (overrideSchedule != null)
            {
                foreach (var s in overrideSchedule)
                {
                    combined.Add(s.Key, s.Value);
                }
            }
            foreach (var s in baseSchedule)
            {
                if (overrideSchedule == null || !overrideSchedule.ContainsKey(s.Key))
                {
                    combined.Add(s.Key, s.Value);
                }
            }
            return combined;
        }

        public Dictionary<string, CollectionType[]> GroupedBySchedule
        {
            get
            {
                return this
                    .Where(s => !string.IsNullOrEmpty(s.Value.NormalizedSchedule))
                    .GroupBy(s => s.Value.NormalizedSchedule)
                    .ToDictionary(g => g.Key, g => g.Select(s => s.Key).ToArray());
            }
        }

        public IEnumerable<CollectionType> OnServiceStartCollection
        {
            get => this.Where(s => s.Value.RunOnServiceStart).Select(s => s.Key);
        }
    }

    public class CollectionSchedule
    {
        public string Schedule;
        public bool RunOnServiceStart = true;

        private string _cachedSchedule;
        private string _cachedNormalizedSchedule;

        public string NormalizedSchedule
        {
            get
            {
                if (_cachedNormalizedSchedule == null || _cachedSchedule != Schedule)
                {
                    _cachedSchedule = Schedule;
                    _cachedNormalizedSchedule = CronParser.NormalizeCronExpression(Schedule);
                }
                return _cachedNormalizedSchedule;
            }
        }

        private static readonly CollectionSchedule importSchedule = new() { Schedule = "10" };
        public static readonly CollectionSchedule DefaultImportSchedule = importSchedule;
    }

    /// <summary>
    /// Serializes <see cref="CollectionSchedules"/> as a { "CollectionType": schedule } object, writing the
    /// current enum name for each key.  On read it maps legacy names to their current member (e.g. the
    /// renamed "DriversWMI" -> <see cref="CollectionType.Drivers"/>) so custom schedules saved before the
    /// rename still load, and quietly skips keys for collection types that no longer exist rather than
    /// failing the whole config load.
    /// </summary>
    public class CollectionSchedulesJsonConverter : JsonConverter<CollectionSchedules>
    {
        public override void WriteJson(JsonWriter writer, CollectionSchedules value, JsonSerializer serializer)
        {
            writer.WriteStartObject();
            foreach (var kvp in value)
            {
                writer.WritePropertyName(kvp.Key.ToString());
                serializer.Serialize(writer, kvp.Value);
            }
            writer.WriteEndObject();
        }

        public override CollectionSchedules ReadJson(JsonReader reader, Type objectType, CollectionSchedules existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null) return null;

            var result = existingValue ?? new CollectionSchedules();
            var jObject = JObject.Load(reader);
            foreach (var property in jObject.Properties())
            {
                if (!CollectionTypeLegacyNames.TryParse(property.Name, out var type))
                {
                    Log.Warning("Ignoring unknown collection type '{Type}' in custom schedule", property.Name);
                    continue;
                }
                result[type] = property.Value.ToObject<CollectionSchedule>(serializer);
            }
            return result;
        }
    }
}