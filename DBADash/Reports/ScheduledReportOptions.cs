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

        /// <summary>Parameters set in the app.  The rest take the procedure's defaults, or come from the scope and period</summary>
        public List<ReportParameterValue> Parameters { get; set; } = new();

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
    /// these system reports, whatever is saved in the schedule.  Left out: reports with colours worked out in the GUI's code, reports of charts,
    /// and community tools, which run on the monitored instance.
    /// </summary>
    public static class SchedulableReports
    {
        public const string UserReportSchema = "UserReport";

        private static readonly HashSet<string> SystemReports = new(StringComparer.OrdinalIgnoreCase)
        {
            "AgentJobsReport_Get", "BackupReport_Get", "DatabaseExtendedProperties_Get", "DatabaseFinder_Get", "DeadlockSummary_Get", "DeletedDatabases_Get",
            "ElasticJobsReport_Get", "FailedLogins_Get", "FlushPlanLog_Get", "IdentityColumnsReport_Get", "KillSessionLog_Get", "LastBackup_Get",
            "LogShippingReport_Get", "NewDatabases_Get", "OSLoadedModulesReport_Get", "OSLoadedModuleSummaryReport_Get", "QueryStats_Get", "ServerRoleMembers_Get",
            "ServerServices_Get", "ServiceBrokerReport_Get", "SQLLoginPasswordAge_Get", "TableSize_Get", "UserActionLog_Get"
        };

        public static bool IsSchedulable(string schemaName, string procedureName) =>
            !string.IsNullOrEmpty(procedureName) &&
            (string.Equals(schemaName, UserReportSchema, StringComparison.OrdinalIgnoreCase) ||
             (string.Equals(schemaName, "dbo", StringComparison.OrdinalIgnoreCase) && SystemReports.Contains(procedureName)));

        public static IReadOnlyCollection<string> SystemReportProcedures => SystemReports.ToList();
    }
}
