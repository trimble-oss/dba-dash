using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.Theme;
using LiveChartsCore;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    public partial class ObjectExecutionLineChart : UserControl
    {
        private readonly LoadingOverlay loading;

        public ObjectExecutionLineChart()
        {
            InitializeComponent();
            // No animation: the animated redraw makes the dashed comparison lines appear to move
            chart1.AnimationsSpeed = TimeSpan.Zero;
            loading = new LoadingOverlay(this);
            // Stop a load still running on the server when the control goes away
            Disposed += (_, _) => refreshCts?.Cancel();
        }

        public int InstanceID;
        public string Instance;
        public long ObjectID;
        private int dateGrouping;
        private int durationMins;
        public DateTime FromDate;
        public DateTime ToDate;
        private double lineSmoothness = ChartConfiguration.DefaultLineSmoothness;
        private double geometrySize = ChartConfiguration.DefaultGeometrySize;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Title
        {
            get => tsTitle.Text; set => tsTitle.Text = value;
        }

        /// <summary>The measures shown, by column</summary>
        private readonly HashSet<string> visibleMeasures = ObjectExecutionChart.Measures.Where(m => m.IsDefault).Select(m => m.Column).ToHashSet();

        /// <summary>The comparison period, drawn over the chart as dotted lines in each metric's colour.  Not set (MinValue) for no comparison.</summary>
        public DateTime CompareFrom = DateTime.MinValue;
        public DateTime CompareTo = DateTime.MinValue;

        private bool HasCompare => CompareFrom > DateTime.MinValue && CompareTo > CompareFrom;

        /// <summary>
        /// Compare to the median of the same time of day in each of the previous this many weeks, drawn as the baseline.  0 for none.
        /// Used instead of <see cref="CompareFrom"/> and <see cref="CompareTo"/> when set.
        /// </summary>
        public int BaselineWeeks;

        /// <summary>Where the baseline comes from</summary>
        public BaselineSource BaselineSource = BaselineSource.Default;

        /// <summary>The object on the baseline's instance, where that's another instance - the same procedure has its own ObjectID there.  0: it isn't there</summary>
        public long BaselineObjectID;

        private bool HasBaseline => BaselineWeeks > 0 && (!BaselineSource.IsOtherInstance || BaselineObjectID > 0);

        /// <summary>Draw the comparison as a straight line at each series' average, rather than over time.  Set from the Baseline menu.</summary>
        public bool CompareAverage;

        private CancellationTokenSource refreshCts;

        public async void RefreshData()
        {
            var newDurationMins = Convert.ToInt32(ToDate.Subtract(FromDate).TotalMinutes);
            if (newDurationMins != durationMins) // Update date grouping only if duration has changed
            {
                dateGrouping = DateHelper.DateGrouping(newDurationMins, 200);
                tsGroup.Text = DateHelper.DateGroupString(dateGrouping);
                durationMins = newDurationMins;
            }

            // A newer refresh supersedes one still loading
            refreshCts?.Cancel();
            var cts = new CancellationTokenSource();
            refreshCts = cts;
            DataTable dt;
            List<(DataTable Table, TimeSpan Shift)> comparePeriods = new();
            try
            {
                loading.Show();
                // The comparison periods: the baseline weeks, or the one period compared to.  Each is shifted to line up with this period
                var windows = new List<(DateTime From, DateTime To)>();
                if (HasBaseline)
                {
                    windows = ComparePeriods.Windows(ComparePeriods.Baseline, FromDate, ToDate, BaselineSource);
                }
                else if (HasCompare)
                {
                    windows.Add((CompareFrom, CompareTo));
                }
                var isBaseline = HasBaseline;
                var fromDate = FromDate;
                var fetches = windows.Select(w =>
                {
                    var utcOffset = ComparePeriods.FilterUtcOffset(isBaseline ? ComparePeriods.Baseline : ComparePeriods.None, fromDate, w.From);
                    return isBaseline && BaselineSource.IsOtherInstance
                        ? CommonData.ObjectExecutionStatsAsync(BaselineSource.InstanceID, -1, BaselineObjectID, dateGrouping, "AvgDuration", w.From, w.To, token: cts.Token, includeInactiveDatabases: true, utcOffset: utcOffset)
                        : CommonData.ObjectExecutionStatsAsync(InstanceID, -1, ObjectID, dateGrouping, "AvgDuration", w.From, w.To, Instance, token: cts.Token, utcOffset: utcOffset);
                }).ToList();
                var fetchTask = Task.WhenAll(fetches);

                dt = await CommonData.ObjectExecutionStatsAsync(InstanceID, -1, ObjectID, dateGrouping, "AvgDuration", FromDate, ToDate, Instance, token: cts.Token);
                var windowTables = await fetchTask;
                // The shift is the elapsed time between the periods, so every period's buckets fall on the same grid as this period's
                // The baseline's times are already this period's, as the offset they're returned with includes the time between them
                comparePeriods = windows.Zip(windowTables, (w, table) => (table, isBaseline ? TimeSpan.Zero : fromDate - w.From)).ToList();
                if (cts.IsCancellationRequested || IsDisposed) return;
            }
            catch (Exception) when (cts.IsCancellationRequested)
            {
                return; // Superseded by a newer refresh
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading object execution stats");
                return;
            }
            finally
            {
                if (refreshCts == cts)
                {
                    refreshCts = null;
                    loading.Hide();
                }
                cts.Dispose();
            }

            if (dt == null || dt.Rows.Count == 0 || visibleMeasures.Count == 0)
            {
                chart1.Series = Array.Empty<ISeries>();
                return;
            }

            var config = ObjectExecutionChart.GetConfig(visibleMeasures, FromDate.ToAppTimeZone(), ToDate.ToAppTimeZone(), dateGrouping) with
            {
                LineSmoothness = lineSmoothness,
                GeometrySize = geometrySize
            };
            foreach (var (table, shift) in comparePeriods) LineUp(table, shift);
            ChartHelper.UpdateChart(chart1, dt, config, ObjectExecutionChart.GetBaseline(config, comparePeriods.Select(p => p.Table).ToList(), CompareAverage));
        }

        /// <summary>
        /// Moves a period's dates by the difference between its start and this period's start, so it lines up with the period being viewed - the same
        /// time of day, four weeks ago, say - rather than being drawn at its own dates.
        /// </summary>
        private static void LineUp(DataTable table, TimeSpan shift)
        {
            if (shift == TimeSpan.Zero) return;
            var date = table.Columns["SnapshotDate"]!;
            date.ReadOnly = false;
            foreach (DataRow row in table.Rows) row[date] = ((DateTime)row[date]).AppTimeZoneToUtc().Add(shift).ToAppTimeZone();
        }

        private void TsLineSmoothness_Click(object sender, EventArgs e)
        {
            lineSmoothness = Convert.ToDouble(((ToolStripMenuItem)sender).Tag);
            RefreshData();
        }

        private void ObjectExecutionLineChart_Load(object sender, EventArgs e)
        {
            DateHelper.AddDateGroups(tsGroup, TsGroup_Click);
            LoadMeasures();
        }

        private void TsGroup_Click(object sender, EventArgs e)
        {
            var ts = (ToolStripMenuItem)sender;
            dateGrouping = (int)ts.Tag;
            tsGroup.Text = DateHelper.DateGroupString(dateGrouping);
            RefreshData();
        }

        private void LoadMeasures()
        {
            foreach (var m in ObjectExecutionChart.Measures)
            {
                tsMeasures.DropDownItems.Add(new ToolStripMenuItem(m.Name, null, TsMeasure_Click) { Checked = m.IsDefault, Tag = m.Column, CheckOnClick = true });
            }
        }

        private void TsMeasure_Click(object sender, EventArgs e)
        {
            var ts = (ToolStripMenuItem)sender;
            if (ts.Checked) visibleMeasures.Add((string)ts.Tag); else visibleMeasures.Remove((string)ts.Tag);
            RefreshData();  // Refresh chart to apply visibility changes
        }

        private void TsPointSize_Click(object sender, EventArgs e)
        {
            var ts = (ToolStripMenuItem)sender;
            geometrySize = Convert.ToInt32(ts.Tag);
            RefreshData();
        }
    }
}