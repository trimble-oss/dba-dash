using DBADash;
using DBADash.Messaging;
using DBADashGUI.CommunityTools;
using DBADashGUI.CustomReports;
using Microsoft.SqlServer.Management.Common;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADashGUI
{
    public class DBADashContext : ICloneable
    {
        public HashSet<int> InstanceIDs => new HashSet<int>(RegularInstanceIDs.Union(AzureInstanceIDs));

        /// <summary>
        /// Returns the subset of context instance IDs relevant to a report based on its visibility rules - instance
        /// type (<see cref="CustomReport.AppliesTo"/>, e.g. exclude Azure SQL DB for SQL Patching), tags and
        /// included/excluded instances.
        /// </summary>
        public HashSet<int> GetInstanceIDs(CustomReport report) =>
            report is not { HasVisibilityRules: true } ? InstanceIDs : InstanceIDs.Where(report.AppliesToInstance).ToHashSet();
        public HashSet<int> AzureInstanceIDs => ShowHiddenInstances ? AzureInstanceIDsWithHidden : new HashSet<int>(AzureInstanceIDsWithHidden.Except(HiddenInstanceIDs));
        public HashSet<int> RegularInstanceIDs => ShowHiddenInstances ? RegularInstanceIDsWithHidden : new HashSet<int>(RegularInstanceIDsWithHidden.Except(HiddenInstanceIDs));

        public bool ShowHiddenInstances => Common.ShowHidden || InstanceID > 0;

        public HashSet<int> RegularInstanceIDsWithHidden = new();
        public HashSet<int> AzureInstanceIDsWithHidden = new();

        public static HashSet<int> HiddenInstanceIDs = new();

        public string InstanceName { get; set; }
        public string DatabaseName { get; set; }
        public int InstanceID { get; set; }
        public int DatabaseID { get; set; }
        public long ObjectID { get; set; }
        public string ObjectName { get; set; }
        public string SchemaName { get; set; }

        public int TreeLevel { get; set; }

        public Guid JobID { get; set; }
        public int JobStepID { get; set; }

        public SQLTreeItem.TreeType Type { get; set; }
        public SQLTreeItem.TreeType ParentType { get; set; }

        public int MasterInstanceID { get; set; }

        public string DriveName { get; set; }
        public string ElasticPoolName { get; set; }

        public CustomReport Report { get; set; }

        private int? _importAgentID;
        private int? _collectAgentID;
        private Version _productVersion;
        private string _connectionID;
        private bool? _hasInstanceMetadata;
        private DatabaseEngineEdition? _engineEdition;
        private bool? _hasResourceGovernorWorkloadGroups;
        private bool? _hasLatchStats;
        private bool? _hasSpinlockStats;
        private int? _utcOffset;

        public bool? HasInstanceMetadata
        {
            get
            {
                if (_hasInstanceMetadata != null) return _hasInstanceMetadata;
                _hasInstanceMetadata = InstanceID > 0 ? CommonData.HasInstanceMetadata.Contains(InstanceID) : InstanceIDs.Any(id => CommonData.HasInstanceMetadata.Contains(id));
                return _hasInstanceMetadata;
            }
        }

        public Version ProductVersion
        {
            get
            {
                if (_productVersion != null) return _productVersion;
                GetAdditionalInfo();
                return _productVersion;
            }
        }

        public int? ImportAgentID
        {
            get
            {
                if (_importAgentID != null || InstanceID <= 0) return _importAgentID;
                GetAdditionalInfo();
                return _importAgentID;
            }
        }

        public int? CollectAgentID
        {
            get
            {
                if (_collectAgentID != null || InstanceID <= 0) return _collectAgentID;
                GetAdditionalInfo();
                return _collectAgentID;
            }
        }

        public string ConnectionID
        {
            get
            {
                if (_connectionID != null) return _connectionID;
                GetAdditionalInfo();
                return _connectionID;
            }
        }

        public DatabaseEngineEdition EngineEdition
        {
            get
            {
                if (_engineEdition != null) return _engineEdition.Value;
                GetAdditionalInfo();
                return _engineEdition ?? DatabaseEngineEdition.Unknown;
            }
        }

        public bool HasResourceGovernorWorkloadGroups
        {
            get
            {
                if (_hasResourceGovernorWorkloadGroups != null) return _hasResourceGovernorWorkloadGroups.Value;
                GetAdditionalInfo();
                _hasResourceGovernorWorkloadGroups ??= false; // Ensure we have a value (We don't higher up the tree levels, so default to false if not set)

                return _hasResourceGovernorWorkloadGroups.Value;
            }
        }

        private bool? _hasServiceBroker;

        /// <summary>
        /// Service Broker collection is off by default.  True if it's enabled for the instance or there is data collected from when it was.
        /// Above instance level, true if this applies to any instance.
        /// </summary>
        public bool HasServiceBroker
        {
            get
            {
                if (_hasServiceBroker != null) return _hasServiceBroker.Value;
                GetAdditionalInfo();
                _hasServiceBroker ??= false;

                return _hasServiceBroker.Value;
            }
        }

        private bool? _hasFailoverCluster;

        /// <summary>
        /// True if the instance is a failover cluster instance (FCI) - the FailoverCluster collection has run for it.
        /// Above instance level, true if this applies to any instance.
        /// </summary>
        public bool HasFailoverCluster
        {
            get
            {
                if (_hasFailoverCluster != null) return _hasFailoverCluster.Value;
                GetAdditionalInfo();
                _hasFailoverCluster ??= false;

                return _hasFailoverCluster.Value;
            }
        }

        private bool? _hasElasticJobs;

        /// <summary>
        /// True if the instance (an Azure DB) is the job database of an elastic job agent - elastic jobs have been collected from it.
        /// Above instance level, true if this applies to any instance.
        /// </summary>
        public bool HasElasticJobs
        {
            get
            {
                if (_hasElasticJobs != null) return _hasElasticJobs.Value;
                GetAdditionalInfo();
                _hasElasticJobs ??= false;

                return _hasElasticJobs.Value;
            }
        }

        /// <summary>
        /// Latch stats collection is off by default.  True if it's enabled for the instance or there is data collected from when it was.
        /// </summary>
        public bool HasLatchStats
        {
            get
            {
                if (_hasLatchStats != null) return _hasLatchStats.Value;
                GetAdditionalInfo();
                _hasLatchStats ??= false;

                return _hasLatchStats.Value;
            }
        }

        /// <summary>
        /// Spinlock stats collection is off by default.  True if it's enabled for the instance or there is data collected from when it was.
        /// </summary>
        public bool HasSpinlockStats
        {
            get
            {
                if (_hasSpinlockStats != null) return _hasSpinlockStats.Value;
                GetAdditionalInfo();
                _hasSpinlockStats ??= false;

                return _hasSpinlockStats.Value;
            }
        }

        /// <summary>
        /// UTC offset in minutes.  This is used to convert UTC times to local server time or local server time to UTC
        /// The offset is calculated as DATEDIFF(mi, GETDATE(), GETUTCDATE()) on the server.
        /// To convert UTC to local server time, subtract the offset.
        /// </summary>
        public int UTCOffset
        {
            get
            {
                if (_utcOffset.HasValue) return _utcOffset.Value;
                GetAdditionalInfo();
                _utcOffset ??= 0;
                return _utcOffset.Value;
            }
        }

        private bool? _canMessage;

        private void GetAdditionalInfo()
        {
            if (InstanceID <= 0)
            {
                _hasResourceGovernorWorkloadGroups = CommonData.Instances.Select("HasResourceGovernorWorkloadGroups=1").Any();
                _hasServiceBroker = CommonData.Instances.Columns.Contains("HasServiceBroker") && CommonData.Instances.Select("HasServiceBroker=1").Any();
                // Only the instances in scope - an Azure server node shows elastic jobs where one of its databases has them
                var inScope = InstanceIDs;
                _hasFailoverCluster = CommonData.Instances.Columns.Contains("HasFailoverCluster") && CommonData.Instances.Select("HasFailoverCluster=1")
                    .Any(r => inScope.Contains((int)r["InstanceID"]));
                _hasElasticJobs = CommonData.Instances.Columns.Contains("HasElasticJobs") && CommonData.Instances.Select("HasElasticJobs=1")
                    .Any(r => inScope.Contains((int)r["InstanceID"]));
                return;
            }
            var row = CommonData.Instances.Select($"InstanceID={InstanceID}").FirstOrDefault();
            if (row == null) return;
            _collectAgentID = (int)row["CollectAgentID"];
            _importAgentID = (int)row["ImportAgentID"];
            _connectionID = (string)row["ConnectionID"];
            _hasResourceGovernorWorkloadGroups = (bool)row["HasResourceGovernorWorkloadGroups"];
            _hasLatchStats = row.Table.Columns.Contains("HasLatchStats") && row["HasLatchStats"] is true;
            _hasSpinlockStats = row.Table.Columns.Contains("HasSpinlockStats") && row["HasSpinlockStats"] is true;
            _hasServiceBroker = row.Table.Columns.Contains("HasServiceBroker") && row["HasServiceBroker"] is true;
            _hasFailoverCluster = row.Table.Columns.Contains("HasFailoverCluster") && row["HasFailoverCluster"] is true;
            _hasElasticJobs = row.Table.Columns.Contains("HasElasticJobs") && row["HasElasticJobs"] is true;
            try
            {
                _productVersion = new Version((string)row["ProductVersion"]);
            }
            catch (Exception ex)
            {
                _productVersion = new Version(0, 0);
                Log.Debug(ex, "Error parsing product version");
            }

            try
            {
                var engineEditionValue = (int)row["EngineEdition"];

                if (Enum.IsDefined(typeof(DatabaseEngineEdition), engineEditionValue))
                {
                    _engineEdition = (DatabaseEngineEdition)engineEditionValue;
                }
                else
                {
                    _engineEdition = DatabaseEngineEdition.Unknown;
                    Log.Debug("Unknown database engine edition: {EngineEdition}", engineEditionValue);
                }
            }
            catch (Exception ex)
            {
                _engineEdition = DatabaseEngineEdition.Unknown;
                Log.Debug(ex, "Error retrieving EngineEdition value.");
            }
            try
            {
                _utcOffset = (int)row["UTCOffset"];
            }
            catch (Exception ex)
            {
                _utcOffset = 0;
                Log.Debug(ex, "Error retrieving UTCOffset value.");
            }
        }

        public bool IsAzure => EngineEdition == DatabaseEngineEdition.SqlDatabase || EngineEdition == DatabaseEngineEdition.SqlManagedInstance || EngineEdition == DatabaseEngineEdition.SqlAzureArcManagedInstance;

        public bool InstanceSupportsQueryStore => ProductVersion != null && (ProductVersion.Major >= 13 || IsAzure);

        /// <summary>
        /// True when Extended Events are supported for this instance.  Azure is always supported; otherwise
        /// we defer to <see cref="ConnectionInfo.GetXESupported(int)"/> which gates on the SQL major version.
        /// </summary>
        public bool IsXESupported => IsAzure || (ProductVersion != null && ConnectionInfo.GetXESupported(ProductVersion.Major));

        public bool CanMessage
        {
            get
            {
                if (_canMessage != null) return (bool)_canMessage;
                try
                {
                    _canMessage = DBADashUser.AllowMessaging && ImportAgent is { MessagingEnabled: true } &&
                                  CollectAgent is { MessagingEnabled: true };
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Error checking messaging");
                    return false;
                }

                return (bool)_canMessage;
            }
        }

        /// <summary>
        /// True when the session can be killed via messaging: messaging is available AND the collect agent
        /// (the service that owns the source connection and runs the KILL) has session killing enabled.
        /// </summary>
        public bool CanKillSession => CanMessage && CollectAgent is { KillSessionEnabled: true };

        /// <summary>
        /// True when a plan can be flushed / forced via messaging: messaging is available AND the collect agent
        /// (the service that owns the source connection) has plan forcing enabled.  Note this reflects only the
        /// service capability - the user must also be in the AllowPlanForcing role to action it.
        /// </summary>
        public bool CanFlushPlan => CanMessage && CollectAgent is { PlanForcingEnabled: true };

        /// <summary>
        /// The hard cap (seconds) the collect agent's service applies to ad-hoc XE trace / watch durations.  The GUI
        /// uses this to warn about / clamp a requested duration up-front.  Falls back to the built-in default when the
        /// collect agent is unknown or is running an older version that doesn't report it.
        /// </summary>
        public int AdhocXEMaxDurationSeconds =>
            CollectAgent?.AdhocXEMaxDurationSeconds ?? CollectionConfig.DefaultAdhocXEMaxDurationSeconds;

        /// <summary>
        /// True when the collect agent may <b>start/stop</b> the named XE session.  Reflects only the service-side
        /// policy (the collect agent's ManageXESessions list); the user must also hold the ManageXE permission
        /// (<see cref="DBADashUser.AllowManageXE"/>).  When the agent hasn't advertised a policy (older service) the
        /// attempt is allowed and the service enforces it (with clear feedback), so the GUI doesn't over-restrict.
        /// </summary>
        public bool CanManageXESession(string sessionName) =>
            CanMessage && CollectAgent is { } a && a.CanManageXESession(sessionName);

        /// <summary>True when the collect agent may <b>watch</b> the named XE session (service-side policy only).</summary>
        public bool CanWatchXESession(string sessionName) =>
            CanMessage && CollectAgent is { } a && a.CanWatchXESession(sessionName);

        /// <summary>
        /// True when the collect agent's service has ad-hoc XE tracing enabled (advertised via the DBADashAgent row).
        /// Reflects only the service-side capability; the user must also hold the AdhocXE permission
        /// (<see cref="DBADashUser.AllowAdhocXE"/>).  A service that doesn't advertise it (older build) reports false.
        /// </summary>
        public bool CanRunAdhocXE => CanMessage && CollectAgent is { AdhocXEEnabled: true };

        /// <summary>
        /// True when the collect agent's service can expose existing XE sessions read-only (its Manage-XE or Watch-XE
        /// list permits at least one session).  Lets the GUI avoid the list round-trip - and show the service's
        /// "not enabled" reason directly - when neither is configured (the service would reject the list request).
        /// </summary>
        public bool CanViewXESessions =>
            CanMessage && CollectAgent is { } a && (a.AllowManageXE || a.AllowWatchXE);

        public bool IsReportAllowed(DirectExecutionReport rpt)
        {
            if (rpt is SystemDirectExecutionReport srpt)
            {
                return DBADashUser.AllowMessaging;
            }
            return IsScriptAllowed(rpt.SchemaName, rpt.ProcedureName);
        }

        public bool IsScriptAllowed(ProcedureExecutionMessage.CommunityProcs proc) => IsScriptAllowed("dbo", proc.ToString());

        public bool IsScriptAllowed(string schemaName, string procName)
        {
            if (!CanMessage)
                return false;

            // Community or custom proc decided as the service and repository do - the repository checks the same role
            if (ProcedureExecutionMessage.IsCommunityProc(schemaName, procName))
            {
                return (DBADashUser.CommunityScripts &&
                    (CollectAgent.IsAllowAllScripts || CollectAgent.AllowedScripts.Contains(procName)));
            }

            return DBADashUser.CustomTools &&
                   (CollectAgent.AllowedCustomProcs.Contains(procName) || CollectAgent.AllowedCustomProcs.Contains(schemaName + "." + procName) || CollectAgent.AllowedCustomProcs.Contains(schemaName.SqlQuoteName() + "." + procName.SqlQuoteName()));
        }

        public DBADashAgent ImportAgent => ImportAgentID == null ? null : CommonData.GetDBADashAgent((int)ImportAgentID);

        public DBADashAgent CollectAgent => CollectAgentID == null ? null : CommonData.GetDBADashAgent((int)CollectAgentID);

        /// <summary>
        /// Check if the instance's product version is greater than or equal to the specified minimum version.  Version check always succeeds for Azure DB and managed instance.
        /// </summary>
        /// <param name="minVersion"></param>
        /// <returns>True if version is greater than or equal to minVersion</returns>
        public bool IsMinimumCompatibleVersion(Version minVersion) => ProductVersion?.CompareTo(minVersion) >= 0 || IsAzure;

        /// <summary>
        /// Check if the instance's product version is greater than or equal to the specified minimum version.  Version check always succeeds for Azure DB and managed instance.
        /// </summary>
        /// <param name="minVersion"></param>
        /// <returns>True if version is greater than or equal to minVersion</returns>
        public bool IsMinimumCompatibleVersion(int major, int minor = 0, int build = 0)
        {
            var minVersion = new Version(major, minor, build);
            return IsMinimumCompatibleVersion(minVersion);
        }

        /// <summary>
        /// Checks version and database engine edition to determine if Query Tuning Recommendations are supported
        /// </summary>
        /// <returns>True if sys.dm_db_tuning_recommendations is available engine edition supports it</returns>
        public bool IsQueryTuningRecommendationsSupported() => IsMinimumCompatibleVersion(14) && EngineEdition is DatabaseEngineEdition.Enterprise or DatabaseEngineEdition.SqlManagedInstance or DatabaseEngineEdition.SqlAzureArcManagedInstance or DatabaseEngineEdition.SqlDatabase;

        /// <summary>
        /// Checks version to determine if Query Store is supported
        /// </summary>
        /// <returns>True if query store is supported</returns>
        public bool IsQueryStoreSupported() => IsMinimumCompatibleVersion(13);

        public object Clone()
        {
            var clone = (DBADashContext)MemberwiseClone();
            clone._canMessage = null;
            return clone;
        }
    }
}