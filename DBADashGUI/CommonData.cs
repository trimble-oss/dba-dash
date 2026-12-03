using DBADash;
using DBADashGUI.CommunityTools;
using DBADashGUI.CustomReports;
using DBADashGUI.Performance;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace DBADashGUI
{
    internal static class CommonData
    {
        public static DataTable Instances;
        public static HashSet<int> HasInstanceMetadata;

        private static readonly MemoryCache cache = MemoryCache.Default;
        internal static readonly string[] databaseNameParams = new string[] { "@DB", "@DBName", "@DatabaseName", "@Database", "@database_name", "db_name" };

        /// <summary>Most levels of tag grouping dbo.Instances_Get supports (@GroupByTag, @GroupByTag2, @GroupByTag3)</summary>
        public const int MaxGroupByTagLevels = 3;

        public static async Task UpdateInstancesListAsync(string tagIDs = "", bool? Active = true, bool? azureDB = null, string searchString = "", IReadOnlyList<string> groupByTags = null, CancellationToken token = default)
        {
            Instances = await GetInstancesAsync(tagIDs, Active, azureDB, searchString, groupByTags, token);
            DBADashContext.HiddenInstanceIDs = Instances.Rows.Cast<DataRow>().Where(r => !r.Field<bool>("ShowInSummary")).Select(r => r.Field<int>("InstanceID")).ToHashSet();
            HasInstanceMetadata = Instances.Rows.Cast<DataRow>().Where(r => r.Field<bool>("HasInstanceMetadata")).Select(r => r.Field<int>("InstanceID")).ToHashSet();
        }

        public static async Task<DataTable> GetElasticPoolsAsync(CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand(@"dbo.AzureDBElasticPool_Get", cn) { CommandType = CommandType.StoredProcedure };
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            DataTable dt = new();
            dt.Load(rdr);
            return dt;
        }

        public static async Task<DataTable> GetInstancesAsync(string tagIDs = "", bool? Active = true, bool? azureDB = null, string searchString = "", IReadOnlyList<string> groupByTags = null, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand(@"dbo.Instances_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddStringIfNotNullOrEmpty("TagIDs", tagIDs);
            cmd.Parameters.AddWithNullableValue("IsActive", Active);
            cmd.Parameters.AddWithNullableValue("IsAzure", azureDB);
            cmd.Parameters.AddStringIfNotNullOrEmpty("SearchString", searchString);
            if (groupByTags != null)
            {
                for (var i = 0; i < groupByTags.Count && i < MaxGroupByTagLevels; i++)
                {
                    cmd.Parameters.AddStringIfNotNullOrEmpty(i == 0 ? "GroupByTag" : "GroupByTag" + (i + 1), groupByTags[i]);
                }
            }
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            DataTable dt = new();
            dt.Load(rdr);
            return dt;
        }

        public static async Task<List<DatabaseInfo>> GetDatabasesAsync(HashSet<int> InstanceIDs, string searchString)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DatabaseFinder_Get", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("SearchString", searchString);
            cmd.Parameters.AddWithValue("InstanceIDs", InstanceIDs.AsDataTable());
            await using var rdr = await cmd.ExecuteReaderAsync();
            var results = new List<DatabaseInfo>();
            while (rdr.Read())
            {
                results.Add(new DatabaseInfo(rdr.GetFieldValue<int>("InstanceID"), rdr.GetFieldValue<int>("DatabaseID"),
                    rdr.GetFieldValue<string>("InstanceGroupName"), rdr.GetFieldValue<string>("Database")));
            }
            return results;
        }

        public static int GetDatabaseID(string instanceGroupName, string dbName)
        {
            if (string.IsNullOrEmpty(instanceGroupName) || dbName == null || dbName.Length == 0)
            {
                return -1;
            }
            else
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("DatabaseID_Get", cn) { CommandType = CommandType.StoredProcedure };
                cn.Open();
                cmd.Parameters.AddWithValue("InstanceGroupName", instanceGroupName);
                cmd.Parameters.AddWithValue("DBName", dbName);
                return (int)cmd.ExecuteScalar();
            }
        }

        /// <summary>
        /// The repository's DatabaseID for a database name on a specific instance, or -1 where the database
        /// isn't there - dropped, renamed, or never collected.  Used where a name is all that was recorded:
        /// a deadlock stores the module's database as part of its three part name, not as an ID.
        /// </summary>
        public static int GetDatabaseID(int instanceID, string dbName)
        {
            if (instanceID <= 0 || string.IsNullOrEmpty(dbName)) return -1;
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.DatabaseID_Get", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("DBName", dbName);
            return cmd.ExecuteScalar() is int databaseID ? databaseID : -1;
        }

        public static DataTable GetFiles(int DatabaseID)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.DBFiles_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cn.Open();
            cmd.Parameters.AddWithValue("DatabaseID", DatabaseID);
            cmd.Parameters.AddWithValue("IncludeWarning", true);
            cmd.Parameters.AddWithValue("IncludeNA", true);
            cmd.Parameters.AddWithValue("IncludeCritical", true);
            cmd.Parameters.AddWithValue("IncludeOK", true);
            cmd.Parameters.AddWithValue("FileGroupLevel", 0);

            DataTable dt = new();
            da.Fill(dt);
            return dt;
        }

        public static DataTable GetFileGroups(int DatabaseID)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.FileGroup_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cn.Open();
            cmd.Parameters.AddWithValue("DatabaseID", DatabaseID);
            DataTable dt = new();
            da.Fill(dt);
            return dt;
        }

        public static async Task<DataTable> ObjectExecutionStatsAsync(int instanceID, int databaseID, long objectID, int dateGrouping, string measure, DateTime FromDate, DateTime ToDate, string instance = "", int top = 10, bool includeOther = false, CancellationToken token = default, bool includeInactiveDatabases = false, int? utcOffset = null)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = ObjectExecutionStatsCommand(cn, instanceID, databaseID, objectID, dateGrouping, measure, FromDate, ToDate, instance, top, includeOther);
            if (includeInactiveDatabases) cmd.Parameters.AddWithValue("IncludeInactiveDatabases", true);
            if (utcOffset != null) cmd.Parameters["UTCOffset"].Value = utcOffset.Value;
            // Off the UI thread, so reading the rows into the DataTable doesn't block it.  Callers still resume on their own context
            await cn.OpenAsync(token).ConfigureAwait(false);
            await using var rdr = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        private static SqlCommand ObjectExecutionStatsCommand(SqlConnection cn, int instanceID, int databaseID, long objectID, int dateGrouping, string measure, DateTime FromDate, DateTime ToDate, string instance, int top, bool includeOther)
        {
            var cmd = new SqlCommand("dbo.ObjectExecutionStats_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddIfGreaterThanZero("InstanceID", instanceID);
            cmd.Parameters.AddStringIfNotNullOrEmpty("InstanceGroupName", instance);
            cmd.Parameters.AddWithValue("FromDateUTC", FromDate);
            cmd.Parameters.AddWithValue("ToDateUTC", ToDate);
            cmd.Parameters.AddWithValue("UTCOffset", DateHelper.UtcOffset);
            cmd.Parameters.AddIfGreaterThanZero("ObjectID", objectID);
            cmd.Parameters.AddWithValue("DateGroupingMin", dateGrouping);
            cmd.Parameters.AddWithValue("Measure", measure);
            cmd.Parameters.AddIfGreaterThanZero("DatabaseID", databaseID);
            cmd.Parameters.AddIfGreaterThanZero("Top", top);
            cmd.Parameters.AddWithValue("IncludeOther", includeOther);
            if (DateRange.HasTimeOfDayFilter)
            {
                cmd.Parameters.AddWithValue("Hours", DateRange.TimeOfDay.AsDataTable());
            }
            if (DateRange.HasDayOfWeekFilter)
            {
                cmd.Parameters.AddWithValue("DaysOfWeek", DateRange.DayOfWeek.AsDataTable());
            }
            return cmd;
        }

        public static DataTable GetJobSteps(int InstanceID, Guid JobID)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.JobSteps_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cmd.Parameters.AddWithValue("InstanceID", InstanceID);
            cmd.Parameters.AddWithValue("JobID", JobID);
            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        public static async Task<DataTable> GetJobStepsAsync(int InstanceID, Guid JobID, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.JobSteps_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", InstanceID);
            cmd.Parameters.AddWithValue("JobID", JobID);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        public static async Task<DataTable> GetObjectsAsync(int DatabaseID, string types, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DBObjects_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("DatabaseID", DatabaseID);
            cmd.Parameters.AddWithValue("Types", types);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        public static DataTable GetJobs(int InstanceId, Guid? JobId = null)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.Jobs_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cmd.Parameters.AddWithValue("InstanceID", InstanceId);
            cmd.Parameters.AddWithValue("JobId", JobId);
            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        public static async Task<DataTable> GetJobsAsync(int InstanceId, Guid? JobId = null, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.Jobs_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", InstanceId);
            cmd.Parameters.AddWithValue("JobId", JobId);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        public static List<string> GetInstancesWithDDLSnapshot(List<int> tags)
        {
            List<string> instances = new();
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.InstancesWithDDLSnapshot_Get", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            if (tags.Count > 0)
            {
                cmd.Parameters.AddWithValue("TagIDs", string.Join(",", tags));
            }

            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                instances.Add((string)rdr[0]);
            }

            return instances;
        }

        public static List<DatabaseItem> GetDatabasesWithDDLSnapshot(string instanceGroupName)
        {
            List<DatabaseItem> databases = new();
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.DatabasesWithDDLSnapshot_Get", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("InstanceGroupName", instanceGroupName);
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                databases.Add(new DatabaseItem() { DatabaseID = (int)rdr[0], DatabaseName = (string)rdr[1] });
            }

            return databases;
        }

        public static Dictionary<string, string> GetObjectTypes()
        {
            Dictionary<string, string> objTypes = new();
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.ObjectType_Get", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                objTypes.Add(((string)rdr[0]).TrimEnd(), (string)rdr[1]);
            }

            return objTypes;
        }

        public static async Task<DataTable> GetDBObjectsAsync(int DatabaseID, string types, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DBObjects_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("DatabaseID", DatabaseID);
            cmd.Parameters.AddWithValue("Types", types);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        public static DataTable GetDDLHistoryForObject(long ObjectId, int PageNum, int PageSize)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.DDLHistoryForObject_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cn.Open();
            cmd.Parameters.AddWithValue("ObjectID", ObjectId);
            cmd.Parameters.AddWithValue("PageSize", PageSize);
            cmd.Parameters.AddWithValue("PageNumber", PageNum);

            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        public static async Task<DataTable> GetDDLHistoryForObjectAsync(long ObjectId, int PageNum, int PageSize, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DDLHistoryForObject_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("ObjectID", ObjectId);
            cmd.Parameters.AddWithValue("PageSize", PageSize);
            cmd.Parameters.AddWithValue("PageNumber", PageNum);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        /// <summary>
        /// The objects matching what is known about one - see dbo.DBObjectInfo_Get.  By ObjectID when it's greater than
        /// zero, otherwise by name on the instance, narrowed by database and schema where they're given.
        /// </summary>
        public static async Task<DataTable> GetDBObjectInfoAsync(long objectId, int instanceId, int databaseId, string schemaName, string objectName, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DBObjectInfo_Get", cn) { CommandType = CommandType.StoredProcedure };
            if (objectId > 0)
            {
                cmd.Parameters.AddWithValue("ObjectID", objectId);
            }
            else
            {
                cmd.Parameters.AddWithValue("InstanceID", instanceId);
                cmd.Parameters.AddWithValue("ObjectName", objectName);
                cmd.Parameters.AddIfGreaterThanZero("DatabaseID", databaseId);
                cmd.Parameters.AddStringIfNotNullOrEmpty("SchemaName", schemaName);
            }
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            return dt;
        }

        /// <summary>
        /// True if the instance has a collection of the given type that isn't disabled - e.g. "QueryStats", which is only
        /// collected where it's been configured for the connection.
        /// </summary>
        public static async Task<bool> IsCollectionEnabledAsync(int instanceId, string reference, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.CollectionDates_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceIDs", instanceId.ToString());
            cmd.Parameters.AddWithValue("IncludeDisabled", false);
            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            while (await rdr.ReadAsync(token))
            {
                if (string.Equals(rdr["Reference"] as string, reference, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static DataTable GetCounters()
        {
            var key = "Counters";
            if (cache.Get(key) is DataTable cached) return cached;

            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.Counters_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            DataTable dt = new();
            da.Fill(dt);

            // Cache counters for a short period to avoid repeated DB calls
            var policy = new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.AddMinutes(10) };
            cache.Add(key, dt, policy);

            return dt;
        }

        public static void AcknowledgeInstanceUptime(int instanceId)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.InstanceUptimeAck", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("InstanceID", instanceId);
            cmd.ExecuteNonQuery();
        }

        public static DataTable GetDrives(HashSet<int> instanceIDs, bool includeMetrics, bool includeCritical, bool includeWarning, bool includeNA, bool includeOK, bool showHidden, string driveName, bool hasMetrics = false)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.DrivesReport_Get", cn) { CommandType = CommandType.StoredProcedure };
            using var da = new SqlDataAdapter(cmd);
            cn.Open();
            cmd.Parameters.AddWithValue("InstanceIDs", instanceIDs.AsDataTable());
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeCritical", DbType = DbType.Boolean, Value = includeCritical });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeWarning", DbType = DbType.Boolean, Value = includeWarning });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeNA", DbType = DbType.Boolean, Value = includeNA });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeOK", DbType = DbType.Boolean, Value = includeOK });
            cmd.Parameters.AddWithNullableValue("DriveName", driveName);
            cmd.Parameters.AddWithValue("IncludeMetrics", includeMetrics);
            cmd.Parameters.AddWithValue("ShowHidden", showHidden);
            cmd.Parameters.AddWithValue("HasMetrics", hasMetrics);

            DataTable dt = new();
            da.Fill(dt);
            DateHelper.ConvertUTCToAppTimeZone(ref dt);
            return dt;
        }

        public static async Task<DataTable> GetDrivesAsync(HashSet<int> instanceIDs, bool includeMetrics, bool includeCritical, bool includeWarning, bool includeNA, bool includeOK, bool showHidden, string driveName, bool hasMetrics = false, CancellationToken token = default)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.DrivesReport_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceIDs", instanceIDs.AsDataTable());
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeCritical", DbType = DbType.Boolean, Value = includeCritical });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeWarning", DbType = DbType.Boolean, Value = includeWarning });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeNA", DbType = DbType.Boolean, Value = includeNA });
            cmd.Parameters.Add(new SqlParameter() { ParameterName = "IncludeOK", DbType = DbType.Boolean, Value = includeOK });
            cmd.Parameters.AddWithNullableValue("DriveName", driveName);
            cmd.Parameters.AddWithValue("IncludeMetrics", includeMetrics);
            cmd.Parameters.AddWithValue("ShowHidden", showHidden);
            cmd.Parameters.AddWithValue("HasMetrics", hasMetrics);

            await cn.OpenAsync(token);
            await using var rdr = await cmd.ExecuteReaderAsync(token);
            var dt = new DataTable();
            dt.Load(rdr);
            DateHelper.ConvertUTCToAppTimeZone(ref dt);
            return dt;
        }

        public static DataTable GetMetricDrives(int instanceID, string driveName = null)
        {
            var key = "GetMetricDrives_" + instanceID + "_" + driveName;
            if (cache.Get(key) is DataTable metricDrives) return metricDrives;

            metricDrives = GetDrives(new HashSet<int>() { instanceID }, false, true, true, true, true, true, driveName,
                true);
            metricDrives.DefaultView.Sort = "Name";
            metricDrives = metricDrives.DefaultView.ToTable();
            var policy = new CacheItemPolicy { AbsoluteExpiration = DateTimeOffset.Now.AddMinutes(5) };
            cache.Add(key, metricDrives, policy);

            return metricDrives;
        }

        public static DBADashAgent GetDBADashAgent(int agentID)
        {
            var cacheKey = "DBADashAgent_" + agentID;
            if (cache.Get(cacheKey) is DBADashAgent agent) return agent;
            agent = DBADashAgent.GetDBADashAgent(Common.ConnectionString, agentID);
            cache.Add(cacheKey, agent, DateTimeOffset.Now.AddMinutes(10));
            return agent;
        }

        public static DBADashContext GetDBADashContext(string connectionID)
        {
            var row = Instances.Rows
                .Cast<DataRow>().First(r => r.Field<string>("ConnectionID") == connectionID);
            return GetDBADashContext(row);
        }

        public static DBADashContext GetDBADashContext(int instanceID)
        {
            var row = Instances.Rows
                .Cast<DataRow>().First(r => r.Field<int>("InstanceID") == instanceID);

            return GetDBADashContext(row);
        }

        private static DBADashContext GetDBADashContext(DataRow row)
        {
            var instanceID = row.Field<int>("InstanceID");
            var isAzureDB = (int?)row["EngineEdition"].DBNullToNull() == 5;
            var context = new DBADashContext()
            {
                RegularInstanceIDsWithHidden = isAzureDB ? new HashSet<int>() : new HashSet<int>() { instanceID },
                AzureInstanceIDsWithHidden = isAzureDB ? new HashSet<int>() { instanceID } : new HashSet<int>(),
                InstanceID = instanceID,
                InstanceName = (string)row["Instance"],
                MasterInstanceID = row.Field<int?>("MasterInstanceID") ?? 0,
                Type = isAzureDB ? SQLTreeItem.TreeType.AzureDatabase : SQLTreeItem.TreeType.Instance,
            };
            return context;
        }

        public static void ClearCache()
        {
            foreach (var element in cache)
            {
                cache.Remove(element.Key);
            }
            CounterEntity.ClearCounterIdCache();
        }

        public static (int? ObjectId, string SchemaName, string ObjectName) GetDBObject(string objectIdentifier)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("SELECT OBJECT_ID(@ObjectIdentifier), OBJECT_SCHEMA_NAME(OBJECT_ID(@ObjectIdentifier)), OBJECT_NAME(OBJECT_ID(@ObjectIdentifier))", cn) { CommandType = CommandType.Text };
            cmd.Parameters.AddWithValue("@ObjectIdentifier", objectIdentifier);
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return (null, null, null);

            int? objectId = rdr.IsDBNull(0) ? null : rdr.GetInt32(0);
            var schemaName = rdr.IsDBNull(1) ? null : rdr.GetString(1);
            var objectName = rdr.IsDBNull(2) ? null : rdr.GetString(2);

            return (objectId, schemaName, objectName);
        }

        public static async Task<List<DirectExecutionReport>> GetCustomToolsAsync(int InstanceId)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.CustomTools_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@InstanceID", InstanceId);
            await cn.OpenAsync();
            await using var rdr = await cmd.ExecuteReaderAsync();
            var reports = new List<DirectExecutionReport>();
            while (await rdr.ReadAsync())
            {
                var paramXML = await rdr.IsDBNullAsync("parameters") ? null : await rdr.GetFieldValueAsync<string>("parameters");
                var procName = await rdr.GetFieldValueAsync<string>("object_name");
                var schemaName = await rdr.GetFieldValueAsync<string>("schema_name");
                var meta = await rdr.IsDBNullAsync("MetaData") ? null : await rdr.GetFieldValueAsync<string>("MetaData");
                var report = new DirectExecutionReport() { ReportName = procName, ReportVisibilityRole = "CustomTools" };
                if (!string.IsNullOrEmpty(meta))
                {
                    try
                    {
                        report = JsonConvert.DeserializeObject<DirectExecutionReport>(meta, new JsonSerializerSettings() { SerializationBinder = new SimpleBinder(), TypeNameHandling = TypeNameHandling.Auto });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }
                }

                report.CanEditReport = true;
                report.ProcedureName = procName;
                report.SchemaName = schemaName;
                report.QualifiedProcedureName = schemaName.SqlQuoteName() + "." + procName.SqlQuoteName();
                report.Params = GetParameters(paramXML);
                report.DatabaseNameParameter = ((report.Params?.ParamList?.Select(p => p.ParamName).Where(p =>
                    (databaseNameParams).Contains(p, StringComparer.OrdinalIgnoreCase))) ?? Array.Empty<string>()).MinBy(p => p);
                reports.Add(report);
            }
            return reports;
        }

        private static Params GetParameters(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return new Params();
            if (!xml.Trim().StartsWith("<parameters>")) return new Params();
            var parameters = new Params() { ParamList = new() };
            try
            {
                var doc = XDocument.Parse(xml);

                var paramElements = doc.Descendants("parameter");

                foreach (var element in paramElements)
                {
                    var param = new Param
                    {
                        ParamName = element.Attribute("name")?.Value ?? "",
                        ParamType = element.Attribute("type")?.Value?.ToUpper() ?? ""
                    };
                    parameters.ParamList.Add(param);
                }

                return parameters;
            }
            catch
            {
                return new Params();
            }
        }

        /// <summary>
        /// True when the specified collection type is enabled for the specified instance.  
        /// </summary>
        internal static bool IsCollectionEnabled(int instanceID, CollectionType collectionType)
        {
            if (instanceID <= 0) return false;
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand(
                    "dbo.ScheduleInfo_Get", cn)
                { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@InstanceIDs", new List<int> { instanceID }.AsDataTable());
                cmd.Parameters.AddWithValue("@Reference", collectionType.ToString());
                cn.Open();
                var rdr = cmd.ExecuteReader();
                if (rdr.Read())
                {
                    return rdr.GetSqlBoolean(rdr.GetOrdinal("IsEnabled")).IsTrue;
                }
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error checking if the collection is enabled: {ex}");
                return false;
            }
        }

        /// <summary>
        /// The collections, of those named, that the given instances report as disabled - by an empty schedule
        /// or by configuration, which dbo.ScheduleInfo records the same way.  Returned as one row per instance
        /// and collection, so a report covering several instances can say how many of them are not collecting.
        ///
        /// <para>Only what the repository positively says is disabled comes back.  An instance with no schedule
        /// info for a collection - a service that predates the collection, one that has not reported since it
        /// was added - is absent rather than reported as disabled, so a missing row never produces a notice
        /// saying a collection is switched off when it may well be running.</para>
        /// </summary>
        internal static List<(int InstanceID, string Reference)> GetDisabledCollections(IEnumerable<int> instanceIDs,
            IEnumerable<string> references)
        {
            var results = new List<(int, string)>();
            var ids = instanceIDs?.Where(id => id > 0).Distinct().ToList();
            var refs = references?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList();
            if (ids is not { Count: > 0 } || refs is not { Count: > 0 }) return results;
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.ScheduleInfo_Get", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@InstanceIDs", ids.AsDataTable());
                // The references are a report's TriggerCollectionTypes - a handful at most - passed as a
                // comma-separated list, which dbo.ScheduleInfo_Get splits.
                cmd.Parameters.AddWithValue("@Reference", string.Join(",", refs));
                cmd.Parameters.AddWithValue("@IsEnabled", false);
                cn.Open();
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    results.Add((rdr.GetInt32(rdr.GetOrdinal("InstanceID")), rdr.GetString(rdr.GetOrdinal("Reference"))));
                }
            }
            catch (Exception ex)
            {
                // The notice this drives is informational - show nothing rather than fail the report.
                Debug.WriteLine($"Error checking collection schedules: {ex}");
                results.Clear();
            }
            return results;
        }
    }
}