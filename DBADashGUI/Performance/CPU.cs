using DBADashGUI.Charts;
using DBADashGUI.Theme;
using LiveChartsCore;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using UserControl = System.Windows.Forms.UserControl;

namespace DBADashGUI.Performance
{
    public partial class CPU : UserControl, IMetricChart, IThemedControl
    {
        private Label lblError = new Label() { Dock = DockStyle.Fill, Visible = false, TextAlign = System.Drawing.ContentAlignment.MiddleCenter };

        private void ToggleError(bool show, string message = "")
        {
            lblError.Text = message;
            lblError.Visible = show;
            chartCPU.Visible = !show;
        }

        public void SetContext(DBADashContext _context)
        {
            if (_context == null) return;
            InstanceID = _context.InstanceID;
            RefreshData();
        }

        public CPU()
        {
            InitializeComponent();
            this.Controls.Add(lblError);
            lblError.BringToFront();
            baseline = new BaselineLines(this, RenderCpuChart, null,
                ("Avg", h => h.CPUSamples > 0 ? h.AvgCPU : null),
                ("Max", h => h.CPUSamples > 0 ? h.MaxCPU : null));
            toolStrip1.Items.Add(baseline.Button);
        }

        /// <summary>Baseline lines for average and max CPU - the median of the same hours in the previous weeks</summary>
        private readonly BaselineLines baseline;

        private int refreshCount;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool CloseVisible
        {
            get => tsClose.Visible; set => tsClose.Visible = value;
        }

        public event EventHandler<EventArgs> Close;

        public event EventHandler<EventArgs> MoveUp;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int InstanceID { get; set; }

        private int DateGrouping;
        private int durationMins;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int PointSize { get; set; } = 0;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool MoveUpVisible
        {
            get => tsUp.Visible; set => tsUp.Visible = value;
        }

        private CPUMetric _metric = new() { AggregateType = IMetric.AggregateTypes.Avg };

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public CPUMetric Metric
        { get => _metric; set { _metric = value; SelectAggregate(); } }

        IMetric IMetricChart.Metric => Metric;

        private void SelectAggregate()
        {
            tsAgg.Text = Enum.GetName(Metric.AggregateType);
            foreach (ToolStripMenuItem mnu in tsAgg.DropDownItems)
            {
                mnu.Checked = (string)mnu.Tag == Enum.GetName(Metric.AggregateType);
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool SmoothLines { get; set; } = true;

        private LegendPosition legendPosition = LegendPosition.Hidden;

        private async Task<DataTable> GetCpuDataTable()
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.CPU_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Config.DefaultCommandTimeout };
            await cn.OpenAsync();
            cmd.Parameters.AddWithValue("@InstanceID", InstanceID);
            cmd.Parameters.AddWithValue("@FromDate", DateRange.FromUTC);
            cmd.Parameters.AddWithValue("@ToDate", DateRange.ToUTC);
            cmd.Parameters.AddWithValue("@DateGroupingMin", DateGrouping);
            cmd.Parameters.AddWithValue("@UTCOffset", DateHelper.UtcOffset);
            if (DateRange.HasTimeOfDayFilter)
            {
                cmd.Parameters.AddWithValue("Hours", DateRange.TimeOfDay.AsDataTable());
            }

            if (DateRange.HasDayOfWeekFilter)
            {
                cmd.Parameters.AddWithValue("DaysOfWeek", DateRange.DayOfWeek.AsDataTable());
            }

            await using var rdr = await cmd.ExecuteReaderAsync();

            var dt = new DataTable();
            dt.Load(rdr);
            DateHelper.ConvertUTCToAppTimeZone(ref dt);
            return dt;
        }

        private DataTable CpuDataTable;

        public async void RefreshData()
        {
            try
            {
                if (InstanceID == 0)
                {
                    ToggleError(true, "No instance selected");
                    return;
                }
                ToggleError(false);
                if (durationMins != DateRange.DurationMins) // Update date grouping only if date range has changed
                {
                    DateGrouping = DateHelper.DateGrouping(DateRange.DurationMins, 200);
                    tsDateGrouping.Text = DateHelper.DateGroupString(DateGrouping);
                    durationMins = DateRange.DurationMins;
                }

                var refresh = ++refreshCount;
                baseline.Reset();
                var table = await GetCpuDataTable();
                // Checked before the result is kept: an older load finishing after a newer one mustn't replace its data
                if (refresh != refreshCount) return;
                CpuDataTable = table;

                RenderCpuChart();
                baseline.Load(InstanceID);
            }
            catch (Exception ex)
            {
                ToggleError(true, $"Error loading CPU data: {ex.Message}");
            }
        }

