using DBADash;
using DBADash.DailyReport;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.CommunityTools;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;

namespace DBADashGUI.CustomReports
{
    /// <summary>Turns a report open in the app into one the service can run and email on a schedule (see <see cref="ScheduledReportRunner"/>)</summary>
    internal static class ScheduledReport
    {
        private const int MaxNameLength = 100;

        public static bool CanSchedule(CustomReport report) =>
            report is not null and not DirectExecutionReport && SchedulableReports.IsSchedulable(report.SchemaName, GetProcedureName(report));

        /// <summary>The procedure a report is saved with.  The Performance report has none: its charts load their own data</summary>
        private static string GetProcedureName(CustomReport report) =>
            string.IsNullOrEmpty(report.ProcedureName) && report.Charts?.Count > 0 && report.Charts.All(c => c.Metric != null)
                ? SchedulableReports.PerformanceReportProcedure
                : report.ProcedureName;

        /// <summary>How the report looks on screen, which may not be saved yet: whether its charts and tables are shown, and its columns' visibility and order by result set</summary>
        public record LiveView(bool ChartVisible, bool TableVisible, IReadOnlyDictionary<int, List<(string Name, bool Visible, int DisplayIndex)>> Columns);

        /// <summary>
        /// The report's charts the email can't have: charts of the app's metrics (CPU, waits...) load their own data, which only the Performance report's
        /// email reads.  Empty for that report.
        /// </summary>
        public static List<string> GetChartsNotEmailed(CustomReport report) =>
            SchedulableReports.IsPerformanceReport(report.SchemaName, GetProcedureName(report))
                ? new List<string>()
                : report.Charts?.Where(c => c.Config == null).Select(c => c.Title ?? c.Metric?.GetType().Name ?? "Chart").ToList() ?? new List<string>();

