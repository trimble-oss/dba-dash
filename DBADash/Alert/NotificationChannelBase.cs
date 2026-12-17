using DBADash;
using DBADash.Alert;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using Serilog;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Runtime.Caching;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Alert = DBADash.Alert.Alert;

namespace DBADashGUI.DBADashAlerts
{
    public abstract class NotificationChannelBase : IValidatableObject
    {
        private static readonly Guid ClassGuid = new("B5AA3F37-6A53-4852-9364-DF117CC0579A");

        [JsonIgnore]
        [Category("DBA Dash Notification Channel")]
        public abstract NotificationChannelTypes NotificationChannelType { get; }

        /// <summary>Email channels only: the shared Email Server the channel sends through.  Null: the channel's own settings</summary>
        [JsonIgnore]
        [Browsable(false)]
        public virtual int? EmailServerID { get; set; }

        public enum NotificationChannelTypes
        {
            Webhook = 1,
            Email = 2,
            Slack = 3,
            PagerDuty = 4,
            AWSDevOps = 5,
            Teams = 6
        }

        [JsonIgnore]
        [Browsable(false)]
        public int? ChannelID { get; set; }

        [JsonIgnore]
        [Description("Name of the notification channel for identification purposes in DBA Dash")]
        [DisplayName("Channel Name (Required)")]
        [Category("DBA Dash Notification Channel")]
        public string ChannelName { get; set; }

        [JsonIgnore]
        [DisplayName("Disable From")]
        [Category("Enable/Disable")]
        [Description("Option to disable the notification channel from the specified date.")]
        public DateTime? DisableFrom { get; set; }

        [JsonIgnore]
        [DisplayName("Disable To")]
        [Category("Enable/Disable")]
        [Description("Option to disable the notification channel until specified date.")]
        public DateTime? DisableTo { get; set; }

        [Category("DBA Dash Notification Channel")]
        [JsonIgnore] public List<NotificationChannelSchedule> Schedules { get; set; }

        [DisplayName("Alert Consolidation Threshold"), Description("Number of alerts that result in a consolidated alert message to reduce the number of notifications."), DefaultValue(DefaultAlertConsolidationThreshold)]
        [Category("DBA Dash Notification Channel")]
        public virtual int? AlertConsolidationThreshold { get; set; }

        [JsonIgnore]
        [Description("Option to enable/disable notifications when alert is acknowledged in DBA Dash.")]
        [DisplayName("Acknowledged Notification)")]
        [Category("DBA Dash Notification Channel")]
        public bool AcknowledgedNotification { get; set; } = true;

        [JsonIgnore]
        [DisplayName("Notification Channel Groups")]
        [Description("The groups this channel belongs to. It receives alerts from the rules in any of them. To alert several teams, add each team's channel to a shared group and assign the rule to it.")]
        [Category("DBA Dash Notification Channel")]
        // Named by string: the picker lives in the GUI assembly (DBADash), which this assembly can't reference
        [Editor("DBADashGUI.DBADashAlerts.NotificationChannelGroupsEditor, DBADash", "System.Drawing.Design.UITypeEditor, System.Drawing")]
        public IReadOnlyList<int> GroupIDs { get; set; } = new[] { DefaultGroupID };

        /// <summary>The group for channels and rules that haven't been assigned to another</summary>
        public const int DefaultGroupID = 0;

        public const int DefaultAlertConsolidationThreshold = 5;

        [Browsable(false)]
        [JsonIgnore]
        public virtual bool IncludeNotificationCountInMessage => true;

        /// <summary>
        /// False for channels where each alert must be sent individually (e.g. incident systems that
        /// need one incident per instance/alert), so AlertConsolidationThreshold is ignored.
        /// </summary>
        [Browsable(false)]
        [JsonIgnore]
        public virtual bool SupportsConsolidation => true;

        protected NotificationChannelBase()
        {
            Schedules = new() { new NotificationChannelSchedule() };
        }

        public async Task SendNotificationAsync(Alert alert, string connectionString)
        {
            Log.Information("Sending alert notification to {ChannelName}", ChannelName);
            try
            {
                await InternalSendNotificationAsync(alert, connectionString);
                await UpdateLastNotified(alert, connectionString, string.Empty);
            }
            catch (Exception ex)
            {
                await UpdateLastNotified(alert, connectionString, ex.Message);
                throw;
            }
        }

