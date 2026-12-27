using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using Microsoft.Data.SqlClient;

namespace DBADash.Reports
{
    /// <summary>The options of a scheduled report from the app - stored with the daily report's settings</summary>
    public class ScheduledReportOptions
    {
        public const int DefaultMaxRows = 100;
        public const int MaxMaxRows = 1000;

        /// <summary>The instance the report was open for.  Null for a report across instances, which takes the schedule's tag scope</summary>
        public int? InstanceID { get; set; }
        public string InstanceName { get; set; }
        public int? DatabaseID { get; set; }
        public string DatabaseName { get; set; }

        /// <summary>The period a report with @FromDate and @ToDate covers, up to when it runs</summary>
        public int PeriodMinutes { get; set; } = 1440;

        /// <summary>The report takes a period / the instances in the schedule's scope, so the app asks for them</summary>
        public bool HasPeriod { get; set; } = true;
        public bool HasScope { get; set; } = true;

        /// <summary>The periods offered in the app</summary>
        public static readonly int[] Periods = { 60, 180, 360, 720, 1440, 2880, 10080, 20160, 43200, 129600 };

        /// <summary>The shortest of the periods that covers the time span</summary>
        public static int NearestPeriod(TimeSpan period) => Periods.FirstOrDefault(p => p >= Math.Floor(period.TotalMinutes), Periods[^1]);

        /// <summary>Rows of each result set in the email itself.  The attachment has them all</summary>
        public int MaxRows { get; set; } = DefaultMaxRows;
        public bool AttachExcel { get; set; } = true;
        /// <summary>Don't send the report when it has no rows</summary>
        public bool SkipWhenEmpty { get; set; }

        /// <summary>Include the report's charts, where it has any</summary>
        public bool IncludeCharts { get; set; } = true;

        /// <summary>Parameters set in the app.  The rest take the procedure's defaults, or come from the scope and period</summary>
        public List<ReportParameterValue> Parameters { get; set; } = new();

        /// <summary>The columns and tables as they were on screen when the report was scheduled.  Null to follow the report's saved layout</summary>
        public ReportView View { get; set; }

        /// <summary>"SERVER1 / DB1", or null for a report across instances</summary>
        public string InstanceDescription => InstanceID == null ? null : string.IsNullOrEmpty(DatabaseName) ? InstanceName : $"{InstanceName} / {DatabaseName}";
    }

    /// <summary>A parameter's value as text, so it's read back as the type the procedure takes wherever the service runs</summary>
    public class ReportParameterValue
    {
        public string Name { get; set; }
        public string Type { get; set; }
        /// <summary>Null for NULL</summary>
        public string Value { get; set; }

        /// <summary>The parameter's value, or null for a type that can't be stored (a table)</summary>
        public static ReportParameterValue FromParameter(SqlParameter p)
        {
            if (p.SqlDbType == SqlDbType.Structured) return null;
            return new ReportParameterValue
            {
                Name = p.ParameterName,
                Type = p.SqlDbType.ToString(),
                Value = p.Value is null or DBNull ? null : ToText(Convert(p.Value, p.SqlDbType, CultureInfo.CurrentCulture))
            };
        }

        public SqlParameter ToParameter()
        {
            var type = Enum.Parse<SqlDbType>(Type);
            return new SqlParameter(Name, type) { Value = Value == null ? DBNull.Value : Convert(Value, type, CultureInfo.InvariantCulture) };
        }

        private static string ToText(object value) => value switch
        {
            DateTime d => d.ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("o", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };

        private static object Convert(object value, SqlDbType type, CultureInfo culture)
        {
            var text = value as string;
            return type switch
            {
                SqlDbType.UniqueIdentifier when text != null => Guid.Parse(text),
                SqlDbType.DateTimeOffset when text != null => DateTimeOffset.Parse(text, culture),
                // With the app's offset, rather than the service's when it's read back
                SqlDbType.DateTimeOffset when value is DateTime date => new DateTimeOffset(date),
                SqlDbType.DateTime or SqlDbType.DateTime2 when text != null => DateTime.Parse(text, culture, DateTimeStyles.RoundtripKind),
                SqlDbType.Bit when text != null => text == "1" || (text != "0" && bool.Parse(text)),
                SqlDbType.Bit => System.Convert.ToBoolean(value, culture),
                SqlDbType.TinyInt or SqlDbType.SmallInt or SqlDbType.Int or SqlDbType.BigInt => System.Convert.ToInt64(value, culture),
                SqlDbType.Decimal or SqlDbType.Money => System.Convert.ToDecimal(value, culture),
                SqlDbType.Float => System.Convert.ToDouble(value, culture),
                _ => value
            };
        }
    }

