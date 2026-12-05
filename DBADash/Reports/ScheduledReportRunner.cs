using DBADash.DailyReport;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Reports
{
    /// <summary>Runs a report from the app for its schedule, with the parameters the app would give it, and lays it out as an email</summary>
    public static class ScheduledReportRunner
    {
        private const int CommandTimeout = 300;

        /// <summary>An instance that doesn't exist.  Procedures take an empty @InstanceIDs to mean every instance, so "none" needs a value</summary>
        private const int NoInstance = 0;

        public static async Task<DailyReportContent> BuildAsync(DailyReportConfig config, string connectionString, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            if (!SchedulableReports.IsSchedulable(config.ReportSchemaName, config.ReportProcedureName))
            {
                throw new InvalidOperationException($"Report {config.ReportSchemaName}.{config.ReportProcedureName} can't be scheduled.");
            }
            var options = config.Settings?.Report ?? new ScheduledReportOptions();
            var layout = ReportLayout.FromJson(config.ReportLayout).ApplyView(options.View);

            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(cancellationToken);
            if (SchedulableReports.IsPerformanceReport(config.ReportSchemaName, config.ReportProcedureName))
            {
                // Also checks that the instance is still monitored
                await GetInstanceIDsAsync(cn, connectionString, config, options, layout, cancellationToken);
                var charts = await PerformanceReportCharts.GetAsync(cn, options, nowUtc, ScheduledReportRenderer.FindTimeZone(config.TimeZone), CommandTimeout, cancellationToken);
                return ScheduledReportRenderer.Render(config, options, layout, new DataSet(), nowUtc, usesScope: false, hasPeriod: true, charts);
            }
            var procedure = $"{config.ReportSchemaName.SqlQuoteName()}.{config.ReportProcedureName.SqlQuoteName()}";
            var procedureParameters = await GetProcedureParametersAsync(cn, procedure, cancellationToken);
            var usesScope = options.InstanceID == null && procedureParameters.Contains("@InstanceIDs");
            var hasPeriod = SchedulableReports.PeriodParameters.Any(procedureParameters.Contains);
            var instanceIDs = options.InstanceID == null && !usesScope
                ? new List<int> { NoInstance }
                : await GetInstanceIDsAsync(cn, connectionString, config, options, layout, cancellationToken);

            await using var cmd = new SqlCommand(procedure, cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeout };
            // Parameters the procedure no longer has are left out, so a change to it doesn't stop the report
            foreach (var parameter in options.Parameters.Where(p => procedureParameters.Contains(p.Name)))
            {
                cmd.Parameters.Add(parameter.ToParameter());
            }

            void AddContext(string name, SqlDbType type, object value)
            {
                if (procedureParameters.Contains(name) && !cmd.Parameters.Contains(name))
                {
                    cmd.Parameters.Add(new SqlParameter(name, type) { Value = value ?? DBNull.Value });
                }
            }

            AddContext("@InstanceIDs", SqlDbType.Structured, IDsTable(instanceIDs));
            AddContext("@InstanceID", SqlDbType.Int, options.InstanceID);
            AddContext("@DatabaseID", SqlDbType.Int, options.DatabaseID);
            AddContext("@ObjectID", SqlDbType.BigInt, null);
            AddContext("@ShowHidden", SqlDbType.Bit, options.InstanceID.HasValue);
            AddContext("@FromDate", SqlDbType.DateTime2, nowUtc.AddMinutes(-options.PeriodMinutes));
            AddContext("@ToDate", SqlDbType.DateTime2, nowUtc);
            AddContext("@EventsFromDate", SqlDbType.DateTime2, nowUtc.AddMinutes(-options.PeriodMinutes));
            AddContext("@EventsToDate", SqlDbType.DateTime2, nowUtc);

            DataSet ds;
            await using (var registration = cancellationToken.Register(cmd.Cancel))
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                // No more than the workbook takes: the rest would only be held in memory
                ds = ReportResultLoader.Load(reader, ReportWorkbook.MaxRows);
            }
            // As the app shows it - a column per framework
            if (SecurityReportReferences.AppliesTo(config.ReportSchemaName, config.ReportProcedureName))
            {
                SecurityReportReferences.SplitByFramework(ds);
            }
            var now = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, ScheduledReportRenderer.FindTimeZone(config.TimeZone));
            return ScheduledReportRenderer.Render(config, options, layout, ds, nowUtc, usesScope, hasPeriod, null,
                string.Equals(config.ReportSchemaName, "dbo", StringComparison.OrdinalIgnoreCase) ? table => SystemReportCells.Find(config.ReportProcedureName, table, connectionString, now) : null);
        }

        private static async Task<HashSet<string>> GetProcedureParametersAsync(SqlConnection cn, string procedure, CancellationToken cancellationToken)
        {
            await using var cmd = new SqlCommand("SELECT OBJECT_ID(@Procedure,'P'); SELECT name FROM sys.parameters WHERE object_id = OBJECT_ID(@Procedure,'P')", cn);
            cmd.Parameters.AddWithValue("@Procedure", procedure);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            await r.ReadAsync(cancellationToken);
            if (r.IsDBNull(0))
            {
                throw new InvalidOperationException($"The report's procedure {procedure} doesn't exist, or the account running the report doesn't have access to it.");
            }
            await r.NextResultAsync(cancellationToken);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(cancellationToken))
            {
                names.Add(r.GetString(0));
            }
            return names;
        }

        /// <summary>
        /// The instances the report runs for: the one it was open for, or the schedule's scope - without the ones the report doesn't apply to.
        /// Throws when there are none to start with, as for a health report.
        /// </summary>
        private static async Task<List<int>> GetInstanceIDsAsync(SqlConnection cn, string connectionString, DailyReportConfig config, ScheduledReportOptions options,
            ReportLayout layout, CancellationToken cancellationToken)
        {
            var instances = new Dictionary<int, (DatabaseEngineEdition Edition, string ConnectionID)>();
            await using (var cmd = new SqlCommand("SELECT InstanceID, ISNULL(EngineEdition,0), ConnectionID FROM dbo.Instances WHERE IsActive = 1", cn))
            await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await r.ReadAsync(cancellationToken))
                {
                    instances[r.GetInt32(0)] = ((DatabaseEngineEdition)Convert.ToInt32(r.GetValue(1)), r.IsDBNull(2) ? null : r.GetString(2));
                }
            }

            List<int> ids;
            if (options.InstanceID is { } instanceID)
            {
                if (!instances.ContainsKey(instanceID))
                {
                    throw new InvalidOperationException($"{options.InstanceName} is no longer monitored. Delete this scheduled report, or schedule it again for another instance.");
                }
                ids = new List<int> { instanceID };
            }
            else
            {
                ids = DailyReportRepository.GetInstanceIDs(connectionString, config);
                if (ids.Count == 0)
                {
                    throw new InvalidOperationException($"No instances in scope for report '{config.ReportName}' ({config.ScopeDescription}).");
                }
            }
            if (!layout.HasVisibilityRules) return ids;

            var tags = layout.VisibleTags?.Count > 0 ? await GetTagsAsync(cn, cancellationToken) : new Dictionary<int, List<ReportTag>>();
            ids = ids.Where(id => instances.TryGetValue(id, out var i) &&
                                  ReportVisibilityRules.AppliesTo(layout.AppliesTo, layout.VisibleTags, layout.IncludeConnectionIDs, layout.ExcludeConnectionIDs,
                                      i.Edition, i.ConnectionID, () => tags.GetValueOrDefault(id) ?? new List<ReportTag>()))
                .ToList();
            // @InstanceID and the Performance report's charts use the saved instance rather than these
            if (options.InstanceID.HasValue && ids.Count == 0)
            {
                throw new InvalidOperationException($"Report '{config.ReportName}' no longer applies to {options.InstanceName}. Delete this scheduled report, or schedule it again for another instance.");
            }
            return ids.Count > 0 ? ids : new List<int> { NoInstance };
        }

        private static async Task<Dictionary<int, List<ReportTag>>> GetTagsAsync(SqlConnection cn, CancellationToken cancellationToken)
        {
            var tags = new Dictionary<int, List<ReportTag>>();
            await using var cmd = new SqlCommand("dbo.InstanceTagValues_Get", cn) { CommandType = CommandType.StoredProcedure };
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                if (!tags.TryGetValue(r.GetInt32(0), out var list)) tags[r.GetInt32(0)] = list = new List<ReportTag>();
                list.Add(new ReportTag { TagName = r.GetString(1), TagValue = r.GetString(2) });
            }
            return tags;
        }

        private static DataTable IDsTable(IEnumerable<int> ids)
        {
            var dt = new DataTable();
            dt.Columns.Add("ID", typeof(int));
            foreach (var id in ids) dt.Rows.Add(id);
            return dt;
        }
    }
}