        public async Task UpdateLastNotified(Alert alert, string connectionString, string errorMessage)
        {
            if (string.IsNullOrEmpty(connectionString) || alert.AlertID <= 0) return;
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync();
            await using var cmd = new SqlCommand("Alert.AlertNotification_Upd", cn)
            { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@AlertID", alert.AlertID);
            cmd.Parameters.AddWithValue("@NotificationChannelID", ChannelID);
            cmd.Parameters.AddWithValue("@NotificationMessage", alert.NotificationLogMessage ?? alert.Message);
            if (!string.IsNullOrEmpty(errorMessage))
            {
                cmd.Parameters.AddWithValue("@ErrorMessage", errorMessage);
            }
            await cmd.ExecuteNonQueryAsync();
        }

        protected abstract Task InternalSendNotificationAsync(Alert alert, string connectionString);

        public void Save(string connectionString)
        {
            Validator.ValidateObject(this, new ValidationContext(this), true);
            if (ChannelID == null)
            {
                AddChannel(connectionString);
            }
            else
            {
                UpdateChannel(connectionString);
            }

            SaveSchedules(connectionString);
        }

        public string GetChannelDetails() => GetChannelDetailsJson().EncryptString(ClassGuid + ChannelName);

        /// <summary>The channel's settings as JSON, before they are encrypted</summary>
        internal string GetChannelDetailsJson() => JsonConvert.SerializeObject(this);

        private void SaveSchedules(string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannelSchedule_Upd", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@NotificationChannelID", ChannelID);
            cmd.Parameters.AddWithValue("@Schedules", GetSchedulesDataTable());
            cmd.ExecuteNonQuery();
        }

        private DataTable GetSchedulesDataTable()
        {
            var dt = new DataTable();
            dt.Columns.Add("AlertNotificationLevel", typeof(short));
            dt.Columns.Add("RetriggerThresholdMins", typeof(int));
            dt.Columns.Add("ApplyToTagID", typeof(int));
            dt.Columns.Add("TimeFrom", typeof(TimeSpan));
            dt.Columns.Add("TimeTo", typeof(TimeSpan));
            dt.Columns.Add("Monday", typeof(bool));
            dt.Columns.Add("Tuesday", typeof(bool));
            dt.Columns.Add("Wednesday", typeof(bool));
            dt.Columns.Add("Thursday", typeof(bool));
            dt.Columns.Add("Friday", typeof(bool));
            dt.Columns.Add("Saturday", typeof(bool));
            dt.Columns.Add("Sunday", typeof(bool));
            dt.Columns.Add("TimeZone", typeof(string));
            foreach (var s in Schedules)
            {
                var r = dt.NewRow();
                r["AlertNotificationLevel"] = (int)s.AlertNotificationLevel;
                r["RetriggerThresholdMins"] = s.RetriggerThresholdMins;
                r["ApplyToTagID"] = s.ApplyToTag?.TagID ?? -1;
                r["TimeFrom"] = s.TimeFrom == null ? DBNull.Value : s.TimeFrom.Value.ToTimeSpan();
                r["TimeTo"] = s.TimeTo == null ? DBNull.Value : s.TimeTo.Value.ToTimeSpan();
                r["Monday"] = s.Monday;
                r["Tuesday"] = s.Tuesday;
                r["Wednesday"] = s.Wednesday;
                r["Thursday"] = s.Thursday;
                r["Friday"] = s.Friday;
                r["Saturday"] = s.Saturday;
                r["Sunday"] = s.Sunday;
                r["TimeZone"] = s.TimeZoneAsString();
                dt.Rows.Add(r);
            }

            return dt;
        }

        private SqlParameter GetGroupIDsParameter()
        {
            var dt = new DataTable();
            dt.Columns.Add("ID", typeof(int));
            foreach (var groupID in (GroupIDs ?? Array.Empty<int>()).Distinct())
            {
                dt.Rows.Add(groupID);
            }
            return new SqlParameter("@GroupIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = dt };
        }

        private static IReadOnlyList<int> ParseGroupIDs(string groupIDs) =>
            string.IsNullOrEmpty(groupIDs)
                ? new[] { DefaultGroupID }
                : groupIDs.Split(',').Select(id => int.Parse(id, CultureInfo.InvariantCulture)).ToArray();

        public void Delete(string connectionString)
        {
            if (ChannelID == null)
            {
                throw new ArgumentException("Channel ID is NULL");
            }
            Delete(connectionString, (int)ChannelID);
        }

        public static void Delete(string connectionString, int channelId)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannel_Del", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@NotificationChannelID", channelId);
            cmd.ExecuteNonQuery();
        }

