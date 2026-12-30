using DBADash.PerformanceInsights;
using DBADashGUI.Charts;
using DBADashSharedGUI;
using LiveChartsCore.Measure;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Reports
{
    /// <summary>
    /// The charts of the app's Performance tab.  The app draws them with controls that load their own data rather than from a report's
    /// procedure, so they're read here for the email.
    /// </summary>
    public class PerformanceReportCharts
    {
        /// <summary>Runs a procedure for its first result</summary>
        public delegate Task<DataTable> RunProcedure(string procedure, IReadOnlyList<SqlParameter> parameters);

        private readonly RunProcedure run;
        private readonly int instanceID;
        private readonly int? databaseID;
        private readonly DateTime fromUtc;
        private readonly DateTime toUtc;
        private readonly TimeZoneInfo timeZone;

        private PerformanceReportCharts(RunProcedure run, int instanceID, int? databaseID, DateTime fromUtc, DateTime toUtc, TimeZoneInfo timeZone)
        {
            this.run = run;
            this.instanceID = instanceID;
            this.databaseID = databaseID;
            this.fromUtc = fromUtc;
            this.toUtc = toUtc;
            this.timeZone = timeZone;
        }

        public static Task<List<ReportChart>> GetAsync(SqlConnection cn, ScheduledReportOptions options, DateTime nowUtc, TimeZoneInfo timeZone, int commandTimeout, CancellationToken cancellationToken) =>
            GetAsync(async (procedure, parameters) =>
            {
                await using var cmd = new SqlCommand(procedure, cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = commandTimeout };
                foreach (var parameter in parameters) cmd.Parameters.Add(parameter);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                var table = new DataTable();
                table.Load(reader);
                return table;
            }, options.InstanceID ?? throw new InvalidOperationException("The Performance report needs an instance."), options.DatabaseID, nowUtc.AddMinutes(-options.PeriodMinutes), nowUtc, timeZone);

        /// <param name="run">Runs each chart's procedure, as whoever is looking at them</param>
        public static async Task<List<ReportChart>> GetAsync(RunProcedure run, int instanceID, int? databaseID, DateTime fromUtc, DateTime toUtc, TimeZoneInfo timeZone)
        {
            var charts = new PerformanceReportCharts(run, instanceID, databaseID, fromUtc, toUtc, timeZone);
            return new List<ReportChart>
            {
                await charts.GetCPUAsync(),
                await charts.GetWaitsAsync(),
                await charts.GetIOAsync(),
                await charts.GetBlockingAsync(),
                await charts.GetExecutionStatsAsync()
            };
        }

        private async Task<ReportChart> GetCPUAsync()
        {
            var group = GetGroup(200);
            var table = await LoadAsync("dbo.CPU_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@DateGroupingMin", group), ("@UTCOffset", UtcOffset));
            return new ReportChart("CPU", table, NewConfig("EventTime", group) with
            {
                MetricColumns = new[] { "SQLProcessCPU", "OtherCPU" },
                SeriesNames = new Dictionary<string, string> { { "SQLProcessCPU", "SQL Server" }, { "OtherCPU", "Other" } },
                ChartType = ChartTypes.StackedArea,
                YAxisLabel = "CPU %",
                YAxisFormat = "0",
                YAxisMax = 100
            })
            { Baseline = BaselineMeasure.CPU };
        }

        private async Task<ReportChart> GetWaitsAsync()
        {
            var group = Math.Max(GetGroup(65), 1);
            var table = await LoadAsync("dbo.Waits_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@DateGroupingMin", group), ("@UTCOffset", UtcOffset));
            return new ReportChart("Waits", table, NewConfig("Time", group) with { MetricColumn = "WaitTimeMsPerSec", SeriesColumn = "WaitType", ChartType = ChartTypes.StackedColumn, YAxisLabel = "ms/sec" }) { Baseline = BaselineMeasure.Waits };
        }

        private async Task<ReportChart> GetIOAsync()
        {
            var group = GetGroup(200);
            var table = await LoadAsync("dbo.IOStats_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@DateGroupingMin", group), ("@UTCOffset", UtcOffset),
                ("@DatabaseID", databaseID));
            return new ReportChart("IO", table, NewConfig("SnapshotDate", group) with
            {
                MetricColumns = new[] { "MBsec", "IOPs", "Latency" },
                SeriesNames = new Dictionary<string, string> { { "MBsec", "MB/sec" }, { "IOPs", "IOPs" }, { "Latency", "Latency" } },
                ChartType = ChartTypes.Line,
                YAxes = new[]
                {
                    new YAxisConfiguration { Name = "MBsec", Label = "MB/sec", Format = "#,##0.###" },
                    new YAxisConfiguration { Name = "IOPs", Label = "IOPs", Format = "#,##0.###", Position = AxisPosition.End },
                    new YAxisConfiguration { Name = "Latency", Label = "Latency (ms)", Format = "#,##0.###", MaxLimit = 200, Position = AxisPosition.End }
                },
                ColumnAxisNames = new Dictionary<string, string> { { "MBsec", "MBsec" }, { "IOPs", "IOPs" }, { "Latency", "Latency" } }
            })
            { Baseline = databaseID == null ? BaselineMeasure.MBsec : null }; // It is of the instance's total
        }

        /// <summary>Lock waits, with the blocked sessions and deadlocks over them</summary>
        private async Task<ReportChart> GetBlockingAsync()
        {
            var group = GetGroup(200);
            var lockWaits = await LoadAsync("dbo.Waits_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@DateGroupingMin", group), ("@UTCOffset", UtcOffset),
                ("@WaitType", "LCK%"), ("@TotalOnly", true));
            var blocking = await LoadAsync("dbo.BlockingSnapshots_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@UTCOffset", UtcOffset), ("@DatabaseID", databaseID));
            var deadlocks = await LoadAsync("dbo.Deadlocks_Get", ("@InstanceID", instanceID), ("@FromDate", fromUtc), ("@ToDate", toUtc), ("@DateGroupingMin", group), ("@DatabaseID", databaseID));

            // Both against the one axis.  The period is of the deadlocks counted, and is only known if they are collected rather than from the counter
            var events = new DataTable();
            events.Columns.Add("Time", typeof(DateTime));
            events.Columns.Add("BlockedSessions", typeof(double));
            events.Columns.Add("Deadlocks", typeof(double));
            events.Columns.Add("FromDate", typeof(DateTime));
            events.Columns.Add("ToDate", typeof(DateTime));
            foreach (DataRow row in blocking.Rows) events.Rows.Add(row["SnapshotDateUTC"], row["BlockedSessionCount"], DBNull.Value);
            foreach (var row in deadlocks.Rows.Cast<DataRow>().Where(r => Convert.ToDouble(r["DeadlockCount"]) > 0)) events.Rows.Add(row["SnapshotDate"], DBNull.Value, row["DeadlockCount"], row["FromDate"], row["ToDate"]);

            return new ReportChart("Blocking", lockWaits, NewConfig("Time", group) with
            {
                MetricColumns = new[] { "WaitTimeMsPerSec" },
                SeriesNames = new Dictionary<string, string> { { "WaitTimeMsPerSec", databaseID == null ? "Lock Waits" : "Lock Waits (Instance)" } },
                SeriesStyles = new Dictionary<string, ChartSeriesStyle> { { "WaitTimeMsPerSec", ChartSeriesStyle.FromColor(DashColors.Gray4) with { TranslucentFill = true, StrokeThickness = 1 } } },
                ChartType = ChartTypes.Line,
                LineFill = true,
                FixXAxisToRange = true,
                LineSmoothness = 0,
                YAxisLabel = "Lock waits (ms/sec)",
                YAxisMinimumMax = 10
            }, new[]
            {
                new ChartOverlayData(new ChartOverlay
                {
                    MetricColumns = new[] { "BlockedSessions", "Deadlocks" },
                    ChartType = ChartTypes.Scatter,
                    SeriesStyles = new Dictionary<string, ChartSeriesStyle>
                    {
                        { "BlockedSessions", ChartSeriesStyle.FromColor(DashColors.TrimbleBlue) },
                        { "Deadlocks", ChartSeriesStyle.FromColor(DashColors.Fail, ChartMarkers.Square) }
                    },
                    YAxis = new YAxisConfiguration { Label = "Blocked sessions / deadlocks", Format = "0", Position = AxisPosition.End }
                }, events)
            })
            { Baseline = BaselineMeasure.LockWaits };
        }

        private async Task<ReportChart> GetExecutionStatsAsync()
        {
            var group = GetGroup(65);
            // It groups by the offset, as the others do, but returns its dates with the offset added.  Taken off again so each date is converted with its own offset
            var table = await LoadAsync("dbo.ObjectExecutionStats_Get", datesOffsetMinutes: UtcOffset, ("@InstanceID", instanceID), ("@FromDateUTC", fromUtc), ("@ToDateUTC", toUtc), ("@DateGroupingMin", group), ("@UTCOffset", UtcOffset),
                ("@DatabaseID", databaseID), ("@Measure", "duration_ms_per_sec"), ("@Top", 5), ("@IncludeOther", true));
            table.Columns.Add("ObjectName", typeof(string));
            foreach (DataRow row in table.Rows) row["ObjectName"] = string.IsNullOrEmpty(row["DatabaseName"] as string) ? row["object_name"] : row["DatabaseName"] + " | " + row["object_name"];
            return new ReportChart("Object Execution", table,
                NewConfig("SnapshotDate", group) with { MetricColumn = "Measure", SeriesColumn = "ObjectName", ChartType = ChartTypes.StackedColumn, YAxisLabel = "Duration (ms/sec)" });
        }

        private int GetGroup(int maxPoints) => ChartDateGroups.GetGrouping((int)(toUtc - fromUtc).TotalMinutes, maxPoints);

        private int UtcOffset => (int)timeZone.GetUtcOffset(toUtc).TotalMinutes;

        private ChartConfiguration NewConfig(string xColumn, int group) => new()
        {
            XColumn = xColumn,
            XAxisMin = TimeZoneInfo.ConvertTimeFromUtc(fromUtc, timeZone),
            XAxisMax = TimeZoneInfo.ConvertTimeFromUtc(toUtc, timeZone),
            YAxisMin = 0,
            YAxisFormat = "#,##0.###",
            GeometrySize = 0,
            DateUnit = TimeSpan.FromMinutes(Math.Max(group, 1))
        };

        private Task<DataTable> LoadAsync(string procedure, params (string Name, object Value)[] parameters) => LoadAsync(procedure, 0, parameters);

        /// <param name="datesOffsetMinutes">The offset the procedure has already added to its dates</param>
        private async Task<DataTable> LoadAsync(string procedure, int datesOffsetMinutes, params (string Name, object Value)[] parameters)
        {
            var table = await run(procedure, parameters.Where(p => p.Value != null).Select(p => new SqlParameter(p.Name, p.Value)).ToList());
            if (datesOffsetMinutes != 0)
            {
                foreach (var column in table.Columns.Cast<DataColumn>().Where(c => c.DataType == typeof(DateTime)))
                {
                    column.ReadOnly = false;
                    foreach (DataRow row in table.Rows)
                    {
                        if (row[column] is DateTime date) row[column] = date.AddMinutes(-datesOffsetMinutes);
                    }
                }
            }
            ReportResult.ConvertDates(table, null, timeZone);
            return table;
        }
    }
}