        /// <summary>A schedule for the report as it's open now, to be completed by the user.  The date range becomes a period up to when it runs</summary>
        /// <param name="live">How the report looks on screen, if it isn't saved - the email looks the same</param>
        public static DailyReportConfig Create(CustomReport report, DBADashContext context, IEnumerable<CustomSqlParameter> parameters, TimeSpan period, LiveView live = null)
        {
            var isPerformanceReport = SchedulableReports.IsPerformanceReport(report.SchemaName, GetProcedureName(report));
            if (isPerformanceReport && context.InstanceID <= 0) throw new InvalidOperationException("Select an instance to email its performance report.");
            var explicitParameters = parameters.Where(p => !p.UseDefaultValue).Select(p => p.Param).ToList();
            var options = new ScheduledReportOptions
            {
                PeriodMinutes = ScheduledReportOptions.NearestPeriod(period),
                HasPeriod = isPerformanceReport || SchedulableReports.PeriodParameters.Any(p => HasParameter(report, p)),
                IncludeCharts = live?.ChartVisible ?? report.ChartVisible,
                HasScope = HasParameter(report, "@InstanceIDs")
            };
            SetInstance(options, report, context, GetDrillDownInstanceID(explicitParameters));

            options.Parameters = explicitParameters
                .Where(p => !SchedulableReports.PeriodParameters.Contains(p.ParameterName, StringComparer.OrdinalIgnoreCase))
                .Where(p => !CustomReport.SystemParamNames.Contains(p.ParameterName, StringComparer.OrdinalIgnoreCase) ||
                            p.ParameterName.Equals("@DatabaseID", StringComparison.OrdinalIgnoreCase) || p.ParameterName.Equals("@ObjectID", StringComparison.OrdinalIgnoreCase))
                .Select(ReportParameterValue.FromParameter)
                .Where(p => p != null)
                .ToList();
            if (context.ObjectID > 0 && HasParameter(report, "@ObjectID") && !options.Parameters.Any(p => p.Name.Equals("@ObjectID", StringComparison.OrdinalIgnoreCase)))
            {
                options.Parameters.Add(new ReportParameterValue { Name = "@ObjectID", Type = nameof(SqlDbType.BigInt), Value = context.ObjectID.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }

            var name = options.InstanceDescription == null ? report.ReportName : $"{report.ReportName} - {options.InstanceDescription}";
            return new DailyReportConfig
            {
                ReportType = DailyReportType.Report,
                ReportName = name.Length > MaxNameLength ? name[..MaxNameLength] : name,
                ReportSchemaName = report.SchemaName,
                ReportProcedureName = GetProcedureName(report),
                ReportLayout = ApplyLiveView(GetLayout(report), live).ToJson(),
                Settings = new DailyReportSettings { Report = options }
            };
        }

        private static ReportLayout ApplyLiveView(ReportLayout layout, LiveView live)
        {
            if (live == null) return layout;
            layout.ShowTables = live.TableVisible;
            foreach (var (resultID, columns) in live.Columns)
            {
                if (!layout.Results.TryGetValue(resultID, out var result)) layout.Results[resultID] = result = new ReportResultLayout();
                result.Columns ??= new Dictionary<string, ReportColumnLayout>();
                foreach (var (name, visible, displayIndex) in columns)
                {
                    if (!result.Columns.TryGetValue(name, out var column)) result.Columns[name] = column = new ReportColumnLayout();
                    column.Visible = visible;
                    column.DisplayIndex = displayIndex;
                }
            }
            return layout;
        }

        /// <summary>
        /// The report a schedule is for, so its layout can be brought up to date.  Null if it isn't listed in the app - reports that belong to a
        /// tab aren't - and the schedule keeps the layout it has.
        /// </summary>
        public static CustomReport Find(string schemaName, string procedureName) =>
            CustomReports.GetCustomReports().Union(CustomReports.SystemReports).FirstOrDefault(r =>
                string.Equals(r.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase) && string.Equals(r.ProcedureName, procedureName, StringComparison.OrdinalIgnoreCase));

        private static bool HasParameter(CustomReport report, string name) =>
            report.Params?.ParamList?.Any(p => p.ParamName.Equals(name, StringComparison.OrdinalIgnoreCase)) == true;

        /// <summary>The instance of a report drilled into from another, which may be for more instances than that</summary>
        private static int? GetDrillDownInstanceID(IReadOnlyCollection<Microsoft.Data.SqlClient.SqlParameter> parameters)
        {
            object Value(string name) => parameters.FirstOrDefault(p => p.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
            return Value("@InstanceID") is int and > 0 ? (int)Value("@InstanceID")
                : Value("@InstanceIDs") is DataTable { Rows.Count: 1 } ids ? ids.Rows[0][0] as int?
                : null;
        }

        private static void SetInstance(ScheduledReportOptions options, CustomReport report, DBADashContext context, int? drillDownInstanceID)
        {
            if (!report.SupportsVisibilityRules) return; // Not a report of instances
            if (drillDownInstanceID.HasValue && drillDownInstanceID != context.InstanceID)
            {
                options.InstanceID = drillDownInstanceID;
                options.InstanceName = CommonData.Instances?.AsEnumerable().Where(r => r.Field<int>("InstanceID") == drillDownInstanceID)
                    .Select(r => r.Field<string>("InstanceDisplayName")).FirstOrDefault() ?? $"Instance {drillDownInstanceID}";
                return;
            }
            if (context.InstanceID <= 0) return;
            options.InstanceID = context.InstanceID;
            options.InstanceName = context.InstanceName;
            if (context.DatabaseID <= 0) return;
            options.DatabaseID = context.DatabaseID;
            options.DatabaseName = context.DatabaseName;
        }

        public static ReportLayout GetLayout(CustomReport report) => new()
        {
            Description = report.Description,
            AppliesTo = (int)report.AppliesTo,
            VisibleTags = report.VisibleTags ?? new List<ReportTag>(),
            IncludeConnectionIDs = report.IncludeConnectionIDs ?? new List<string>(),
            ExcludeConnectionIDs = report.ExcludeConnectionIDs ?? new List<string>(),
            ChartColumns = report.ChartLayoutColumns,
            ChartRows = report.ChartLayoutRows,
            ShowTables = report.TableVisible,
            Charts = report.Charts?.Where(c => c.Config != null).Select(GetLayout).ToList() ?? new List<ReportChartLayout>(),
            Results = report.CustomReportResults?.ToDictionary(r => r.Key, r => new ReportResultLayout
            {
                Name = r.Value.ResultName,
                ShowWithAllResults = r.Value.ShowWithAllResults,
                Columns = r.Value.Columns.ToDictionary(c => c.Key, c => GetLayout(c.Value))
            }) ?? new Dictionary<int, ReportResultLayout>()
        };

        private static ReportChartLayout GetLayout(CustomReportChart chart) => new()
        {
            Title = chart.Config.ChartTitle ?? chart.Title,
            TableIndex = chart.TableIndex,
            Cartesian = chart.Config as ChartConfiguration,
            Pie = chart.Config as PieChartConfiguration,
            Overlays = chart.Overlays?.Select(o => new ReportChartOverlayLayout { TableIndex = o.TableIndex, Overlay = o.Overlay }).ToList(),
            BindXAxisToDateRange = chart.BindXAxisToDateRange,
            HideWhenParameterSet = chart.HideWhenParameterSet
        };

        private static ReportColumnLayout GetLayout(ColumnMetadata column) => new()
        {
            Alias = column.Alias,
            FormatString = column.FormatString,
            NullValue = column.NullValue,
            BooleanTrueValue = column.BooleanTrueValue,
            BooleanFalseValue = column.BooleanFalseValue,
            ConvertToLocalTimeZone = column.ConvertToLocalTimeZone,
            Visible = column.Visible,
            DisplayIndex = column.DisplayIndex,
            IsLink = column.Link != null,
            DataBar = column.DataBar?.Clone(),
            Highlighting = column.Highlighting is not { HasRules: true } highlighting ? null : new ReportHighlighting
            {
                TargetColumn = highlighting.TargetColumn,
                IsStatusColumn = highlighting.IsStatusColumn,
                Rules = highlighting.Rules.Select(GetRule).ToList()
            }
        };

        private static ReportHighlightingRule GetRule(CellHighlightingRule rule) => new()
        {
            ConditionType = rule.ConditionType,
            Value1 = rule.Value1,
            Value2 = rule.Value2,
            CaseSensitive = rule.CaseSensitive,
            BackColor = rule.BackColor,
            ForeColor = rule.ForeColor,
            Bold = rule.Font?.Bold ?? rule.RelativeFontStyle?.HasFlag(FontStyle.Bold) ?? false,
            Status = (int?)rule.Status,
            Culture = System.Globalization.CultureInfo.CurrentCulture.Name
        };
    }
}