        private void UpdateChannel(string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannel_Upd", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@NotificationChannelID", ChannelID);
            cmd.Parameters.AddWithValue("@ChannelName", ChannelName);
            cmd.Parameters.AddWithValue("@DisableFrom", DisableFrom);
            cmd.Parameters.AddWithValue("@DisableTo", DisableTo);
            cmd.Parameters.AddWithValue("@NotificationChannelTypeID", NotificationChannelType);
            cmd.Parameters.AddWithValue("@ChannelDetails", GetChannelDetails());
            cmd.Parameters.AddWithValue("@AcknowledgedNotification", AcknowledgedNotification);
            cmd.Parameters.Add(GetGroupIDsParameter());
            cmd.Parameters.AddWithValue("@EmailServerID", (object)EmailServerID ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private void AddChannel(string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannel_Add", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@ChannelName", ChannelName);
            cmd.Parameters.AddWithValue("@DisableFrom", DisableFrom);
            cmd.Parameters.AddWithValue("@DisableTo", DisableTo);
            cmd.Parameters.AddWithValue("@ChannelDetails", GetChannelDetails());
            cmd.Parameters.AddWithValue("@NotificationChannelTypeID", NotificationChannelType);
            cmd.Parameters.AddWithValue("@AcknowledgedNotification", AcknowledgedNotification);
            cmd.Parameters.Add(GetGroupIDsParameter());
            cmd.Parameters.AddWithValue("@EmailServerID", (object)EmailServerID ?? DBNull.Value);
            var pChannelID = new SqlParameter("@NotificationChannelID", SqlDbType.Int)
            { Direction = ParameterDirection.Output };
            cmd.Parameters.Add(pChannelID);
            cmd.ExecuteNonQuery();
            ChannelID = (int)pChannelID.Value;
        }

        private const string DataMaskedString = "xxxx";

