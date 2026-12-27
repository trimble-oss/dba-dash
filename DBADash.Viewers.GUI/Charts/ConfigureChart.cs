using DBADashGUI.Theme;
using LiveChartsCore.Measure;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.Charts
{
    /// <summary>
    /// Sets up a chart of a table: its type, columns, axes and so on, with a preview.  For the charts of a custom report, and
    /// those added to a grid in the Visualizer.
    /// </summary>
    public partial class ConfigureChart : Form
    {
        /// <summary>The tables a chart can be drawn from</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public IReadOnlyList<DataTable> Tables { get; set; }

        /// <summary>What to list the tables as, by their index in <see cref="Tables"/></summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public IReadOnlyDictionary<int, string> TableNames { get; set; }

        /// <summary>
        /// The chart to start with, or null to start from nothing.  The one configured, once the dialog has closed with OK.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ChartConfigurationBase Config { get; set; }

        /// <summary>The table the chart is drawn from, as an index in <see cref="Tables"/></summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int TableIndex { get; set; }

        /// <summary>True where <see cref="Config"/> is a chart being changed, rather than a suggestion for a new one</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsEdit { get; set; }

        /// <summary>Drawn over the chart in the preview.  They aren't edited here.</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public IReadOnlyList<ChartOverlayData> Overlays { get; set; }

        /// <summary>
        /// Optional check of whether a chart can be drawn, returning why not or null - e.g. <see cref="ChartLimits.Problem"/>, where
        /// there could be any number of rows.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<ChartConfigurationBase, string> GetProblem { get; set; }

        /// <summary>
        /// Optional source of the rows to preview a chart with, where they aren't all of those in <see cref="Tables"/> - which is
        /// then only used for its columns.  Not asked for where <see cref="GetProblem"/> has one, so a large table isn't copied for
        /// a chart that won't be drawn.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<ChartConfigurationBase, DataTable> GetRows { get; set; }

        /// <summary>The configuration's <see cref="ChartConfiguration.MaxSeries"/>.  Set by the host, as it isn't an option in the dialog.</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int? MaxSeries { get; set; }

        // Background preview scheduling
        private long _nextPreviewTicks = long.MaxValue; // UTC ticks when next preview is due

        private int _previewDelayMs = 500; // 0.5 second default debounce
        private CancellationTokenSource _previewCts;
        private Task _previewWorkerTask;
        private ManualResetEventSlim _previewSignal = new(false);
        private ChartLayoutHelper _chartLayoutHelper = new ChartLayoutHelper();

        public ConfigureChart()
        {
            InitializeComponent();
            txtYMax.KeyPress += CommonShared.KeyPressAllowNumericOnly;
            txtYMin.KeyPress += CommonShared.KeyPressAllowNumericOnly;
            txtPointSize.KeyPress += CommonShared.KeyPressAllowNumericOnly;
        }

        private void ConfigureChart_Load(object sender, EventArgs e)
        {
            if (Tables == null || TableNames == null) return;
            bttnAdd.Text = IsEdit ? "Update Chart" : "Add Chart";
            var items = TableNames
                .Select(r => new { r.Key, ResultName = r.Value })
                .ToList();

            cboResults.DisplayMember = "ResultName";
            cboResults.ValueMember = "Key";
            cboResults.DataSource = items;

            cboLegend.DataSource = Enum.GetValues(typeof(LegendPosition)).Cast<LegendPosition>().ToList();
            // ValueMember is not set for this simple list binding, so set SelectedItem instead of SelectedValue
            cboLegend.SelectedItem = LegendPosition.Bottom;
            cboPieLabelMode.DataSource = Enum.GetValues(typeof(PieLabelMode)).Cast<PieLabelMode>().ToList();
            cboPieLabelMode.SelectedItem = PieLabelMode.None;
            cboChartType.DataSource = Enum.GetValues(typeof(ChartTypes)).Cast<ChartTypes>().ToList();
            // ensure we can react to changes in chart type / series selection to enforce single metric selection when needed
            cboChartType.SelectedIndexChanged += ChartType_Changed;
            cboSeries.SelectedIndexChanged += ChartSeries_Changed;
            chkMetrics.ItemCheck += chkMetrics_ItemCheck;
            // Before the configuration is loaded, which takes out the tabs that aren't for its type of chart: they need these too, for
            // when the type is changed
            this.ApplyTheme();
            AttachPreviewHandlers(this);
            LoadConfig();
            StartPreviewWorker();
            this.FormClosing += ConfigureChart_FormClosing;
            UpdateTabPages();
            PreviewChart();
        }

        private void StartPreviewWorker()
        {
            _previewCts?.Cancel();
            // Ensure the preview signal is available and reset before starting
            try
            {
                if (_previewSignal == null) _previewSignal = new ManualResetEventSlim(false);
                else _previewSignal.Reset();
            }
            catch { }

            _previewCts = new CancellationTokenSource();
            var token = _previewCts.Token;
            _previewWorkerTask = Task.Run(() => PreviewWorkerLoop(token), token);
        }

        private void StopPreviewWorker()
        {
            try
            {
                _previewCts?.Cancel();
                _previewSignal.Set();
                _previewWorkerTask?.Wait(500);
            }
            catch { }
            finally
            {
                try { _previewCts?.Dispose(); } catch { }
                _previewCts = null;
                _previewWorkerTask = null;

                // Dispose the ManualResetEventSlim to release the underlying wait handle
                try { _previewSignal?.Dispose(); } catch { }
                // Recreate a fresh, unsignaled instance so the form can be reused without leaking handles
                try { _previewSignal = new ManualResetEventSlim(false); } catch { _previewSignal = null; }
            }
        }

        //
        /// <summary>
        /// Debounced chart preview: schedule preview work on a background worker and invoke the UI update on the UI thread
        /// after a short inactivity delay. Each user change resets the delay so the preview is not rebuilt on every keystroke.
        /// </summary>
        /// <param name="token"></param>
        private void PreviewWorkerLoop(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    // read next scheduled tick (atomic)
                    var next = Interlocked.Read(ref _nextPreviewTicks);

                    // nothing scheduled - wait until SchedulePreview signals
                    if (next == long.MaxValue)
                    {
                        _previewSignal.Wait(token);
                        _previewSignal.Reset();
                        continue;
                    }

                    // compute remaining milliseconds until scheduled time
                    var now = DateTime.UtcNow.Ticks;
                    var remainMs = (long)((next - now) / TimeSpan.TicksPerMillisecond);
                    if (remainMs > 0)
                    {
                        // wait until either the remaining time elapses or a new
                        // schedule updates the timestamp (signal). Use the token
                        // so cancellation is respected.
                        _previewSignal.Wait((int)Math.Min(remainMs, Int32.MaxValue), token);
                        _previewSignal.Reset();
                        continue;
                    }

                    // time has arrived; clear schedule so we don't immediately
                    // re-run, then marshal the preview to the UI thread
                    Interlocked.Exchange(ref _nextPreviewTicks, long.MaxValue);
                    try
                    {
                        if (!this.IsDisposed && this.IsHandleCreated)
                        {
                            this.BeginInvoke((Action)(() =>
                            {
                                try
                                {
                                    PreviewChart();
                                }
                                catch { }
                            }));
                        }
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException) { }
        }

        private void ConfigureChart_FormClosing(object sender, FormClosingEventArgs e)
        {
            StopPreviewWorker();
        }

        private void SchedulePreview()
        {
            // schedule preview to run at UtcNow + delay
            var when = DateTime.UtcNow.AddMilliseconds(_previewDelayMs).Ticks;
            Interlocked.Exchange(ref _nextPreviewTicks, when);
            _previewSignal.Set();
        }

        private void AttachPreviewHandlers(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                switch (c)
                {
                    case TextBox tb:
                        tb.TextChanged += (_, _) => { SchedulePreview(); };
                        break;

                    case ComboBox cb:
                        cb.SelectedIndexChanged += (_, _) => { SchedulePreview(); };
                        break;

                    case CheckBox chk:
                        chk.CheckedChanged += (_, _) => { SchedulePreview(); };
                        break;

                    case NumericUpDown num:
                        num.ValueChanged += (_, _) => { SchedulePreview(); };
                        break;

                    case CheckedListBox clb:
                        clb.ItemCheck += (_, e) => { BeginInvoke((Action)SchedulePreview); };
                        break;
                }

                if (c.HasChildren) AttachPreviewHandlers(c);
            }
        }

        /// <summary>Sets the controls from <see cref="Config"/></summary>
        private void LoadConfig()
        {
            var config = Config;
            if (config == null) return;

            // Select the result / table first so dependent controls get populated
            try
            {
                cboResults.SelectedValue = TableIndex;
            }
            catch
            {
                // ignore selection failures
            }

            if (config is PieChartConfiguration pie)
            {
                cboChartType.SelectedItem = ChartTypes.Pie;
                txtTitle.Text = pie.ChartTitle ?? string.Empty;
                cboLegend.SelectedItem = pie.LegendPosition;

                chkDoughnut.Checked = pie.InnerRadius.HasValue && pie.InnerRadius.Value > 0;
                numRadius.Value = chkDoughnut.Checked ? Convert.ToDecimal((pie.InnerRadius ?? 0) * 100) : 0;

                // Try to set pie category/value columns if the data has been loaded
                if (!string.IsNullOrWhiteSpace(pie.CategoryColumn))
                {
                    if (cboPieCategory.Items.Contains(pie.CategoryColumn))
                        cboPieCategory.SelectedItem = pie.CategoryColumn;
                    else
                        cboPieCategory.Text = pie.CategoryColumn;
                }

                if (!string.IsNullOrWhiteSpace(pie.ValueColumn))
                {
                    if (cboPieValueColumn.Items.Contains(pie.ValueColumn))
                        cboPieValueColumn.SelectedItem = pie.ValueColumn;
                    else
                        cboPieValueColumn.Text = pie.ValueColumn;
                }
                chkCountRows.Checked = pie.CountRows;
                cboPieLabelMode.SelectedItem = pie.DataLabelMode;
                txtPieDataLabelFormat.Enabled = pie.DataLabelMode != PieLabelMode.None;
                txtPieDataLabelFormat.Text = pie.DataLabelsValueFormat ?? "N1";
            }
            else if (config is ChartConfiguration cfg)
            {
                cboChartType.SelectedItem = cfg.ChartType;
                txtTitle.Text = cfg.ChartTitle ?? string.Empty;
                cboLegend.SelectedItem = cfg.LegendPosition;

                txtYLabel.Text = cfg.YAxisLabel ?? string.Empty;
                txtXLabel.Text = cfg.XAxisLabel ?? string.Empty;
                txtYMax.Text = cfg.YAxisMax.HasValue ? cfg.YAxisMax.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
                txtYMin.Text = cfg.YAxisMin.HasValue ? cfg.YAxisMin.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
                txtYFormat.Text = cfg.YAxisFormat ?? string.Empty;
                chkLineFill.Checked = cfg.LineFill;
                txtPointSize.Text = cfg.GeometrySize.ToString(CultureInfo.InvariantCulture);

                // X column
                if (!string.IsNullOrWhiteSpace(cfg.XColumn))
                {
                    if (cboXCol.Items.Contains(cfg.XColumn))
                        cboXCol.SelectedItem = cfg.XColumn;
                    else
                        cboXCol.Text = cfg.XColumn;
                }

                // Series column
                if (!string.IsNullOrWhiteSpace(cfg.SeriesColumn))
                {
                    if (cboSeries.Items.Contains(cfg.SeriesColumn))
                        cboSeries.SelectedItem = cfg.SeriesColumn;
                    else
                        cboSeries.SelectedItem = string.Empty;
                }

                // Metrics - clear then select configured metrics
                for (int i = 0; i < chkMetrics.Items.Count; i++)
                {
                    chkMetrics.SetItemChecked(i, false);
                }

                if (cfg.MetricColumns != null && cfg.MetricColumns.Length > 0)
                {
                    var set = new HashSet<string>(cfg.MetricColumns, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < chkMetrics.Items.Count; i++)
                    {
                        var item = chkMetrics.Items[i]?.ToString();
                        if (!string.IsNullOrEmpty(item) && set.Contains(item))
                        {
                            chkMetrics.SetItemChecked(i, true);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(cfg.MetricColumn))
                {
                    for (int i = 0; i < chkMetrics.Items.Count; i++)
                    {
                        if (string.Equals(chkMetrics.Items[i]?.ToString(), cfg.MetricColumn, StringComparison.OrdinalIgnoreCase))
                        {
                            chkMetrics.SetItemChecked(i, true);
                            break;
                        }
                    }
                }
            }

            // Enforce single-selection rules after applying configuration
            ChartSeries_Changed(this, EventArgs.Empty);
        }

        private void ChartType_Changed(object sender, EventArgs e)
        {
            UpdateTabPages();
        }

        private bool SingleMetricMode()
        {
            // Single metric when chart is Pie or a series column is selected
            var ct = SelectedChartType;
            if (ct.HasValue && ct.Value == ChartTypes.Pie)
            {
                return true;
            }

            return IsSeriesSelected();
        }

        private ChartTypes? SelectedChartType
        {
            get
            {
                // Try SelectedValue (common when bound), then SelectedItem
                if (cboChartType.SelectedValue is ChartTypes cv)
                {
                    return cv;
                }

                if (cboChartType.SelectedItem is ChartTypes ct)
                {
                    return ct;
                }

                // Fallback: try parse
                if (Enum.TryParse<ChartTypes>(cboChartType.SelectedValue?.ToString(), out var parsed))
                {
                    return parsed;
                }

                return null;
            }
        }

        private bool IsSeriesSelected()
        {
            // cboSeries.DataSource is a simple list where first item is an empty string.
            // Treat any SelectedIndex > 0 or a non-empty SelectedItem as a series being selected.
            if (cboSeries.SelectedIndex > 0) return true;
            var series = cboSeries.SelectedItem?.ToString();
            return !string.IsNullOrEmpty(series);
        }

        private void EnsureSingleMetricSelection()
        {
            var checkedIndices = chkMetrics.CheckedIndices.Cast<int>().ToList();
            if (checkedIndices.Count <= 1) return;

            // keep first checked, uncheck the rest
            for (int i = 0; i < chkMetrics.Items.Count; i++)
            {
                if (i != checkedIndices[0] && chkMetrics.GetItemChecked(i))
                {
                    chkMetrics.SetItemChecked(i, false);
                }
            }
        }

        private void chkMetrics_ItemCheck(object sender, ItemCheckEventArgs e)
        {
            // If entering a checked state and single-mode is required, uncheck all other items.
            if (e.NewValue != CheckState.Checked) return;
            if (!SingleMetricMode()) return;

            // Delay action until after the current check state change has been applied
            BeginInvoke((Action)(() =>
            {
                for (int i = 0; i < chkMetrics.Items.Count; i++)
                {
                    if (i != e.Index && chkMetrics.GetItemChecked(i))
                    {
                        chkMetrics.SetItemChecked(i, false);
                    }
                }
            }));
        }

        private void ChartSeries_Changed(object sender, EventArgs e)
        {
            if (!SingleMetricMode()) return;
            EnsureSingleMetricSelection();
        }

        private void UpdateTabPages()
        {
            chkLineFill.Enabled = SelectedChartType == ChartTypes.Line;
            txtPointSize.Enabled = SelectedChartType == ChartTypes.Line;
            lblPointSize.Enabled = SelectedChartType == ChartTypes.Line;
            var ct = SelectedChartType;
            if (!ct.HasValue) return;
            var chartType = ct.Value;

            // Determine desired pages for this chart type (in the order they should appear)
            List<TabPage> desiredPages = chartType == ChartTypes.Pie
                ? new List<TabPage> { tabPieData, tabOptions }
                : new List<TabPage> { tabData, tabAxis, tabOptions };

            // If the current TabPages sequence already matches the desired sequence, do nothing.
            var currentPages = tabConfig.TabPages.Cast<TabPage>().ToList();
            if (currentPages.Count == desiredPages.Count && currentPages.SequenceEqual(desiredPages))
            {
                return;
            }

            // Otherwise clear and re-add desired pages. Clearing/re-adding is acceptable when switching
            // between the two options and keeps the logic simple.
            tabConfig.TabPages.Clear();
            foreach (var p in desiredPages)
            {
                tabConfig.TabPages.Add(p);
            }
        }

        private void Results_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (Tables == null || cboResults.SelectedValue == null) return;
            if (cboResults.SelectedValue is not int selectedKey) return;
            if (selectedKey < 0 || selectedKey >= Tables.Count) return;

            var table = Tables[selectedKey];
            var cols = table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).OrderBy(col => col);

            var metricCols = table.Columns.Cast<DataColumn>()
                .Where(c => c.DataType.IsNumericType())
                .Select(c => c.ColumnName)
                .OrderBy(col => col)
                .ToArray();

            cboXCol.DataSource = cols.ToList();
            cboPieCategory.DataSource = cols.ToList();
            cboPieValueColumn.DataSource = metricCols.ToList();
            cboSeries.DataSource = (new string[] { "" }).Union(cols).ToList();
            chkMetrics.Items.Clear();
            if (metricCols.Length > 0)
            {
                chkMetrics.Items.AddRange(metricCols);
            }
            // enforce single-selection rules after loading metrics
            ChartSeries_Changed(this, EventArgs.Empty);
            PreviewChart();
        }

        private ChartConfigurationBase GetChartConfiguration()
        {
            var sel = SelectedChartType;
            if (!sel.HasValue) return null;
            var chartType = sel.Value;

            // Read legend selection using SelectedItem since ValueMember is not set
            LegendPosition legend = LegendPosition.Bottom;
            if (cboLegend.SelectedItem is LegendPosition lp) legend = lp;

            if (chartType == ChartTypes.Pie)
            {
                // Use null-safe reads for SelectedValue to avoid NullReferenceException when no selection
                var valueCol = chkCountRows.Checked ? null : (cboPieValueColumn.SelectedValue?.ToString() ?? cboPieValueColumn.Text);
                var categoryCol = cboPieCategory.SelectedValue?.ToString() ?? cboPieCategory.SelectedItem?.ToString() ?? cboPieCategory.Text;

                return new PieChartConfiguration
                {
                    ValueColumn = string.IsNullOrEmpty(valueCol) ? null : valueCol,
                    CategoryColumn = string.IsNullOrEmpty(categoryCol) ? null : categoryCol,
                    CountRows = chkCountRows.Checked,
                    ChartTitle = txtTitle.Text,
                    LegendPosition = legend,
                    InnerRadius = chkDoughnut.Checked ? Convert.ToDouble(numRadius.Value / 100) : (double?)null,
                    DataLabelMode = cboPieLabelMode.SelectedItem is PieLabelMode m ? m : PieLabelMode.None,
                    DataLabelsValueFormat = txtPieDataLabelFormat.Text,
                };
            }
            else
            {
                var metrics = chkMetrics.CheckedItems.Cast<string>().ToArray();
                return new ChartConfiguration
                {
                    ChartType = chartType,
                    MetricColumns = metrics.Count() > 1 ? metrics : null,
                    MetricColumn = metrics.Count() == 1 ? metrics[0] : null,
                    SeriesColumn = cboSeries.SelectedValue?.ToString() ?? cboSeries.SelectedItem?.ToString() ?? cboSeries.Text,
                    MaxSeries = MaxSeries,
                    XColumn = cboXCol.SelectedValue?.ToString() ?? cboXCol.SelectedItem?.ToString() ?? cboXCol.Text,
                    ChartTitle = txtTitle.Text,
                    LegendPosition = legend,
                    YAxisLabel = txtYLabel.Text,
                    XAxisLabel = txtXLabel.Text,
                    YAxisMax = double.TryParse(txtYMax.Text, out var yMax) ? yMax : (double?)null,
                    YAxisMin = double.TryParse(txtYMin.Text, out var yMin) ? yMin : (double?)null,
                    YAxisFormat = txtYFormat.Text,
                    LineFill = chkLineFill.Checked,
                    GeometrySize = double.TryParse(txtPointSize.Text, out var pointSize) ? pointSize : ChartConfiguration.DefaultGeometrySize,
                };
            }
        }

        private void PreviewChart()
        {
            try
            {
                var config = GetChartConfiguration();
                if (GetProblem?.Invoke(config) is { } problem) throw new InvalidOperationException(problem);
                var table = GetRows?.Invoke(config) ?? Tables[(int)cboResults.SelectedValue];
                // Overlays aren't edited here, but the preview should look like the chart will
                var chart = ChartHelper.GetChartControlFromDataTable(table, config, Overlays);
                var pnl = _chartLayoutHelper.CreateResizablePanel(chart, null, false, config.ChartTitle);

                ClearPreview();
                pnlChart.Controls.Add(pnl);
                pnl.ApplyTheme();
            }
            catch (Exception ex)
            {
                ClearPreview();
                var message = ex.Message.Contains(':') ? ex.Message[(ex.Message.IndexOf(':') + 1)..].TrimStart() : ex.Message;
                pnlChart.Controls.Add(new Label { Text = "Waiting for valid chart configuration: " + message, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
                pnlChart.Controls.Add(new Label { Text = "Chart Preview", Font = new Font(pnlChart.Font.FontFamily, 30, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter, AutoSize = false, Dock = DockStyle.Top, Height = 100 });
            }
        }

        /// <summary>Removing a control doesn't dispose it, and there's a new chart for every change made in the dialog</summary>
        private void ClearPreview()
        {
            var old = pnlChart.Controls.Cast<Control>().ToList();
            pnlChart.Controls.Clear();
            foreach (var control in old) control.Dispose();
        }

        private void chkDoughnut_CheckedChanged(object sender, EventArgs e)
        {
            numRadius.Value = chkDoughnut.Checked ? 50 : 0;
            numRadius.Enabled = chkDoughnut.Checked;
        }

        private void Add_Click(object sender, EventArgs e)
        {
            try
            {
                var config = GetChartConfiguration();
                config.Validate();
                var tableIndex = (int)cboResults.SelectedValue;
                if (GetProblem?.Invoke(config) is { } problem) throw new InvalidOperationException(problem);
                Config = config;
                TableIndex = tableIndex;
                this.DialogResult = DialogResult.OK;
                this.Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error saving chart configuration: {ex.Message}", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Cancel_Click(object sender, EventArgs e)
        {
            this.DialogResult = DialogResult.Cancel;
        }

        private void CountRows_CheckedChanged(object sender, EventArgs e)
        {
            cboPieValueColumn.Enabled = !chkCountRows.Checked;
        }

        private void CboPieLabelMode_SelectedIndexChanged(object sender, EventArgs e)
        {
            txtPieDataLabelFormat.Enabled = cboPieLabelMode.SelectedItem is PieLabelMode m && m != PieLabelMode.None;
        }
    }
}