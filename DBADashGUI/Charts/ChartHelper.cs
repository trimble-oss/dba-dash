using DBADashGUI.Theme;
using DBADashGUI.Utils;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Painting;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Drawing.Geometries;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.SKCharts;
using LiveChartsCore.SkiaSharpView.WinForms;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static DBADashGUI.Charts.ChartBuilder;

namespace DBADashGUI.Charts
{
    internal class ChartHelper
    {
        // Helper: create Copy Image menu item with handler (returns item and handler so callers can unsubscribe)
        private static (ToolStripMenuItem item, EventHandler handler) CreateCopyMenuItem(Control chart)
        {
            var copyItem = new ToolStripMenuItem("Copy Image") { Enabled = true, Image = Properties.Resources.ASX_Copy_blue_16x };
            EventHandler copyClick = (s, e) =>
            {
                System.Drawing.Bitmap bmp = null;
                try
                {
                    // Create bitmap sized to control client area
                    var w = Math.Max(1, chart.ClientSize.Width);
                    var h = Math.Max(1, chart.ClientSize.Height);
                    bmp = new System.Drawing.Bitmap(w, h);

                    // Draw control into bitmap on UI thread to capture clean rendering
                    Action drawAction = () => chart.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, w, h));
                    if (chart.InvokeRequired)
                    {
                        chart.Invoke(drawAction);
                    }
                    else
                    {
                        drawAction();
                    }

                    // Place bitmap on clipboard (must be on UI thread)
                    Action setClipboard = () => Clipboard.SetImage(bmp);
                    if (chart.InvokeRequired)
                    {
                        chart.Invoke(setClipboard);
                    }
                    else
                    {
                        setClipboard();
                    }
                }
                catch (Exception ex)
                {
                    Common.ShowExceptionDialog(ex, "Error copying chart to clipboard");
                }
                finally
                {
                    try { bmp?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"CreateCopyMenuItem cleanup disposing bitmap: {ex}"); }
                }
            };
            copyItem.Click += copyClick;
            return (copyItem, copyClick);
        }

        // Helper: create Save Image As menu item
        private static (ToolStripMenuItem item, EventHandler handler) CreateSaveMenuItem(Control chart)
        {
            var save = new ToolStripMenuItem("Save Image As...") { Enabled = true, Image = Properties.Resources.Save_16x };
            EventHandler saveClick = (s, e) =>
            {
                try
                {
                    using var sfd = new SaveFileDialog()
                    {
                        Filter = "PNG Image|*.png|JPEG Image|*.jpg;*.jpeg|WebP Image|*.webp|All Files|*.*",
                        DefaultExt = "png",
                        AddExtension = true
                    };
                    if (sfd.ShowDialog() == DialogResult.OK)
                    {
                        SaveImage(chart, sfd.FileName, null);
                    }
                }
                catch (Exception ex)
                {
                    Common.ShowExceptionDialog(ex, "Error saving chart");
                }
            };
            save.Click += saveClick;
            return (save, saveClick);
        }

        // Helper: create data export/copy menu items when a DataTable is available
        private static (ToolStripMenuItem excel, EventHandler excelHandler, ToolStripMenuItem copyData, EventHandler copyDataHandler, ToolStripSeparator sep) CreateDataMenuItems()
        {
            ToolStripMenuItem excel = new ToolStripMenuItem("Export Excel") { Image = Properties.Resources.excel16x16 };
            EventHandler excelClick = (s, e) =>
            {
                var owner = (s as ToolStripItem)?.Owner as ContextMenuStrip;
                var ret = owner?.Tag as Retainer<DataTable>;
                if (ret != null && ret.TryGet(out var dtLocal))
                {
                    Common.PromptSaveDataTableToXLSX(dtLocal);
                }
            };
            excel.Click += excelClick;

            ToolStripMenuItem copyData = new ToolStripMenuItem("Copy Data") { Image = Properties.Resources.ASX_Copy_yellow_16x };
            EventHandler copyDataClick = (s, e) =>
            {
                var owner = (s as ToolStripItem)?.Owner as ContextMenuStrip;
                var ret = owner?.Tag as Retainer<DataTable>;
                if (ret != null && ret.TryGet(out var dtLocal))
                {
                    Common.CopyDataTableToClipboard(dtLocal);
                }
            };
            copyData.Click += copyDataClick;

            var sep = new ToolStripSeparator();
            return (excel, excelClick, copyData, copyDataClick, sep);
        }

        // Helper: attach a Retainer<DataTable> to cms.Tag and wire disposal so resources are released
        private static void AttachRetentionAndDisposal(ContextMenuStrip cms, Control chart, DataTable dt, TimeSpan retention)
        {
            if (cms == null) return;
            try
            {
                var ret = new Retainer<DataTable>(dt, retention, () =>
                {
                    try
                    {
                        if (!cms.IsDisposed)
                        {
                            if (cms.InvokeRequired) cms.BeginInvoke(new Action(() => cms.Tag = null));
                            else cms.Tag = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Retainer onTimeout: failed to clear cms.Tag: {ex}");
                    }
                });
                cms.Tag = ret;

                cms.Disposed += (s, e) =>
                {
                    try { ret.Dispose(); }
                    catch (Exception ex) { Debug.WriteLine($"AttachRetentionAndDisposal: failed to dispose retainer: {ex}"); }
                    try { cms.Tag = null; }
                    catch (Exception ex) { Debug.WriteLine($"AttachRetentionAndDisposal: failed to clear cms.Tag: {ex}"); }
                };

                EventHandler chartDisposedHandler = null;
                chartDisposedHandler = (s, e) =>
                {
                    try { cms.Dispose(); }
                    catch (Exception ex) { Debug.WriteLine($"AttachRetentionAndDisposal: error disposing cms: {ex}"); }
                    finally
                    {
                        try { chart.Disposed -= chartDisposedHandler; } catch (Exception ex) { Debug.WriteLine($"AttachRetentionAndDisposal: failed to unsubscribe chartDisposedHandler: {ex}"); }
                    }
                };

                try { chart.Disposed += chartDisposedHandler; } catch (Exception ex) { Debug.WriteLine($"AttachRetentionAndDisposal: failed to attach chart.Disposed handler: {ex}"); }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AttachRetentionAndDisposal error: {ex}");
            }
        }

        /// <summary>
        /// Returns either a Cartesian chart or a Pie chart control depending on the configuration.
        /// </summary>
        /// <param name="overlays">Series to draw over a cartesian chart from other tables - see <see cref="ChartOverlay"/>.  Ignored for a pie chart.</param>
        internal static Control GetChartControlFromDataTable(DataTable dt, ChartConfigurationBase config, IReadOnlyList<ChartOverlayData> overlays = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (config.ChartType == ChartTypes.Pie)
            {
                if (config is PieChartConfiguration pieConfig)
                {
                    var c = GetPieChartFromDataTable(dt, pieConfig);
                    return c;
                }
                throw new ArgumentException("Pie charts require a PieChartConfiguration instance", nameof(config));
            }

            // For non-pie chart types we require a full ChartConfiguration instance
            if (config is ChartConfiguration cartesianConfig)
            {
                var c = GetChartFromDataTable(dt, cartesianConfig, overlays);
                return c;
            }
            throw new ArgumentException("Non-pie charts require a ChartConfiguration instance", nameof(config));
        }

        /// <summary>
        /// Creates a PieChart (WinForms) from a DataTable using pie-specific configuration.
        /// Supports either MetricColumns (each column becomes a slice summed across rows),
        /// CategoryColumn+ValueColumn (group by category and sum values), or
        /// CategoryColumn with CountRows=true (group by category and count rows).
        /// </summary>
        private static Control GetPieChartFromDataTable(DataTable dt, PieChartConfiguration config)
        {
            var series = ChartBuilder.BuildPie(dt, config);
            var chart = new PieChart
            {
                Location = new System.Drawing.Point(0, 0),
                Dock = DockStyle.Fill,
                Series = series
            };

            // If an InnerRadius fraction (0..1) is configured, create a manager to compute
            // the pixel thickness for the donut and apply it to each PieSeries. The manager
            // listens for size changes and disposes itself when the control is disposed.
            if (config.InnerRadius.HasValue)
            {
                _ = new PieDonutManager(chart, series, config.InnerRadius.Value);
            }

            ChartLegends.SetConfigured(chart, config.LegendPosition);
            chart.LegendTextPaint = CreateLabelPaint();

            // Context menu for chart actions (copy/save)
            AddChartContextMenu(chart, dt);

            chart.EnableCustomTooltips();

            return chart;
        }

        /// <summary>
        /// Attach a standard context menu to chart controls providing Copy Image, Save Image As..., and optional Save Data actions.
        /// </summary>
        internal static void AddChartContextMenu(Control chart, DataTable dt = null)
        {
            if (chart == null) return;
            try
            {
                var cms = new ContextMenuStrip();

                // Attach a Retainer to cms.Tag and wire disposal/cleanup
                var dataRetention = TimeSpan.FromMinutes(5);
                AttachRetentionAndDisposal(cms, chart, dt, dataRetention);

                // keep delegates in locals so they can be unsubscribed when the context menu is disposed
                EventHandler copyClick = null;
                EventHandler saveClick = null;
                EventHandler excelClick = null;
                EventHandler copyDataClick = null;
                EventHandler disposedHandler = null;
                // Handlers to temporarily disable/enable tooltips while context menu is active
                System.ComponentModel.CancelEventHandler openingHandler = null;
                ToolStripDropDownClosedEventHandler closedHandler = null;

                // Create standard items (copy, save)
                var copyTuple = CreateCopyMenuItem(chart);
                copyClick = copyTuple.handler;
                var copyItem = copyTuple.item;

                var saveTuple = CreateSaveMenuItem(chart);
                saveClick = saveTuple.handler;
                var save = saveTuple.item;

                cms.Items.AddRange(copyItem, save);

                ToolStripMenuItem excel = null;
                ToolStripMenuItem copyData = null;
                if (dt != null)
                {
                    var dataItems = CreateDataMenuItems();
                    excel = dataItems.excel;
                    excelClick = dataItems.excelHandler;
                    copyData = dataItems.copyData;
                    copyDataClick = dataItems.copyDataHandler;
                    var sep = dataItems.sep;
                    cms.Items.AddRange(sep, excel, copyData);
                }

                // Ensure we clean up handlers and dispose the ContextMenuStrip when the context menu is disposed
                disposedHandler = (s, e) =>
                {
                    try
                    {
                        if (copyItem != null && copyClick != null) copyItem.Click -= copyClick;
                        if (save != null && saveClick != null) save.Click -= saveClick;
                        if (excel != null && excelClick != null) excel.Click -= excelClick;
                        if (copyData != null && copyDataClick != null) copyData.Click -= copyDataClick;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"AddChartContextMenu dispose cleanup error: {ex}");
                    }
                    finally
                    {
                        // Dispose any retained DataTable to release memory sooner
                        try
                        {
                            var ret = cms.Tag as Retainer<DataTable>;
                            if (ret != null)
                            {
                                ret.Dispose();
                                // Clear the Tag to release the retainer reference
                                try
                                {
                                    cms.Tag = null;
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"AddChartContextMenu: failed to clear cms.Tag after disposing retainer: {ex}");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu: failed to dispose DataTableRetainer: {ex}");
                        }

                        // Unsubscribe Opening/Closed tooltip handlers if attached
                        try
                        {
                            if (openingHandler != null) cms.Opening -= openingHandler;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu: failed to unsubscribe Opening handler: {ex}");
                        }
                        try
                        {
                            if (closedHandler != null) cms.Closed -= closedHandler;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu: failed to unsubscribe Closed handler: {ex}");
                        }

                        // Ensure we unsubscribe this disposed handler to break potential references
                        try
                        {
                            cms.Disposed -= disposedHandler;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu: failed to unsubscribe disposedHandler: {ex}");
                        }
                    }
                };

                // Attach disposal handler to the context menu itself. The handler will
                // remove event subscriptions but must not call cms.Dispose() from within
                // the cms.Disposed event (that can cause recursion). Instead, ensure the
                // context menu gets disposed when the owning chart is disposed below.
                cms.Disposed += disposedHandler;

                // Disable tooltip while the context menu is opening to avoid interference
                try
                {
                    openingHandler = (s, e) =>
                    {
                        try
                        {
                            // Pause custom tooltip while context menu is open (lighter than full disable)
                            if (chart is CartesianChart cart)
                            {
                                try { cart.PauseCustomTooltips(); } catch { }
                            }
                            else if (chart is PieChart pie)
                            {
                                try { pie.PauseCustomTooltips(); } catch { }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu openingHandler error: {ex}");
                        }
                    };
                    cms.Opening += openingHandler;

                    closedHandler = (s, e) =>
                    {
                        try
                        {
                            if (chart is CartesianChart cart)
                            {
                                try { cart.ResumeCustomTooltips(); } catch { }
                            }
                            else if (chart is PieChart pie)
                            {
                                try { pie.ResumeCustomTooltips(); } catch { }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"AddChartContextMenu closedHandler error: {ex}");
                        }
                    };
                    cms.Closed += closedHandler;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"AddChartContextMenu: failed to attach Opening/Closed handlers: {ex}");
                }

                ChartLegends.AddMenuItem(chart, cms);

                chart.ContextMenuStrip = cms;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AddChartContextMenu error: {ex}");
            }
        }

        private static readonly Dictionary<string, SKEncodedImageFormat> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
        {
            { ".png", SKEncodedImageFormat.Png },
            { ".jpg", SKEncodedImageFormat.Jpeg },
            { ".jpeg", SKEncodedImageFormat.Jpeg },
            { ".webp", SKEncodedImageFormat.Webp },
            { ".gif", SKEncodedImageFormat.Gif }
        };

        private static void SaveImage(Control chartControl, string path, SKEncodedImageFormat? format = null, int quality = 100)
        {
            // If no explicit format, infer from extension
            if (format == null)
            {
                try
                {
                    var ext = Path.GetExtension(path) ?? string.Empty;
                    if (!string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var mapped))
                    {
                        format = mapped;
                    }
                    else
                    {
                        format = SKEncodedImageFormat.Png;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SaveImage: format inference error for path '{path}': {ex}");
                    format = SKEncodedImageFormat.Png;
                }
            }

            if (chartControl is CartesianChart cartesian)
            {
                var skChart = new SKCartesianChart(cartesian);
                skChart.SaveImage(path, format.Value, quality);
            }
            else if (chartControl is PieChart pie)
            {
                var skChart = new SKPieChart(pie);
                skChart.SaveImage(path, format.Value, quality);
            }
        }

        // Keep for backward compatibility in case other code references it in the future
        // Currently not used; we rely on config.XColumn being set by the caller.

        /// <summary>
        /// Build a tick -> index map and sorted arrays for nearest lookup.
        /// Returns a tuple of (dictionary, sortedTicks, sortedIndices).
        /// </summary>
        public static (Dictionary<long, int> tickIndexMap, long[] sortedTicks, int[] sortedIndices) BuildTickIndexMap(long[] ticks)
        {
            if (ticks == null) throw new ArgumentNullException(nameof(ticks));

            // Build pairs only for the first occurrence of each tick so the
            // returned sortedTicks array contains unique tick values. This
            // avoids ambiguous binary-search results when duplicates exist.
            var map = new Dictionary<long, int>(ticks.Length);
            var pairs = new List<KeyValuePair<long, int>>(ticks.Length);
            for (int i = 0; i < ticks.Length; i++)
            {
                var t = ticks[i];
                // TryAdd returns false if key already present; we want the first index
                // for each tick, so only add the pair when TryAdd succeeds.
                if (map.TryAdd(t, i))
                {
                    pairs.Add(new KeyValuePair<long, int>(t, i));
                }
            }

            pairs.Sort((a, b) => a.Key.CompareTo(b.Key));
            var sortedTicks = pairs.Select(p => p.Key).ToArray();
            var sortedIndices = pairs.Select(p => p.Value).ToArray();
            return (map, sortedTicks, sortedIndices);
        }

        /// <summary>
        /// Resolve an X ticks value to the original row index using the provided
        /// lookup structures. Returns true and sets <paramref name="index"/> when a
        /// matching or nearby tick (within 1 second) is found; otherwise returns false.
        /// </summary>
        public static bool TryGetIndexFromTicks(Dictionary<long, int> tickIndexMap, long[] sortedTicks, int[] sortedIndices, long xTicks, out int index)
        {
            index = -1;
            try
            {
                if (tickIndexMap != null && tickIndexMap.TryGetValue(xTicks, out var mapped))
                {
                    index = mapped;
                    return true;
                }

                if (sortedTicks != null && sortedTicks.Length > 0)
                {
                    var pos = Array.BinarySearch(sortedTicks, xTicks);
                    if (pos >= 0)
                    {
                        index = sortedIndices[pos];
                        return true;
                    }
                    else
                    {
                        var insert = ~pos;
                        long bestDiff = long.MaxValue;
                        int bestIdx = -1;
                        if (insert < sortedTicks.Length)
                        {
                            var diff = Math.Abs(sortedTicks[insert] - xTicks);
                            if (diff < bestDiff) { bestDiff = diff; bestIdx = sortedIndices[insert]; }
                        }
                        if (insert - 1 >= 0)
                        {
                            var diff = Math.Abs(sortedTicks[insert - 1] - xTicks);
                            if (diff < bestDiff) { bestDiff = diff; bestIdx = sortedIndices[insert - 1]; }
                        }
                        if (bestIdx >= 0 && bestDiff <= TimeSpan.TicksPerSecond)
                        {
                            index = bestIdx;
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TryGetIndexFromTicks error: {ex}");
            }
            return false;
        }

        /// <summary>
        /// Create a weighted scatter series (circle geometry) from an array of WeightedPoint.
        /// </summary>
        public static ScatterSeries<WeightedPoint, CircleGeometry> CreateWeightedScatterSeries(WeightedPoint[] points, string name, double minDiameter, double maxDiameter)
        {
            if (points == null) throw new ArgumentNullException(nameof(points));
            return new ScatterSeries<WeightedPoint, CircleGeometry>
            {
                Values = points,
                Name = name,
                MinGeometrySize = (float)minDiameter,
                GeometrySize = (float)maxDiameter
            };
        }

        /// <summary>
        /// Creates a CartesianChart from a DataTable using the provided configuration
        /// </summary>
        /// <param name="dt">DataTable containing the chart data</param>
        /// <param name="config">Chart configuration settings</param>
        /// <returns>A configured CartesianChart control</returns>
        /// <param name="overlays">Series to draw over the chart from other tables - see <see cref="ChartOverlay"/>.</param>
        internal static CartesianChart GetChartFromDataTable(DataTable dt, ChartConfiguration config, IReadOnlyList<ChartOverlayData> overlays = null)
        {
            var chart = new CartesianChart
            {
                Location = new System.Drawing.Point(0, 0),
                Dock = DockStyle.Fill
            };

            ConfigureChart(chart, dt, config, overlays);

            // Enable custom tooltips to prevent truncation at chart boundaries
            chart.EnableCustomTooltips();

            // Attach context menu so the returned chart is fully initialized
            AddChartContextMenu(chart, dt);

            return chart;
        }

        /// <summary>
        /// LiveCharts draws on a SkiaSharp control inside its canvas that is anchored, not docked, starting at
        /// 1000x1000.  If the canvas is resized while the chart is still being laid out - e.g. a chart created and
        /// added to a report's panels - the anchor margins can leave that surface a different size from the canvas.
        /// The chart then shows its empty default axes in place of the data until the window is next resized.
        /// </summary>
        private static void FitDrawingSurface(CartesianChart chart)
        {
            foreach (Control canvas in chart.Controls)
            {
                foreach (Control surface in canvas.Controls)
                {
                    if (surface.Bounds == canvas.ClientRectangle) continue;
                    surface.Bounds = canvas.ClientRectangle;
                    chart.CoreChart.Update(new ChartUpdateParams { IsAutomaticUpdate = false, Throttling = false });
                }
            }
        }

        /// <summary>
        /// Measures the chart again once its drawing surface has painted a frame.
        /// <para>
        /// LiveCharts 2 (CartesianChartEngine.Measure) returns early unless the canvas has drawn a frame since the
        /// last measure (Chart.IsRendering compares the canvas's last frame timestamp with the last measure
        /// timestamp), and a skipped measure is never retried.  The Performance report rebuilds its charts on each
        /// instance switch: a new chart is measured empty when it loads, and if its data arrives before the next
        /// paint, that measure is skipped and the chart is left showing its empty default axes (0 to 10) until the
        /// window is resized.  Forcing an unthrottled update alone doesn't help - a frame must be drawn first.
        /// </para>
        /// <para>
        /// SKControl.OnPaint raises Paint before PaintSurface/DrawFrame, so an update posted with BeginInvoke from
        /// the Paint handler runs after the new frame has been drawn, and its measure is not skipped.
        /// Don't remove this without checking that charts still draw when switching instances on the Performance tab.
        /// </para>
        /// </summary>
        private static void RedrawAfterLayout(CartesianChart chart)
        {
            if (chart.IsDisposed) return;
            if (!chart.IsHandleCreated)
            {
                void OnHandleCreated(object sender, EventArgs e)
                {
                    chart.HandleCreated -= OnHandleCreated;
                    RedrawAfterLayout(chart);
                }
                chart.HandleCreated += OnHandleCreated;
                return;
            }

            Control surface;
            try
            {
                surface = chart.GetDrawnControl();
            }
            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            void OnPaint(object sender, PaintEventArgs e)
            {
                surface.Paint -= OnPaint;
                chart.BeginInvoke(() =>
                {
                    if (chart.IsDisposed) return;
                    FitDrawingSurface(chart);
                    chart.CoreChart.Update(new ChartUpdateParams { IsAutomaticUpdate = false, Throttling = false });
                });
            }
            surface.Paint += OnPaint;
            surface.Invalidate();
        }

        /// <summary>
        /// Updates an existing CartesianChart with new data from a DataTable
        /// </summary>
        /// <param name="chart">The existing CartesianChart to update</param>
        /// <param name="dt">DataTable containing the chart data</param>
        /// <param name="config">Chart configuration settings</param>
        /// <param name="overlays">Series to draw over the chart from other tables - see <see cref="ChartOverlay"/>.</param>
        internal static void UpdateChart(CartesianChart chart, DataTable dt, ChartConfiguration config, IReadOnlyList<ChartOverlayData> overlays = null)
        {
            ArgumentNullException.ThrowIfNull(chart);

            // Ensure we are running on the UI thread when touching WinForms controls.
            // If called from a background thread, marshal the call to the UI thread
            // and return so the rest of the method executes on the correct thread.
            try
            {
                if (chart.InvokeRequired)
                {
                    chart.Invoke(new Action(() => UpdateChart(chart, dt, config, overlays)));
                    return;
                }
            }
            catch (ObjectDisposedException)
            {
                // Chart is already disposed; nothing to update.
                return;
            }
            ConfigureChart(chart, dt, config, overlays);

            FitDrawingSurface(chart);
            RedrawAfterLayout(chart);

            // Ensure custom tooltips are enabled
            chart.EnableCustomTooltips();
            // Ensure a context menu is attached so users can copy/save the chart
            try
            {
                if (chart.ContextMenuStrip == null)
                {
                    AddChartContextMenu(chart, dt);
                }
                else
                {
                    // Update the data reference on the existing context menu so handlers operate on the new table
                    try
                    {
                        var existing = chart.ContextMenuStrip.Tag as Retainer<DataTable>;
                        if (existing != null)
                        {
                            existing.Reset(dt);
                        }
                        else
                        {
                            // Replace with a retainer to avoid long-lived strong references
                            chart.ContextMenuStrip.Tag = new Retainer<DataTable>(dt, TimeSpan.FromMinutes(5), () =>
                            {
                                try
                                {
                                    var cmsLocal = chart.ContextMenuStrip;
                                    if (cmsLocal != null && !cmsLocal.IsDisposed)
                                    {
                                        if (cmsLocal.InvokeRequired)
                                            cmsLocal.BeginInvoke(new Action(() => cmsLocal.Tag = null));
                                        else
                                            cmsLocal.Tag = null;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"Retainer onTimeout (UpdateChart): failed to clear cms.Tag: {ex}");
                                }
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"UpdateChart: failed to update context menu tag retainer: {ex}");
                        chart.ContextMenuStrip.Tag = new Retainer<DataTable>(dt, TimeSpan.FromMinutes(5), () =>
                        {
                            try
                            {
                                var cmsLocal = chart.ContextMenuStrip;
                                if (cmsLocal != null && !cmsLocal.IsDisposed)
                                {
                                    if (cmsLocal.InvokeRequired)
                                        cmsLocal.BeginInvoke(new Action(() => cmsLocal.Tag = null));
                                    else
                                        cmsLocal.Tag = null;
                                }
                            }
                            catch (Exception ex2)
                            {
                                Debug.WriteLine($"Retainer onTimeout (UpdateChart fallback): failed to clear cms.Tag: {ex2}");
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"UpdateChart: failed to add context menu: {ex}");
            }
        }

        /// <summary>
        /// Configures a CartesianChart with data and settings
        /// </summary>
        private static void ConfigureChart(CartesianChart chart, DataTable dt, ChartConfiguration config, IReadOnlyList<ChartOverlayData> overlays = null)
        {
            var style = CreateTextStyle();
            (chart.Series, chart.XAxes, chart.YAxes) = ChartBuilder.BuildCartesian(dt, config, style, overlays);

            ChartLegends.SetConfigured(chart, config.LegendPosition);
            chart.LegendTextPaint = style.Paint;
            chart.LegendTextSize = DBADashUser.ChartAxisLabelFontSize;
        }

        /// <summary>
        /// Draws each comparison line dashed, in its series' colour, on its Y axis.  Set straight after the chart is drawn, as the
        /// colours are known up front (see <see cref="ChartSeriesPalette"/>).  Keyed by the line's series name.
        /// </summary>
        internal static void StyleCompareLines(CartesianChart chart, IReadOnlyDictionary<string, (int Axis, System.Drawing.Color Colour)> lines)
        {
            foreach (var series in chart.Series)
            {
                if (series?.Name == null || !lines.TryGetValue(series.Name, out var match)) continue;
                SetScalesYAt(series, match.Axis);
                if (series is ILineSeries line)
                {
                    var colour = new SKColor(match.Colour.R, match.Colour.G, match.Colour.B, match.Colour.A);
                    line.Stroke = new SolidColorPaint(colour)
                    {
                        StrokeThickness = 2,
                        PathEffect = new LiveChartsCore.SkiaSharpView.Painting.Effects.DashEffect(new float[] { 6, 4 })
                    };
                }
            }
        }

        /// <summary>
        /// The chart point under a mouse position, or null when the pointer is not over one.  Takes the
        /// control rather than a chart type so pie and cartesian charts are hit tested the same way.
        /// </summary>
        /// <summary>
        /// How far the pointer must move before <see cref="AttachPointClick"/> works out the cursor again.  Hit testing a chart on
        /// every mouse move is wasted work - the cursor only changes when the pointer leaves a point.
        /// </summary>
        private const int PointClickMouseMoveThresholdPixels = 3;

        /// <summary>How far the pointer may travel between press and release and still count as a click.</summary>
        private const int PointClickTolerancePixels = 3;

        /// <summary>
        /// Makes a chart's points clickable: a hand cursor over a point that can be clicked, and <paramref name="onClick"/> on a click.
        ///
        /// <para>The click is acted on at release rather than press, and only where the pointer stayed put: a press on a chart can
        /// be the start of a drag - resizing a panel from its edge, or panning the chart - and navigating away in the middle of one
        /// would be the last thing the user asked for.</para>
        ///
        /// <para>Whatever the point stands for is resolved at the time of the click (through <paramref name="isClickable"/> and in
        /// <paramref name="onClick"/>) rather than captured here, as charts are updated in place when their data is refreshed.</para>
        /// </summary>
        /// <param name="chartControl">The chart</param>
        /// <param name="isClickable">Whether the pointer at this location is over a point that can be clicked</param>
        /// <param name="onClick">Called on a click at this location.  Where nothing is clickable there it's for the caller to ignore.</param>
        internal static void AttachPointClick(Control chartControl, Func<System.Drawing.Point, bool> isClickable, Action<System.Drawing.Point> onClick)
        {
            ArgumentNullException.ThrowIfNull(chartControl);
            ArgumentNullException.ThrowIfNull(isClickable);
            ArgumentNullException.ThrowIfNull(onClick);

            var pressedAt = (System.Drawing.Point?)null;
            chartControl.MouseDown += (_, e) => pressedAt = e.Button == MouseButtons.Left ? e.Location : null;

            chartControl.MouseUp += (_, e) =>
            {
                var pressed = pressedAt;
                pressedAt = null;
                if (e.Button != MouseButtons.Left || pressed == null) return;
                if (Math.Abs(e.X - pressed.Value.X) > PointClickTolerancePixels
                    || Math.Abs(e.Y - pressed.Value.Y) > PointClickTolerancePixels) return;
                onClick(e.Location);
            };

            // Whether the pointer is over a point is worked out only when it has moved enough to be worth hit testing again, but the
            // cursor is set from that answer on every move.  A panel's resize helper can set the cursor on every move too, so a hand
            // set once would be cleared again by the next twitch of the mouse - which is why re-asserting it is not the redundancy it
            // looks like.
            var lastPosition = System.Drawing.Point.Empty;
            var overPoint = false;
            chartControl.MouseMove += (_, e) =>
            {
                if (Math.Abs(e.X - lastPosition.X) > PointClickMouseMoveThresholdPixels
                    || Math.Abs(e.Y - lastPosition.Y) > PointClickMouseMoveThresholdPixels)
                {
                    lastPosition = e.Location;
                    overPoint = isClickable(e.Location);
                }
                if (overPoint)
                {
                    if (chartControl.Cursor != Cursors.Hand) chartControl.Cursor = Cursors.Hand;
                }
                else if (chartControl.Cursor == Cursors.Hand)
                {
                    // Only the cursor this handler set is cleared - something else (e.g. a resize helper) may own the cursor elsewhere
                    chartControl.Cursor = Cursors.Default;
                }
            };

            chartControl.MouseLeave += (_, _) =>
            {
                overPoint = false;
                if (chartControl.Cursor == Cursors.Hand) chartControl.Cursor = Cursors.Default;
            };
        }

        internal static ChartPoint GetPointAt(Control chartControl, System.Drawing.Point location)
        {
            if (chartControl is not IChartView view) return null;
            try
            {
                // The same strategy LiveCharts uses for its own pointer down event, so a point is clickable
                // exactly where the chart already shows it as hovered.
                return view.GetPointsAt(new LiveChartsCore.Drawing.LvcPointD(location.X, location.Y),
                        LiveChartsCore.Measure.FindingStrategy.Automatic, LiveChartsCore.Measure.FindPointFor.PointerDownEvent)
                    .FirstOrDefault();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ChartHelper.GetPointAt error: {ex}");
                return null;
            }
        }

        /// <summary>
        /// The row of a chart's source table that a clicked point was drawn from, or null when the point
        /// cannot be traced back to a single row - an aggregated pie slice, or a chart whose series are
        /// whole columns rather than rows.
        ///
        /// Matched on value rather than on the point's position in its series: rows the chart could not
        /// plot are dropped as the series is built, so the nth point is not reliably the nth row.
        /// </summary>
        internal static DataRow FindSourceRow(DataTable dt, ChartConfigurationBase config, ChartPoint point)
        {
            if (dt == null || point == null) return null;
            try
            {
                return config switch
                {
                    PieChartConfiguration pie => FindPieSourceRow(dt, pie, point),
                    ChartConfiguration cartesian => FindCartesianSourceRow(dt, cartesian, point),
                    _ => null
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ChartHelper.FindSourceRow error: {ex}");
                return null;
            }
        }

        /// <summary>
        /// Each pie slice is a series named for its category, so the clicked slice names the row it came
        /// from.  A pie built from MetricColumns has no category column and so no row to find.
        /// </summary>
        private static DataRow FindPieSourceRow(DataTable dt, PieChartConfiguration config, ChartPoint point)
        {
            var category = point.Context?.Series?.Name;
            if (string.IsNullOrEmpty(category)) return null;
            if (string.IsNullOrWhiteSpace(config.CategoryColumn) || !dt.Columns.Contains(config.CategoryColumn)) return null;

            var nullLabel = string.IsNullOrWhiteSpace(config.NullCategoryLabel) ? "(null)" : config.NullCategoryLabel;
            return dt.Rows.Cast<DataRow>().FirstOrDefault(r =>
            {
                var value = r[config.CategoryColumn];
                var label = value == null || value == DBNull.Value ? nullLabel : value.ToString();
                return string.Equals(label, category, StringComparison.Ordinal);
            });
        }

        /// <summary>
        /// A cartesian point carries its X value, which is what identifies its row: ticks on a time axis,
        /// the value itself on a numeric one, the category's position otherwise.  Nearest rather than exact
        /// on the first two - a tick count is larger than a double holds exactly, so the value that comes
        /// back from the chart is a few ticks off the one that went in.
        /// </summary>
        private static DataRow FindCartesianSourceRow(DataTable dt, ChartConfiguration config, ChartPoint point)
        {
            // An overlay's point came from another table, so whichever row of this one shares its X value isn't it
            if (IsOverlaySeries(point.Context?.Series)) return null;
            if (string.IsNullOrWhiteSpace(config.XColumn) || !dt.Columns.Contains(config.XColumn)) return null;
            var x = point.Coordinate.SecondaryValue;
            if (double.IsNaN(x)) return null;

            switch (DetectXAxisKind(dt, config.XColumn))
            {
                case XAxisKind.DateTime:
                    // A second is far below the gap between two points on any bucketed chart, and far above
                    // the error in the round trip through a double.
                    return FindNearestRow(dt, r => TryConvertToDateTime(r[config.XColumn], out var d) ? d.Ticks : (double?)null,
                        x, TimeSpan.TicksPerSecond);

                case XAxisKind.Numeric:
                    return FindNearestRow(dt, r => TryConvertToDouble(r[config.XColumn], out var d) ? d : (double?)null,
                        x, Math.Max(1e-6, Math.Abs(x) * 1e-9));

                default:
                    var categories = BuildCategoriesFromTable(dt, config.XColumn);
                    var index = (int)Math.Round(x);
                    if (index < 0 || index >= categories.Length) return null;
                    var category = categories[index];
                    return dt.Rows.Cast<DataRow>()
                        .FirstOrDefault(r => string.Equals(r[config.XColumn]?.ToString(), category, StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// The row whose X value is closest to the one clicked, or null when the closest is further away
        /// than <paramref name="tolerance"/> - which means the point did not come from this table.
        /// </summary>
        internal static DataRow FindNearestRow(DataTable dt, Func<DataRow, double?> getValue, double target, double tolerance)
        {
            DataRow nearest = null;
            var nearestDistance = double.MaxValue;
            foreach (DataRow row in dt.Rows)
            {
                var value = getValue(row);
                if (value == null) continue;
                var distance = Math.Abs(value.Value - target);
                if (distance >= nearestDistance) continue;
                nearestDistance = distance;
                nearest = row;
            }
            return nearestDistance <= tolerance ? nearest : null;
        }

        private static ChartTextStyle CreateTextStyle() => new()
        {
            Paint = CreateLabelPaint(),
            LabelFontSize = DBADashUser.ChartAxisLabelFontSize,
            NameFontSize = DBADashUser.ChartAxisNameFontSize
        };

        private static SolidColorPaint CreateLabelPaint()
        {
            return DBADashUser.SelectedTheme.ThemeIdentifier == ThemeType.Dark
                ? new SolidColorPaint(DashColors.White.ToSKColor())
                : new SolidColorPaint(DashColors.TrimbleBlueDark.ToSKColor());
        }

        internal static bool IsColorsReady(CartesianChart chart)
        {
            var colors = ExtractColorsFromChart(chart);
            return colors.Values.All(color => color != SKColors.Gray);
        }

        internal static async Task WaitForColorsToBeReady(CartesianChart chart, CancellationToken cts)
        {
            const int maxWaitMs = 2000; // Maximum 2 seconds wait
            const int pollIntervalMs = 50;
            var elapsed = 0;

            while (!IsColorsReady(chart) && elapsed < maxWaitMs)
            {
                await Task.Delay(pollIntervalMs, cts);
                elapsed += pollIntervalMs;
            }
        }

        internal static Dictionary<string, SKColor> ExtractColorsFromChart(CartesianChart chart)
        {
            if (chart == null)
                throw new ArgumentNullException(nameof(chart), "Chart cannot be null");

            var seriesColors = new Dictionary<string, SKColor>();

            if (chart.Series == null)
                return seriesColors;

            foreach (var series in chart.Series)
            {
                if (series?.Name == null)
                    continue;

                SKColor color = SKColors.Gray;

                // Extract color based on series type (handle both DateTimePoint and ObservablePoint series)
                switch (series)
                {
                    case StackedAreaSeries<DateTimePoint> areaSeriesD:
                        if (areaSeriesD.Fill is SolidColorPaint fpD) color = fpD.Color;
                        break;

                    case StackedColumnSeries<DateTimePoint> columnSeriesD:
                        if (columnSeriesD.Fill is SolidColorPaint fpDc) color = fpDc.Color;
                        break;

                    case ColumnSeries<DateTimePoint> columnSeriesDt:
                        if (columnSeriesDt.Fill is SolidColorPaint fpDt) color = fpDt.Color;
                        break;

                    case LineSeries<DateTimePoint> lineSeriesD:
                        if (lineSeriesD.Stroke is SolidColorPaint spD) color = spD.Color;
                        break;

                    case StackedAreaSeries<ObservablePoint> areaSeriesO:
                        if (areaSeriesO.Fill is SolidColorPaint fpO) color = fpO.Color;
                        break;

                    case StackedColumnSeries<ObservablePoint> columnSeriesO:
                        if (columnSeriesO.Fill is SolidColorPaint fpOc) color = fpOc.Color;
                        break;

                    case ColumnSeries<ObservablePoint> columnSeriesO2:
                        if (columnSeriesO2.Fill is SolidColorPaint fpO2) color = fpO2.Color;
                        break;

                    case LineSeries<ObservablePoint> lineSeriesO:
                        if (lineSeriesO.Stroke is SolidColorPaint spO) color = spO.Color;
                        break;
                }

                seriesColors[series.Name] = color;
            }
            return seriesColors;
        }

        /// <summary>
        /// Manages applying an InnerRadius fraction to a PieChart by computing
        /// the pixel MaxRadialColumnWidth value for each PieSeries based on
        /// the chart control size. The manager attaches a SizeChanged handler
        /// and unregisters it when the chart is disposed.
        /// </summary>
        private sealed class PieDonutManager
        {
            private readonly Control chart;
            private readonly List<ISeries> series;
            private readonly double innerFraction;

            public PieDonutManager(Control chart, List<ISeries> series, double innerFraction)
            {
                this.chart = chart ?? throw new ArgumentNullException(nameof(chart));
                this.series = series ?? throw new ArgumentNullException(nameof(series));
                this.innerFraction = Math.Clamp(innerFraction, 0.0, 1.0);

                // attach handlers
                this.chart.SizeChanged += Chart_SizeChanged;
                this.chart.Disposed += Chart_Disposed;

                // initial apply
                ApplyMaxRadialColumnWidth();
            }

            private void Chart_SizeChanged(object sender, EventArgs e)
            {
                ApplyMaxRadialColumnWidth();
            }

            private void Chart_Disposed(object sender, EventArgs e)
            {
                // detach handlers to allow GC of captured objects
                try
                {
                    chart.SizeChanged -= Chart_SizeChanged;
                    chart.Disposed -= Chart_Disposed;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"PieDonutManager.Chart_Disposed cleanup error: {ex}");
                }
            }

            private void ApplyMaxRadialColumnWidth()
            {
                try
                {
                    ChartBuilder.SetInnerRadius(series, innerFraction, chart.ClientSize.Width, chart.ClientSize.Height);
                }
                catch (Exception ex)
                {
                    // swallow - do not let UI fail on layout hiccups, but log for diagnostics
                    Debug.WriteLine($"ChartHelper.PieDonutManager.ApplyMaxRadialColumnWidth error: {ex}");
                }
            }
        }
    }
}