    /// <summary>
    /// The reports that can be scheduled.  The service runs a scheduled report with its own permissions, so it's limited to user reports and
    /// these system reports, whatever is saved in the schedule.  Left out: community tools, which run on the monitored instance, and reports
    /// that only make sense as part of something else in the app (one session's cursors, one alert's notifications...).
    /// </summary>
    public static class SchedulableReports
    {
        public const string UserReportSchema = "UserReport";

        /// <summary>
        /// What the Performance report is saved as.  Its charts load their own data rather than from a procedure, and this is the first one's,
        /// so it's also what someone needs access to for the report
        /// </summary>
        public const string PerformanceReportProcedure = "CPU_Get";

        /// <summary>Parameters set from the schedule's period</summary>
        public static readonly string[] PeriodParameters = { "@FromDate", "@ToDate", "@EventsFromDate", "@EventsToDate" };

        private static readonly HashSet<string> SystemReports = new(StringComparer.OrdinalIgnoreCase)
        {
            "Alert.ActiveAlerts_Get", "Alert.ClosedAlerts_Get", "Alert.Rules_Get",
            "dbo.AgentJobsReport_Get", "dbo.AvailabilityGroup_Get", "dbo.AvailabilityGroupSummary_Get", "dbo.BackupReport_Get", "dbo.CollectionErrorLog_Get",
            "dbo.CollectionHealth_Get", "dbo.CollectionPerformance_Get", "dbo." + PerformanceReportProcedure, "dbo.DatabaseExtendedProperties_Get",
            "dbo.DatabaseExtendedPropertiesHistory_Get", "dbo.DatabaseFinder_Get", "dbo.DBFilesReport_Get", "dbo.DBOptionsDetail_Get", "dbo.DBOptionsSummary_Get",
            "dbo.DBSpace_Get", "dbo.DeadlockCharts_Get", "dbo.DeadlockSummary_Get", "dbo.DeletedDatabases_Get", "dbo.DeletedInstances_Get", "dbo.DrivesReport_Get",
            "dbo.ElasticJobHistory_Get", "dbo.ElasticJobsReport_Get", "dbo.ElasticJobSteps_Get", "dbo.FailedLogins_Get", "dbo.FailoverClusterReport_Get", "dbo.FlushPlanLog_Get",
            "dbo.IdentityColumnsReport_Get", "dbo.InstanceRestarts_Get", "dbo.JobHistory_Get", "dbo.KillSessionLog_Get", "dbo.LastBackup_Get", "dbo.LastGoodCheckDBReport_Get", "dbo.LatchStats_Get", "dbo.MissingIndexes_Get", "dbo.DuplicateIndexes_Get", "dbo.UnusedIndexes_Get", "dbo.IndexFindings_Get",
            "dbo.LogShippingReport_Get", "dbo.NewDatabases_Get", "dbo.OfflineInstances_Get", "dbo.OfflineInstancesReport_Get", "dbo.OSLoadedModulesReport_Get", "dbo.OSLoadedModuleSummaryReport_Get",
            "dbo.QueryStats_Get", "dbo.QueryStatsCharts_Get", "dbo.RunningJobsReport_Get", "dbo.SecurityCheckReport_Get", "dbo.ServerRoleMembers_Get", "dbo.ServerServices_Get",
            "dbo.ServiceBrokerReport_Get", "dbo.ServiceStats_Get", "dbo.SpinlockStats_Get", "dbo.SQLLoginPasswordAge_Get", "dbo.SQLPatchingReport_Get", "dbo.TableSize_Get",
            "dbo.TableSizeHistory_Get", "dbo.TempDBConfigReport_Get", "dbo.TLSCertificate_Get", "dbo.UserActionLog_Get"
        };

        public static bool IsSchedulable(string schemaName, string procedureName) =>
            !string.IsNullOrEmpty(procedureName) &&
            (string.Equals(schemaName, UserReportSchema, StringComparison.OrdinalIgnoreCase) || SystemReports.Contains($"{schemaName}.{procedureName}"));

        public static bool IsPerformanceReport(string schemaName, string procedureName) =>
            string.Equals($"{schemaName}.{procedureName}", "dbo." + PerformanceReportProcedure, StringComparison.OrdinalIgnoreCase);

        /// <summary>Schema and name</summary>
        public static IReadOnlyCollection<string> SystemReportProcedures => SystemReports;
    }
}
