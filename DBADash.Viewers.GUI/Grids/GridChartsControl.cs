using DBADashGUI.Charts;
using DBADashGUI.Theme;
using DBADashGUI.Utils;
using LiveChartsCore.SkiaSharpView.WinForms;
using System.Data;

namespace DBADashGUI.Grids
{
    /// <summary>
    /// The charts of a grid, laid out beside each other: each with buttons to change it, remove it or give it all of the space.
    /// They're drawn from the rows the grid is showing, asked for again whenever <see cref="RefreshData"/> says those have changed.
    /// </summary>
    internal sealed class GridChartsControl : UserControl, IThemedControl
    {
        private readonly Func<int> _rowCount;
        private readonly Func<string[], DataTable> _rows;
        private readonly ChartLayoutHelper _layoutHelper = new();
        private readonly List<ChartPanel> _panels = [];

        /// <param name="rowCount">How many rows the grid is showing</param>
        /// <param name="rows">Those rows as a table, of the columns named</param>
        public GridChartsControl(Func<int> rowCount, Func<string[], DataTable> rows)
        {
            _rowCount = rowCount;
            _rows = rows;
        }

        public IReadOnlyList<ChartConfigurationBase> Charts { get; private set; } = [];

        /// <summary>Raised by a chart's Edit button, with its index in <see cref="Charts"/></summary>
        public event Action<int> EditRequested;

        /// <summary>Raised by a chart's Remove button, with its index in <see cref="Charts"/></summary>
        public event Action<int> RemoveRequested;

        /// <summary>What's said in place of each chart that can't be drawn, or null for one that is.  In the order of the charts.</summary>
        public IReadOnlyList<string> Problems => _panels.Select(p => p.Problem).ToList();

        public void SetCharts(IReadOnlyList<ChartConfigurationBase> charts)
        {
            Charts = charts.ToList();

            SuspendLayout();
            foreach (var control in Controls.Cast<Control>().ToList()) control.Dispose();
            _panels.Clear();

            if (Charts.Count > 0)
            {
                // Side by side, as the space above a grid is wide rather than tall
                var (rows, columns) = ChartBuilder.CalculateLayout(Charts.Count, null, Charts.Count == 4 ? 2 : Math.Min(Charts.Count, 3));
                var table = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = rows, ColumnCount = columns };
                for (var i = 0; i < rows; i++) table.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows));
                for (var i = 0; i < columns; i++) table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));

                // Any cells left over go to the first chart, as they do on a report
                var span = Math.Clamp(rows * columns - Charts.Count + 1, 1, columns);
                var cell = 0;
                for (var i = 0; i < Charts.Count; i++)
                {
                    var panel = new ChartPanel(WithSeriesLimit(Charts[i])) { Dock = DockStyle.Fill };
                    // Known by its configuration, so a legend shown or hidden from its menu stays that way when the chart is redrawn
                    ChartLegends.SetKey(panel, (this, Charts[i]));
                    _panels.Add(panel);
                    var frame = _layoutHelper.CreateResizablePanel(panel, null, enableResizing: false, Charts[i].ChartTitle);
                    AddButtons(frame.Controls.OfType<ToolStrip>().First(), i);
                    table.Controls.Add(frame, cell % columns, cell / columns);
                    if (i == 0) table.SetColumnSpan(frame, span);
                    cell += i == 0 ? span : 1;
                }
                Controls.Add(table);
            }
            ResumeLayout(true);

            ApplyTheme(ThemeExtensions.CurrentTheme);
        }

        /// <summary>A result set can have any number of series, so there's a limit even where the chart wasn't saved with one</summary>
        private static ChartConfigurationBase WithSeriesLimit(ChartConfigurationBase config) =>
            config is ChartConfiguration { MaxSeries: null } chart ? chart with { MaxSeries = ChartLimits.MaxSeries } : config;

        private void AddButtons(ToolStrip strip, int index)
        {
            strip.GripStyle = ToolStripGripStyle.Hidden;
            // Once the click is done with, as both replace the charts - and with them the button clicked
            strip.Items.Add(new ToolStripButton("Edit", null, (_, _) => BeginInvoke(() => EditRequested?.Invoke(index))) { ToolTipText = "Change the chart" });
            strip.Items.Add(new ToolStripButton("Remove", null, (_, _) => BeginInvoke(() => RemoveRequested?.Invoke(index))) { ToolTipText = "Remove the chart" });
        }

        /// <summary>Draws the charts again from the rows the grid is showing now</summary>
        public void RefreshData()
        {
            foreach (var panel in _panels) panel.Draw(_rowCount(), _rows);
        }

        /// <summary>The charts' text is drawn in the theme's colour, so they're drawn again along with theming the rest</summary>
        public void ApplyTheme(BaseTheme theme)
        {
            BackColor = theme.BackgroundColor;
            Controls.ApplyTheme(theme);
            RefreshData();
        }

        /// <summary>One chart, or why it can't be drawn</summary>
        private sealed class ChartPanel(ChartConfigurationBase config) : Panel
        {
            private Control _chart;
            private DataTable _data;

            public string Problem { get; private set; }

            public void Draw(int rowCount, Func<string[], DataTable> rows)
            {
                try
                {
                    if (rowCount == 0) throw new InvalidOperationException("There are no rows to chart.");
                    // Checked before the rows are copied: a result set can be far bigger than what can be charted
                    if (ChartLimits.Problem(rowCount, config) is { } tooMany) throw new InvalidOperationException(tooMany);
                    _data = rows(ColumnNames(config));

                    if (_chart is CartesianChart cartesian && config is ChartConfiguration cartesianConfig)
                    {
                        ChartHelper.UpdateChart(cartesian, _data, cartesianConfig);
                    }
                    else
                    {
                        Show(_chart = ChartHelper.GetChartControlFromDataTable(_data, config));
                        KeepDataForMenu(_chart);
                    }
                    Problem = null;
                }
                catch (Exception ex)
                {
                    Problem = ex.Message;
                    _chart = null;
                    Show(new Label
                    {
                        Text = ex.Message,
                        Dock = DockStyle.Fill,
                        TextAlign = ContentAlignment.MiddleCenter,
                        ForeColor = ThemeExtensions.CurrentTheme.ForegroundColor
                    });
                }
            }

            private void Show(Control control)
            {
                foreach (var old in Controls.Cast<Control>().ToList()) old.Dispose();
                Controls.Add(control);
            }

            /// <summary>
            /// The chart's menu lets go of the data behind Export Excel and Copy Data after a few minutes.  It's kept here for as
            /// long as the chart is, so the menu is given it again whenever it opens.
            /// </summary>
            private void KeepDataForMenu(Control chart)
            {
                if (chart.ContextMenuStrip is not { } menu) return;
                menu.Opening += (_, _) =>
                {
                    if (menu.Tag is Retainer<DataTable> retained && retained.TryGet(out _)) return;
                    menu.Tag = new Retainer<DataTable>(_data, TimeSpan.FromMinutes(5));
                };
            }
        }

        /// <summary>
        /// The columns a chart uses - so a chart's own data is what its menu exports, and the rest of a wide result set isn't copied.
        /// </summary>
        internal static string[] ColumnNames(ChartConfigurationBase config)
        {
            string[] names = config switch
            {
                ChartConfiguration c => [c.XColumn, c.SeriesColumn, c.MetricColumn, .. c.MetricColumns ?? []],
                PieChartConfiguration p => [p.CategoryColumn, p.ValueColumn, .. p.MetricColumns ?? []],
                _ => []
            };
            return names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
}
