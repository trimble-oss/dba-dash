using CommandLine;
using DBADash.Alert;
using DBADashGUI.Pickers;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System;
using System.ComponentModel;
using System.Data;
using System.Drawing.Design;
using System.Linq;

namespace DBADashGUI.DBADashAlerts.Rules
{
    public abstract class AlertRuleBase
    {
        public enum RuleComparisonTypes
        {
            Equal,
            GreaterThan,
            GreaterThanOrEqual,
            LessThan,
            LessThanOrEqual,
        }

        public enum RuleTypes
        {
            AGHealth,
            BackupAlert,
            CollectionDates,
            Counter,
            CPU,
            DatabaseStatus,
            DriveSpace,
            Wait,
            AgentJob,
            Offline,
            Restart,
            SQLAgentAlert,
            AgentNotRunning,
            CustomSql,
            FailedLogins,
            DatabaseMail,
            AzureDBSpace,
            ElasticPoolSpace,
            ServiceBroker,
            ElasticJob,
            FCIFailover,
            FCINodeStatus
        }

        public static AlertRuleBase CreateRule(RuleTypes type)
        {
            return type switch
            {
                RuleTypes.CPU => new CPURule(),
                RuleTypes.Wait => new WaitRule(),
                RuleTypes.Counter => new CounterRule(),
                RuleTypes.AGHealth => new AGHealthRule(),
                RuleTypes.BackupAlert => new BackupAlertRule(),
                RuleTypes.DatabaseStatus => new DatabaseStatusRule(),
                RuleTypes.DriveSpace => new DriveSpaceRule(),
                RuleTypes.CollectionDates => new CollectionDatesRule(),
                RuleTypes.AgentJob => new AgentJobRule(),
                RuleTypes.Offline => new OfflineRule(),
                RuleTypes.Restart => new RestartRule(),
                RuleTypes.SQLAgentAlert => new SQLAgentAlertRule(),
                RuleTypes.AgentNotRunning => new AgentNotRunningRule(),
                RuleTypes.CustomSql => new CustomSqlRule(),
                RuleTypes.FailedLogins => new FailedLoginsRule(),
                RuleTypes.DatabaseMail => new DatabaseMailRule(),
                RuleTypes.AzureDBSpace => new AzureDBSpaceRule(),
                RuleTypes.ElasticPoolSpace => new ElasticPoolSpaceRule(),
                RuleTypes.ServiceBroker => new ServiceBrokerRule(),
                RuleTypes.ElasticJob => new ElasticJobRule(),
                RuleTypes.FCIFailover => new FCIFailoverRule(),
                RuleTypes.FCINodeStatus => new FCINodeStatusRule(),
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        [JsonIgnore]
        [Browsable(false)]
        public int? RuleID { get; private set; }

        public void CreateAsNew()
        {
            RuleID = null;
        }

        [JsonIgnore]
        [Browsable(false)]
        public virtual RuleTypes RuleType { get; set; }

        [JsonIgnore]
        [Description("The priority of the alert can be used to indicate it's importance.")]
        public Alert.Priorities Priority { get; set; } = Alert.Priorities.Medium1;

        [JsonIgnore]
        [Description("Filter the list of instances this rule applies to using Tags.  Instances must have a selected tag for every tag name (AND).  Selecting more than one value of the same tag name matches any of them (OR).  e.g. (Role:Production OR Role:UAT) AND Region:APAC")]
        [DisplayName("Apply To (Tags)"), Category("Instance Filtering")]
        [Editor(typeof(TagSetSelect), typeof(UITypeEditor))]
        public DBADashTagSet ApplyToTag { get; set; } = DBADashTagSet.AllInstances();

        [JsonIgnore]
        [Browsable(false)]
        public int? ApplyToInstanceID { get; set; }

        [JsonIgnore]
        [Description("Add notes. Markdown is supported")]
        [Editor(typeof(MarkdownEditor), typeof(System.Drawing.Design.UITypeEditor))]
        public string Notes { get; set; }

        private string _applyToInstance;

        [JsonIgnore]
        [DisplayName("Apply To (Instance)"), Category("Instance Filtering")]
        [Description("Option to apply rule to 1 specific SQL Instance.  Consider using Apply To Tag for easier management.  Can't be used in combination with Apply To Tag.")]
        public string ApplyToInstance
        {
            get => _applyToInstance;
            set
            {
                if (!string.IsNullOrEmpty(value))
                {
                    ApplyToInstanceID = CommonData.Instances.Rows.Cast<DataRow>().Where(r => string.Equals(r.Field<string>("ConnectionID"), value, StringComparison.InvariantCultureIgnoreCase)).Select(r => r.Field<int?>("InstanceID")).FirstOrDefault() ??
                                        CommonData.Instances.Rows.Cast<DataRow>().Where(r => string.Equals(r.Field<string>("InstanceDisplayName"), value, StringComparison.InvariantCultureIgnoreCase)).Select(r => r.Field<int?>("InstanceID")).FirstOrDefault();

                    if (ApplyToInstanceID == null)
                    {
                        throw new ArgumentException("InstanceID not found", nameof(ApplyToInstance));
                    }

                    ApplyToTag = DBADashTagSet.AllInstances();
                }
                else
                {
                    ApplyToInstanceID = null;
                }

                _applyToInstance = value;
            }
        }

        [JsonIgnore]
        [Description("Threshold at which to trigger the alert")]
        public virtual decimal? Threshold { get; set; }

        [JsonIgnore]
        [Description("Evaluation period to apply the threshold over. Enter days / hours / minutes.")]
        [DisplayName("Evaluation Period")]
        [TypeConverter(typeof(MinuteDurationConverter))]
        [Editor(typeof(MinuteDurationEditor), typeof(UITypeEditor))]
        public virtual int? EvaluationPeriodMins { get; set; } = 5;

        [Description("Set to false to disable this rule")]
        [JsonIgnore] public bool IsActive { get; set; } = true;

        [JsonIgnore]
        [DisplayName("Notify After"), Category("DBA Dash Notification")]
        [Description("Only send a notification once the issue has persisted for this long.  Until then the alert shows as Pending, and it's resolved without a notification if the issue clears first.  Leave blank to notify straight away.  Enter days / hours / minutes.")]
        [TypeConverter(typeof(MinuteDurationConverter))]
        [Editor(typeof(MinuteDurationEditor), typeof(UITypeEditor))]
        public virtual int? NotifyAfterMins { get; set; }

        [JsonIgnore]
        [DisplayName("Resolve After"), Category("DBA Dash Notification")]
        [Description("Only resolve the alert once the issue has cleared for this long.  Until then the alert shows as Resolving, and if the issue comes back it carries on as the same alert.  This stops an issue that keeps clearing briefly from restarting the Notify After delay.  Leave blank to use the Notify After value.  Enter days / hours / minutes.")]
        [TypeConverter(typeof(MinuteDurationConverter))]
        [Editor(typeof(NullableMinuteDurationEditor), typeof(UITypeEditor))]
        public virtual int? ResolveAfterMins { get; set; }

        public string GetDetails() => JsonConvert.SerializeObject(this);

        [JsonIgnore]
        [Browsable(false)]
        public abstract string AlertKey { get; }

        [JsonIgnore]
        [DisplayName("Apply To Hidden"), Category("Instance Filtering"), Description("Option to apply alert to instances marked as hidden.  Default is false.")]
        public bool ApplyToHidden { get; set; }

        [JsonIgnore]
        [DisplayName("Notification Channel Group")]
        [Category("DBA Dash Notification")]
        [Description("Assign this rule to a notification channel group. Alerts from this rule will only be sent to channels in the same group. Channels can be in several groups, so to reach several teams use a group that contains each team's channel.")]
        public int GroupID { get; set; } = 0;

        public abstract (bool isValid, string message) Validate();

        public void Save()
        {
            if (NotifyAfterMins < 0 || ResolveAfterMins < 0)
            {
                throw new Exception("Notify After and Resolve After can't be negative");
            }
            var validationResult = Validate();
            if (!validationResult.isValid)
            {
                throw new Exception(validationResult.message);
            }

            if (ApplyToInstanceID != null)
            {
                ApplyToTag = DBADashTagSet.AllInstances();
            }

            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand(RuleID == null ? "Alert.Rule_Add" : "Alert.Rule_Upd", cn) { CommandType = CommandType.StoredProcedure };
            if (RuleID != null)
            {
                cmd.Parameters.AddWithValue("@RuleID", RuleID);
            }
            cmd.Parameters.AddWithValue("@Type", RuleType.ToString());
            cmd.Parameters.AddWithValue("@Priority", Priority);
            cmd.Parameters.AddWithValue("@ApplyToTagID", ApplyToTag?.ApplyToTagID ?? -1);
            cmd.Parameters.AddWithValue("@ApplyToTagIDs", ApplyToTag == null || ApplyToTag.IsAllInstances ? DBNull.Value : ApplyToTag.TagIDs);
            cmd.Parameters.AddWithValue("@ApplyToInstanceID", ApplyToInstanceID == null ? DBNull.Value : ApplyToInstanceID);
            cmd.Parameters.AddWithValue("@Threshold", Threshold == null ? DBNull.Value : Threshold);
            cmd.Parameters.AddWithValue("@EvaluationPeriodMins", EvaluationPeriodMins == null ? DBNull.Value : EvaluationPeriodMins);
            cmd.Parameters.AddWithValue("@IsActive", IsActive);
            cmd.Parameters.AddWithValue("@Details", GetDetails());
            cmd.Parameters.AddWithValue("@AlertKey", AlertKey);
            cmd.Parameters.AddWithValue("@Notes", Notes);
            cmd.Parameters.AddWithValue("@ApplyToHidden", ApplyToHidden);
            cmd.Parameters.AddWithValue("@GroupID", GroupID);
            cmd.Parameters.AddWithValue("@NotifyAfterMins", NotifyAfterMins is > 0 ? NotifyAfterMins : DBNull.Value);
            cmd.Parameters.AddWithValue("@ResolveAfterMins", ResolveAfterMins == null ? DBNull.Value : ResolveAfterMins);
            cn.Open();
            cmd.ExecuteNonQuery();
        }

        public BlackoutPeriod CreateBlackout()
        {
            return new BlackoutPeriod()
            {
                AlertKey = AlertKey,
                ApplyToTag = ApplyToTag ?? DBADashTagSet.AllInstances(),
                ApplyToInstance = ApplyToInstance,
                ApplyToInstanceID = ApplyToInstanceID,
            };
        }

        public static AlertRuleBase GetRule(int ruleID)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("Alert.Rules_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@RuleID", ruleID);
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            if (rdr.Read())
            {
                return GetRule(rdr.GetInt32("RuleID"),
                     Enum.Parse<RuleTypes>(rdr.GetString("Type"), true),
                    Convert.ToInt16(rdr.GetByte("Priority")),
                    rdr.GetInt32("ApplyToTagID"),
                    rdr.IsDBNull("Threshold") ? null : rdr.GetDecimal("Threshold"),
                    rdr.IsDBNull("EvaluationPeriodMins") ? null : rdr.GetInt32("EvaluationPeriodMins"),
                    rdr.GetBoolean("IsActive"),
                    rdr.IsDBNull("Details") ? null : rdr.GetString("Details"),
                    rdr.GetString("ApplyToTag"),
                    rdr.IsDBNull("ApplyToInstanceID") ? null : rdr.GetInt32("ApplyToInstanceID"),
                    rdr.IsDBNull("ApplyToInstanceID") ? null : Convert.ToString(rdr["ApplyToInstance"]),
                (string)rdr["Notes"].DBNullToNull(),
                     (bool)rdr["ApplyToHidden"],
                rdr.IsDBNull("GroupID") ? 0 : rdr.GetInt32("GroupID"),
                rdr.IsDBNull("ApplyToTagIDs") ? null : rdr.GetString("ApplyToTagIDs"),
                rdr.IsDBNull("NotifyAfterMins") ? null : rdr.GetInt32("NotifyAfterMins"),
                rdr.IsDBNull("ResolveAfterMins") ? null : rdr.GetInt32("ResolveAfterMins"));
            }
            else
            {
                throw new Exception("Rule not found");
            }
        }

        public static AlertRuleBase GetRule(int ruleID, RuleTypes ruleType, short priority, int applyToTagID, decimal? threshold,
            int? evaluationPeriodMins, bool isActive, string details, string applyToTag, int? applyToInstanceId,
            string applyToInstance, string notes, bool applyToHidden, int groupID = 0, string applyToTagIDs = null,
            int? notifyAfterMins = null, int? resolveAfterMins = null)
        {
            AlertRuleBase rule = ruleType switch
            {
                RuleTypes.CPU => new CPURule(),
                RuleTypes.Wait => string.IsNullOrEmpty(details) ? new WaitRule() : JsonConvert.DeserializeObject<WaitRule>(details),
                RuleTypes.AGHealth => new AGHealthRule(),
                RuleTypes.Counter => string.IsNullOrEmpty(details) ? new CounterRule() : JsonConvert.DeserializeObject<CounterRule>(details),
                RuleTypes.DatabaseStatus => string.IsNullOrEmpty(details) ? new DatabaseStatusRule() : JsonConvert.DeserializeObject<DatabaseStatusRule>(details),
                RuleTypes.DriveSpace => string.IsNullOrEmpty(details) ? new DriveSpaceRule() : JsonConvert.DeserializeObject<DriveSpaceRule>(details),
                RuleTypes.CollectionDates => string.IsNullOrEmpty(details) ? new CollectionDatesRule() : JsonConvert.DeserializeObject<CollectionDatesRule>(details),
                RuleTypes.AgentJob => string.IsNullOrEmpty(details) ? new AgentJobRule() : JsonConvert.DeserializeObject<AgentJobRule>(details),
                RuleTypes.Offline => string.IsNullOrEmpty(details) ? new OfflineRule() : JsonConvert.DeserializeObject<OfflineRule>(details),
                RuleTypes.Restart => string.IsNullOrEmpty(details) ? new RestartRule() : JsonConvert.DeserializeObject<RestartRule>(details),
                RuleTypes.BackupAlert => string.IsNullOrEmpty(details) ? new BackupAlertRule() : JsonConvert.DeserializeObject<BackupAlertRule>(details),
                RuleTypes.SQLAgentAlert => string.IsNullOrEmpty(details) ? new SQLAgentAlertRule() : JsonConvert.DeserializeObject<SQLAgentAlertRule>(details),
                RuleTypes.AgentNotRunning=> string.IsNullOrEmpty(details) ? new AgentNotRunningRule() : JsonConvert.DeserializeObject<AgentNotRunningRule>(details),
                RuleTypes.CustomSql => string.IsNullOrEmpty(details) ? new CustomSqlRule() : JsonConvert.DeserializeObject<CustomSqlRule>(details),
                RuleTypes.FailedLogins => new FailedLoginsRule(),
                RuleTypes.DatabaseMail => string.IsNullOrEmpty(details) ? new DatabaseMailRule() : JsonConvert.DeserializeObject<DatabaseMailRule>(details),
                RuleTypes.AzureDBSpace => string.IsNullOrEmpty(details) ? new AzureDBSpaceRule() : JsonConvert.DeserializeObject<AzureDBSpaceRule>(details),
                RuleTypes.ElasticPoolSpace => string.IsNullOrEmpty(details) ? new ElasticPoolSpaceRule() : JsonConvert.DeserializeObject<ElasticPoolSpaceRule>(details),
                RuleTypes.ServiceBroker => string.IsNullOrEmpty(details) ? new ServiceBrokerRule() : JsonConvert.DeserializeObject<ServiceBrokerRule>(details),
                RuleTypes.ElasticJob => string.IsNullOrEmpty(details) ? new ElasticJobRule() : JsonConvert.DeserializeObject<ElasticJobRule>(details),
                RuleTypes.FCIFailover => string.IsNullOrEmpty(details) ? new FCIFailoverRule() : JsonConvert.DeserializeObject<FCIFailoverRule>(details),
                RuleTypes.FCINodeStatus => string.IsNullOrEmpty(details) ? new FCINodeStatusRule() : JsonConvert.DeserializeObject<FCINodeStatusRule>(details),
                _ => throw new NotImplementedException()
            };
            rule.RuleID = ruleID;
            rule.Priority = (Alert.Priorities)priority;
            rule.ApplyToTag = applyToTagID switch
            {
                DBADashTagSet.MultipleTagsID => DBADashTagSet.Load(Common.ConnectionString, applyToTagIDs),
                <= 0 => DBADashTagSet.AllInstances(),
                _ => DBADashTagSet.FromTag(new DBADashTag { TagID = applyToTagID, TagName = applyToTag.Split(":")[0], TagValue = applyToTag.Split(":")[1] })
            };
            rule.EvaluationPeriodMins = evaluationPeriodMins;
            rule.IsActive = isActive;
            rule.Threshold = threshold;
            rule.ApplyToInstanceID = applyToInstanceId;
            rule.ApplyToInstance = applyToInstance;
            rule.Notes = notes;
            rule.ApplyToHidden = applyToHidden;
            rule.GroupID = groupID;
            rule.NotifyAfterMins = notifyAfterMins;
            rule.ResolveAfterMins = resolveAfterMins;
            return rule;
        }
    }
}