        public static NotificationChannelBase GetChannel(int channelId, string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannel_Get", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@NotificationChannelID", channelId);
            var rdr = cmd.ExecuteReader();
            if (rdr.Read())
            {
                var channelType = (NotificationChannelTypes)Convert.ToInt32(rdr["NotificationChannelTypeID"]);
                var channelName = (string)rdr["ChannelName"];
                var channelDetails = (string)rdr["ChannelDetails"];
                if (channelDetails == DataMaskedString)
                {
                    throw new Exception("Insufficient permission to access notification channel details");
                }
                try
                {
                    channelDetails = channelDetails.DecryptString(ClassGuid + channelName);
                }
                catch
                {
                    //Ignore. Might be plain text
                }
                NotificationChannelBase channel = channelType switch
                {
                    NotificationChannelTypes.Webhook => JsonConvert
                        .DeserializeObject<WebhookNotificationChannel>(channelDetails),
                    NotificationChannelTypes.Email => JsonConvert.DeserializeObject<EmailNotificationChannel>(channelDetails),
                    NotificationChannelTypes.Slack => JsonConvert.DeserializeObject<SlackNotificationChannel>(channelDetails),
                    NotificationChannelTypes.PagerDuty => JsonConvert.DeserializeObject<PagerDutyNotificationChannel>(channelDetails),
                    NotificationChannelTypes.AWSDevOps => JsonConvert.DeserializeObject<AWSDevOpsNotificationChannel>(channelDetails),
                    NotificationChannelTypes.Teams => JsonConvert.DeserializeObject<TeamsNotificationChannel>(channelDetails),
                    _ => throw new NotImplementedException($"Channel type {channelType} hasn't been implemented.")
                };

                channel.ChannelID = (int)rdr["NotificationChannelID"];
                channel.ChannelName = (string)rdr["ChannelName"];
                channel.DisableFrom = rdr["DisableFrom"] == DBNull.Value
                    ? null
                    : (DateTime)rdr["DisableFrom"];
                channel.DisableTo = rdr["DisableTo"] == DBNull.Value ? null : (DateTime)rdr["DisableTo"];
                channel.Schedules = GetSchedules(channelId, connectionString);
                channel.AcknowledgedNotification = (bool)rdr["AcknowledgedNotification"];
                channel.GroupIDs = ParseGroupIDs(rdr["GroupIDs"] as string);
                channel.EmailServerID = rdr["EmailServerID"] == DBNull.Value ? null : Convert.ToInt32(rdr["EmailServerID"]);
                if (channel is EmailNotificationChannel { EmailServerID: null } email)
                {
                    email.LegacyServer = EmailNotificationChannel.LegacySettings(channelDetails);
                }
                return channel;
            }
            else
            {
                throw new ArgumentException($"Notification Channel {channelId} not found");
            }
        }

        public static NotificationChannelBase CreateChannel(NotificationChannelTypes type)
        {
            return type switch
            {
                NotificationChannelTypes.Webhook => new WebhookNotificationChannel(),
                NotificationChannelTypes.Email => new EmailNotificationChannel(),
                NotificationChannelTypes.Slack => new SlackNotificationChannel(),
                NotificationChannelTypes.PagerDuty => new PagerDutyNotificationChannel(),
                NotificationChannelTypes.AWSDevOps => new AWSDevOpsNotificationChannel(),
                NotificationChannelTypes.Teams => new TeamsNotificationChannel(),
                _ => throw new NotImplementedException($"Channel type {type} hasn't been implemented.")
            };
        }

        public static NotificationChannelBase GetChannelWithCaching(int notificationChannelId, string connectionString, int expirationSeconds = 600)
        {
            var cacheKey = $"NotificationChannel_{notificationChannelId}" + EncryptText.GetShortHash(connectionString);
            ObjectCache cache = MemoryCache.Default;

            // Try to get the channel from the cache
            if (cache[cacheKey] is NotificationChannelBase cachedChannel)
            {
                return cachedChannel;
            }
            else
            {
                // If the channel is not in the cache, fetch it from the database & add it to the cache with specified expiration (default 10mins)
                var channel = GetChannel(notificationChannelId, connectionString);

                var policy = new CacheItemPolicy
                {
                    AbsoluteExpiration = DateTimeOffset.Now.AddSeconds(expirationSeconds)
                };
                cache.Set(cacheKey, channel, policy);

                return channel;
            }
        }

        public static List<NotificationChannelSchedule> GetSchedules(int channelId, string connectionString)
        {
            var schedules = new List<NotificationChannelSchedule>();
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("Alert.NotificationChannelSchedule_Get", cn)
            { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("@NotificationChannelID", channelId);
            var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                var schedule = new NotificationChannelSchedule
                {
                    ApplyToTag = new DBADashTag()
                    {
                        TagID = (int)rdr["ApplyToTagID"],
                        TagName = rdr["TagName"] == DBNull.Value ? string.Empty : (string)rdr["TagName"],
                        TagValue = rdr["TagValue"] == DBNull.Value ? string.Empty : (string)rdr["TagValue"]
                    },
                    AlertNotificationLevel = (Alert.Priorities)Convert.ToInt16(rdr["AlertNotificationLevel"]),
                    Monday = (bool)rdr["Monday"],
                    Tuesday = (bool)rdr["Tuesday"],
                    Wednesday = (bool)rdr["Wednesday"],
                    Thursday = (bool)rdr["Thursday"],
                    Friday = (bool)rdr["Friday"],
                    Saturday = (bool)rdr["Saturday"],
                    Sunday = (bool)rdr["Sunday"],
                    TimeFrom = rdr["TimeFrom"] == DBNull.Value ? null : TimeOnly.FromTimeSpan((TimeSpan)rdr["TimeFrom"]),
                    TimeTo = rdr["TimeTo"] == DBNull.Value ? null : TimeOnly.FromTimeSpan((TimeSpan)rdr["TimeTo"]),
                    RetriggerThresholdMins = (int)rdr["RetriggerThresholdMins"],
                    TimeZone = ScheduleBase.TimeZoneFromString(((string)rdr["TimeZone"]))
                };
                schedules.Add(schedule);
            }

            return schedules;
        }

        public abstract IEnumerable<ValidationResult> Validate(ValidationContext validationContext);

        protected virtual IEnumerable<ValidationResult> ValidateBase(ValidationContext validationContext)
        {
            if (string.IsNullOrEmpty(ChannelName))
            {
                yield return new ValidationResult("Channel Name is required");
            }
        }

        public List<string> Placeholders => new List<string>
        {
            "{Title}",
            "{Instance}",
            "{ConnectionID}",
            "{InstanceAndConnectionID}",
            "{AlertKey}",
            "{Action}",
            "{Text}",
            "{Icon}",
            "{IconUrl}",
            "{Emoji}",
            "{ThreadKey}",
            "{Priority}",
            "{PriorityBucket}",
            "{TriggerDate}",
            "{Now}",
            "{CloudProvider}",
            "{CloudResourceID}",
            "{CloudRegion}",
            "{CloudAccountID}"
        };

        public string ReplacePlaceholders(Alert alert, string template) =>
            ReplacePlaceholders(alert, template, EscapeText);

        /// <summary>
        /// Replaces the supported placeholders in <paramref name="template"/>.
        /// The <paramref name="escape"/> function is applied to each replacement value;
        /// pass the identity function (e.g. for HTTP header values) when the output is
        /// not JSON and must not be escaped.
        /// </summary>
        public string ReplacePlaceholders(Alert alert, string template, Func<string, string> escape)
        {
            escape ??= s => s;
            var result = template.Replace("{Title}", escape($"{alert.AlertName}[{alert.Status}]"), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{ConnectionID}", escape(alert.ConnectionID), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Instance}", escape(alert.InstanceDisplayName), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{InstanceAndConnectionID}", escape(alert.InstanceDisplayNameAndConnectionID), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{AlertKey}", escape(alert.AlertName), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Action}", escape(alert.Action), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Text}", escape(alert.Message), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Icon}", alert.GetIcon(), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{IconUrl}", alert.GetIconUrl(), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Emoji}", alert.GetEmoji(), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{ThreadKey}", escape(alert.ThreadKey), StringComparison.InvariantCultureIgnoreCase)
                // {PriorityBucket} must be replaced before {Priority} would be a prefix match; the
                // trailing brace makes them distinct, but replacing the longer token first is safest.
                .Replace("{PriorityBucket}", escape(alert.PriorityBucket), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{Priority}", escape(alert.Priority.ToString()), StringComparison.InvariantCultureIgnoreCase)
                // Cloud values come from collected instance metadata (AWS/Azure) and are empty when not available
                .Replace("{CloudProvider}", escape(alert.CloudProvider ?? string.Empty), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{CloudResourceID}", escape(alert.CloudResourceID ?? string.Empty), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{CloudRegion}", escape(alert.CloudRegion ?? string.Empty), StringComparison.InvariantCultureIgnoreCase)
                .Replace("{CloudAccountID}", escape(alert.CloudAccountID ?? string.Empty), StringComparison.InvariantCultureIgnoreCase);

            result = ReplaceDate(alert.TriggerDate.ToUtcDateTimeOffset(), result, "{TriggerDate}", escape);
            result = ReplaceDate(DateTimeOffset.UtcNow, result, "{Now}", escape);
            return result;
        }

        private string ReplaceDate(DateTimeOffset offsetDate, string text, string placeholder, Func<string, string> escape)
        {
            escape ??= s => s;
            // Extract placeholder name without braces (e.g., "TriggerDate" from "{TriggerDate}")
            var placeholderName = placeholder.Trim('{', '}');

            // Escape the placeholder name for use in regex to handle special characters
            var escapedPlaceholderName = Regex.Escape(placeholderName);

            // Build regex pattern to match {PlaceholderName:TimeZoneId}
            // Pattern matches: opening brace, placeholder name, colon, timezone id (any chars except closing brace), closing brace
            var pattern = $@"\{{{escapedPlaceholderName}:([^}}]+)\}}";

            // Handle date with timezone conversion {PlaceholderName:TimeZoneId}
            var result = Regex.Replace(text, pattern, match =>
            {
                var timeZoneId = match.Groups[1].Value;
                try
                {
                    var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                    var convertedTime = TimeZoneInfo.ConvertTime(offsetDate, timeZone);
                    return escape(convertedTime.ToStandardString());
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to convert {Placeholder} to timezone {TimeZoneId}", placeholder, timeZoneId);
                    // Return the original placeholder to make the error visible
                    return match.Value;
                }
            }, RegexOptions.IgnoreCase | RegexOptions.Compiled);

            // Handle default date (UTC)
            result = result.Replace(placeholder, escape(offsetDate.ToStandardString()), StringComparison.InvariantCultureIgnoreCase);

            return result;
        }

        public virtual string EscapeText(string text) => text;

        public static string EscapeTextJson(string text)
        {
            // Serialize the text to a JSON string, which handles escaping.
            // and trim the leading and trailing double quotes from the serialized string.
            return System.Text.Json.JsonSerializer.Serialize(text).Trim('"');
        }
    }
}