        private void RenderCpuChart()
        {
            if (CpuDataTable == null || CpuDataTable.Rows.Count == 0)
            {
                chartCPU.Series = Array.Empty<ISeries>();
                chartCPU.XAxes = Array.Empty<Axis>();
                chartCPU.YAxes = Array.Empty<Axis>();
                return;
            }

            // Prepare configuration based on aggregate type
            ChartConfiguration config;

            if (Metric.AggregateType == IMetric.AggregateTypes.Avg)
            {
                // AVG mode: Stacked area chart for SQL Server and Other CPU
                config = new ChartConfiguration
                {
                    XColumn = "EventTime",
                    MetricColumns = new[] { "SQLProcessCPU", "OtherCPU" },
                    SeriesNames = new Dictionary<string, string>
                    {
                        { "SQLProcessCPU", "SQL Server" },
                        { "OtherCPU", "Other" }
                    },
                    ChartType = ChartTypes.StackedArea,
                    LegendPosition = legendPosition,
                    GeometrySize = PointSize,
                    LineSmoothness = SmoothLines ? ChartConfiguration.DefaultAreaLineSmoothness : 0,
                    XAxisMin = baseline.LoadedRange.FromUtc.ToAppTimeZone(),
                    XAxisMax = baseline.LoadedRange.ToUtc.ToAppTimeZone(),
                    YAxisLabel = "CPU %",
                    YAxisFormat = "0",
                    YAxisMin = 0,
                    YAxisMax = 100,
                    DateUnit = TimeSpan.FromMinutes(DateGrouping)
                };
            }
            else
            {
                // MAX mode: Line chart for Max CPU
                config = new ChartConfiguration
                {
                    XColumn = "EventTime",
                    MetricColumns = new[] { "MaxCPU" },
                    SeriesNames = new Dictionary<string, string>
                    {
                        { "MaxCPU", "Max CPU" }
                    },
                    ChartType = ChartTypes.Line,
                    LegendPosition = LegendPosition.Hidden,
                    GeometrySize = PointSize,
                    LineFill = true,
                    LineSmoothness = SmoothLines ? ChartConfiguration.DefaultLineSmoothness : 0,
                    XAxisMin = baseline.LoadedRange.FromUtc.ToAppTimeZone(),
                    XAxisMax = baseline.LoadedRange.ToUtc.ToAppTimeZone(),
                    YAxisLabel = "CPU %",
                    YAxisFormat = "0",
                    YAxisMin = 0,
                    YAxisMax = 100,
                    DateUnit = TimeSpan.FromMinutes(DateGrouping)
                };
            }

            ChartHelper.UpdateChart(chartCPU, CpuDataTable, config, baseline.For(Metric.AggregateType == IMetric.AggregateTypes.Avg ? "Avg" : "Max"));
        }

        private void AVGToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // Use AVG as the "Area" mode: stacked area for SQL/Other + line for Max
            AVGToolStripMenuItem.Checked = true;
            MAXToolStripMenuItem.Checked = false;
            Metric.AggregateType = IMetric.AggregateTypes.Avg;
            tsAgg.Text = "Avg";
            RenderCpuChart();
        }

        private void MAXToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // Use MAX as the "Line" mode: 3 line series (no stacking)
            MAXToolStripMenuItem.Checked = true;
            AVGToolStripMenuItem.Checked = false;
            Metric.AggregateType = IMetric.AggregateTypes.Max;
            tsAgg.Text = "Max";
            RenderCpuChart();
        }

        private void CPU_Load(object sender, EventArgs e)
        {
            DateHelper.AddDateGroups(tsDateGrouping, TsDateGrouping_Click);
        }

        private void TsDateGrouping_Click(object sender, EventArgs e)
        {
            var ts = (ToolStripMenuItem)sender;
            DateGrouping = Convert.ToInt32(ts.Tag);
            tsDateGrouping.Text = DateHelper.DateGroupString(DateGrouping);
            RefreshData();
        }

        private void TsClose_Click(object sender, EventArgs e)
        {
            Close?.Invoke(this, EventArgs.Empty);
        }

        private void TsUp_Click(object sender, EventArgs e)
        {
            MoveUp?.Invoke(this, EventArgs.Empty);
        }

        private void CopyData_Click(object sender, EventArgs e)
        {
            if (CpuDataTable is null)
            {
                MessageBox.Show("Nothing to copy", "Copy Data", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Common.CopyDataTableToClipboard(CpuDataTable);
        }

        private void ExportDataToExcel_Click(object sender, EventArgs e)
        {
            if (CpuDataTable is null)
            {
                MessageBox.Show("Nothing to export", "Export Data", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Common.PromptSaveDataTableToXLSX(CpuDataTable);
        }

        private void SetLegendPosition(object sender, EventArgs e)
        {
            var item = (ToolStripMenuItem)sender;
            Enum.TryParse(item.Tag.ToString(), out legendPosition);
            foreach (ToolStripMenuItem menuItem in tsLegend.DropDownItems.OfType<ToolStripMenuItem>())
            {
                menuItem.Checked = menuItem == item;
            }
            // Through ChartLegends, so the position picked here wins over the chart menu's Legend choice
            DBADashGUI.Charts.ChartLegends.SetPosition(chartCPU, legendPosition);
        }

        public void ApplyTheme(BaseTheme theme)
        {
            chartCPU.ApplyTheme();
            toolStrip1.ApplyTheme();
            lblError.ForeColor = DBADashUser.IsDarkTheme ? DashColors.White : DashColors.Fail;
        }
    }
}