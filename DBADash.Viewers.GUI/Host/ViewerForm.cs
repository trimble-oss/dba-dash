using DBADashGUI.Charts;
using DBADash.Deadlock.Model;
using DBADash.QueryPlan;
using DBADash.QueryPlan.Model;
using DBADashGUI.Controls;
using DBADashGUI.CustomReports;
using DBADashGUI.Deadlocks;
using DBADashGUI.Grids;
using DBADashGUI.QueryPlans;
using DBADashGUI.ShellIntegration;
using DBADashGUI.Theme;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// The viewer window: every query plan, deadlock graph and result set open, one to a tab, in a single window
    /// rather than one window per file type.
    ///
    /// Comparing artifacts is a common reason to open more than one - the plan before a change and after it, a
    /// deadlock and the plan for the statement that lost it - and a window each for that leaves the reader
    /// juggling windows rather than reading them.  So anything opened from anywhere joins the window already
    /// open, on a tab of its own, and the window closes with its last tab.  Each tab is a whole viewer - see
    /// <see cref="QueryPlanViewerControl"/> and <see cref="DeadlockViewerControl"/> - with its own toolbar, so
    /// nothing about one leaks into another and the toolbar shown is simply whichever tab is in front.
    ///
    /// With nothing open yet - <see cref="ShowEmpty"/> - the window shows a placeholder tab to open a file
    /// from instead of one of the real viewers, which it's replaced by once there's something to show.
    /// </summary>
    public sealed class ViewerForm : Form
    {
        private readonly DocumentTabControl _documents = new() { Dock = DockStyle.Fill };

        /// <summary>The window plans and deadlocks open into: the one used last, while it is open.</summary>
        private static ViewerForm _current;

        /// <summary>The placeholder tab shown while the window has nothing else open; removed once it does.</summary>
        private TabPage _startTab;

        private ViewerForm()
        {
            ViewerSettings.ConnectDateTimeFormat();
            Text = ViewerApp.Identity.DisplayName;
            Icon = Resources.PlanViewerIcon;
            Width = 1300;
            Height = 820;

            // No parent to centre on when the viewer was opened on its own from a file.
            StartPosition = IsStandalone ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;

            Controls.Add(_documents);

            _documents.CloseRequested += (_, page) => CloseTab(page);
            _documents.SelectedIndexChanged += (_, _) => ShowTitle();
            _documents.TabMenuOpening += (_, e) => AddCompareStatisticsMenu(e.Page, e.Menu);

            // Plans and graphs dropped on the window open in it, the quickest way to compare a few saved ones -
            // including while the placeholder tab is showing, since neither it nor the tab strip registers as
            // its own drop target, so the drop reaches the form.
            AllowDrop = true;
            DragEnter += (_, e) => e.Effect = DroppedFiles(e.Data).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
            DragDrop += (_, e) =>
            {
                _current = this;
                ViewerApp.OpenFiles(DroppedFiles(e.Data));
            };

            Activated += (_, _) => _current = this;
            this.ApplyTheme();
        }

        /// <summary>
        /// Set when the viewer is all that is running - a file opened from Explorer rather than from the GUI.
        /// </summary>
        public static bool IsStandalone { get; set; }

        /// <summary>
        /// Shows the window with a placeholder tab to open a file from, rather than a real viewer - the
        /// stand-alone viewer's start-up with no file given, or a file that failed to open.  Reuses the window
        /// already open, if there is one, rather than opening a second.
        /// </summary>
        public static void ShowEmpty()
        {
            if (_current is { IsDisposed: false })
            {
                if (_current.WindowState == FormWindowState.Minimized) _current.WindowState = FormWindowState.Normal;
                _current.Activate();
                return;
            }

            _current = new ViewerForm();
            _current.AddStartTab();
            _current.Show();
        }

        /// <summary>
        /// Show a plan on a tab of the window, opening it if there is none.  A plan that is already open is
        /// brought to the front rather than opened a second time.
        /// </summary>
        /// <param name="missingIndexes">True to open it on its Missing Indexes tab, where it has suggestions.</param>
        public static void OpenQueryPlan(ExecutionPlan plan, string sourceXml, string fileName = null, IViewerHost host = null,
            ILivePlanSource live = null, bool missingIndexes = false)
        {
            var window = _current is { IsDisposed: false } ? _current : null;

            if (window is null)
            {
                window = _current = new ViewerForm();
                window.AddQueryPlanTab(plan, sourceXml, fileName, host, live, missingIndexes);
                window.Show();
                return;
            }

            window.AddQueryPlanTab(plan, sourceXml, fileName, host, live, missingIndexes);

            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        /// <summary>
        /// Show a deadlock source on a tab of the window, opening it if there is none.  A source that is
        /// already open is brought to the front rather than opened a second time.
        /// </summary>
        public static void OpenDeadlock(IReadOnlyList<DeadlockGraph> graphs, string sourceXml, string fileName = null,
            IViewerHost host = null)
        {
            var window = _current is { IsDisposed: false } ? _current : null;

            if (window is null)
            {
                window = _current = new ViewerForm();
                window.AddDeadlockTab(graphs, sourceXml, fileName, host);
                window.Show();
                return;
            }

            window.AddDeadlockTab(graphs, sourceXml, fileName, host);

            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        /// <summary>Offered once per process at most - the bar isn't something to see again on every file opened.</summary>
        private static bool _ssmsExtensionUpdateOffered;

        /// <summary>
        /// Offers the SSMS extension this build carries, on a bar across the top of the window, when it's newer than
        /// the one that just handed over a file - one that predates a feature the app now has, e.g. after DBA Dash was
        /// upgraded but the extension wasn't.  Not offered for a version the user chose to skip.
        /// </summary>
        public static void OfferSsmsExtensionUpdate()
        {
            if (_ssmsExtensionUpdateOffered || _current is not { IsDisposed: false } window) return;

            var installed = SsmsExtensionInstaller.LastLaunchedVersion;
            if (!SsmsExtensionInstaller.IsNewerThan(installed)) return;

            var available = SsmsExtensionInstaller.EmbeddedVersion;
            if (ViewerSettings.SsmsExtensionSkippedVersion == available.ToString()) return;

            _ssmsExtensionUpdateOffered = true;
            window.ShowSsmsExtensionUpdateBar(installed, available);
        }

        private void ShowSsmsExtensionUpdateBar(Version installed, Version available)
        {
            var bar = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                Dock = DockStyle.Top,
                Name = "SsmsExtensionUpdateBar",
                Renderer = new NoticeBarRenderer(),
                ForeColor = NoticeBarRenderer.Text,
                Padding = new Padding(6, 3, 4, 5)
            };

            // Kept short, so the actions after it are never pushed into the overflow.
            bar.Items.Add(new ToolStripLabel(
                $"A newer DBA Dash SSMS extension is available: {available}" +
                (installed == null ? "." : $" (installed: {installed}).")));

            // The one action the bar is for, as a filled button - the text around it is plainly not clickable.
            var update = new ToolStripButton("Update SSMS Extension...")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Tag = NoticeBarRenderer.PrimaryTag,
                Padding = new Padding(8, 1, 8, 1),
                Margin = new Padding(8, 1, 4, 2),
                ToolTipText = "Runs the SSMS extension installer.  SSMS needs to be closed to finish the update."
            };
            update.Click += (_, _) =>
            {
                RemoveBar();
                ViewerApp.InstallSsmsExtension();
            };
            bar.Items.Add(update);

            var skip = new ToolStripLabel("Skip this version")
            {
                IsLink = true,
                LinkBehavior = LinkBehavior.HoverUnderline,
                LinkColor = NoticeBarRenderer.Link,
                ActiveLinkColor = NoticeBarRenderer.Link,
                Margin = new Padding(8, 1, 0, 2),
                ToolTipText = $"Don't offer {available} again"
            };
            skip.Click += (_, _) =>
            {
                RemoveBar();
                ViewerSettings.SsmsExtensionSkippedVersion = available.ToString();
                ViewerSettings.Save();
            };
            bar.Items.Add(skip);

            var close = new ToolStripButton("✕")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = "Close"
            };
            close.Click += (_, _) => RemoveBar();
            bar.Items.Add(close);

            Controls.Add(bar);
            // The tabs fill what's left below it: docking goes in reverse z-order.
            _documents.BringToFront();

            void RemoveBar()
            {
                Controls.Remove(bar);
                bar.Dispose();
            }
        }

        /// <summary>
        /// A notice bar in Trimble's warning yellows, rather than themed like the toolbars below it, so it stands out
        /// from them - in the dark theme too, as Visual Studio's own yellow info bars do.  A pale background with the
        /// stronger yellow as a rule along the bottom; the primary action a button filled in that yellow, lighter on
        /// hover; a secondary one a link, in Trimble blue.
        /// </summary>
        private sealed class NoticeBarRenderer : ToolStripProfessionalRenderer
        {
            /// <summary>Tags the button drawn as the bar's primary action.</summary>
            internal const string PrimaryTag = "Primary";

            internal static readonly Color Background = ColorTranslator.FromHtml("#fff5e4");
            internal static readonly Color Hover = ColorTranslator.FromHtml("#fec157");
            internal static readonly Color Accent = ColorTranslator.FromHtml("#fbad26");
            internal static readonly Color Link = ColorTranslator.FromHtml("#0063a3");
            // Dark enough to read on all three yellows.
            internal static readonly Color Text = ColorTranslator.FromHtml("#252a2e");

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using var brush = new SolidBrush(Background);
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using var brush = new SolidBrush(Accent);
                e.Graphics.FillRectangle(brush, 0, e.ToolStrip.Height - 2, e.ToolStrip.Width, 2);
            }

            protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
            {
                var bounds = new Rectangle(Point.Empty, e.Item.Size);

                if (Equals(e.Item.Tag, PrimaryTag))
                {
                    // Filled at rest, so it reads as a button; lighter on hover, the text colour's outline pressed.
                    using var fill = new SolidBrush(e.Item.Selected && !e.Item.Pressed ? Hover : Accent);
                    e.Graphics.FillRectangle(fill, bounds);
                    using var border = new Pen(e.Item.Pressed ? Text : ControlPaint.Dark(Accent, 0.1f));
                    e.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
                    return;
                }

                if (!e.Item.Selected && !e.Item.Pressed) return;

                using var brush = new SolidBrush(e.Item.Pressed ? Accent : Hover);
                e.Graphics.FillRectangle(brush, bounds);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                // A link label paints in its own LinkColor.
                if (e.Item is not ToolStripLabel { IsLink: true }) e.TextColor = Text;
                base.OnRenderItemText(e);
            }
        }

        /// <summary>
        /// Show a grid file on a new tab of the window, opening it if there is none - a result set, or a DataSet of
        /// several tables.  Always a new tab: unlike a plan or a graph, the same result set opened twice is more likely
        /// a re-run query whose results have moved on.
        ///
        /// The tab and window appear straight away, saying the file is loading, and the file is read off the UI thread:
        /// a result set can run to hundreds of MB, and reading that on the UI thread would hang the window - or the
        /// whole DBA Dash GUI, opening one from its Tools menu.
        /// </summary>
        public static void OpenGridFile(string path)
        {
            var window = _current is { IsDisposed: false } ? _current : null;

            if (window is null)
            {
                window = _current = new ViewerForm();
                window.AddGridFileTab(path);
                window.Show();
                return;
            }

            window.AddGridFileTab(path);

            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        /// <summary>
        /// Shows tables already in memory on a new tab - JSON from a grid's cell, opened as a grid of its own.  On the
        /// window <paramref name="from"/> is on, where that's a viewer window, else the one used last.
        /// </summary>
        public static void OpenGrid(DataSet dataSet, string title, Form from = null)
        {
            var window = from as ViewerForm ?? (_current is { IsDisposed: false } ? _current : null);

            if (window is null)
            {
                window = _current = new ViewerForm();
                window.AddGridTab(dataSet, title);
                window.Show();
                return;
            }

            window.AddGridTab(dataSet, title);

            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        private void AddGridTab(DataSet dataSet, string title)
        {
            if (dataSet.Tables.Count == 1)
            {
                var grid = new GridViewerControl(dataSet.Tables[0], title) { Dock = DockStyle.Fill };
                AddTab(grid, grid.Title, grid.TabToolTip);
            }
            else
            {
                var dataSetViewer = new DataSetViewerControl(dataSet, title) { Dock = DockStyle.Fill };
                AddTab(dataSetViewer, dataSetViewer.Title, dataSetViewer.TabToolTip);
            }
        }

        private void AddGridFileTab(string path)
        {
            var fileName = Path.GetFileName(path);
            var loading = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 11F),
                Text = $"Loading {fileName}...",
                UseWaitCursor = true
            };
            var page = AddTab(loading, fileName, path);
            // Built after the form's own ApplyTheme() already ran, as the start tab's content is.
            loading.ApplyTheme();

            // Taken before the read, so a change made while it's read is seen by the grid's watch.
            var stamp = GridViewerControl.FileStamp(path);

            // The load is handed back to the window with BeginInvoke, which needs its handle - and a new window isn't
            // shown until after this returns, possibly after a small file has already loaded.
            _ = Handle;
            Task.Run(() => GridSerializer.LoadDataSet(path)).ContinueWith(load =>
            {
                try
                {
                    BeginInvoke(() => ShowLoadedGridFile(page, path, fileName, load, stamp));
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                    // The window closed while the file loaded.
                    if (load.Status == TaskStatus.RanToCompletion) load.Result.Dispose();
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Swaps the tab's loading message for the grid, once the file has been read on a background thread.  A file
        /// that couldn't be read is reported and its tab closed - leaving the start tab if it was the only one, as a
        /// file that fails to open from Explorer does.
        /// </summary>
        private void ShowLoadedGridFile(TabPage page, string path, string fileName, Task<DataSet> load,
            (DateTime WriteUtc, long Length)? stamp)
        {
            try
            {
                var dataSet = load.GetAwaiter().GetResult();

                // Closed while it loaded.
                if (page.IsDisposed)
                {
                    dataSet.Dispose();
                    return;
                }

                // The query's messages, where the SSMS extension sent them - shown on a tab of their own beside the
                // results, not listed as one of them.
                var messages = QueryResultsViewerControl.TakeMessages(dataSet);

                Control viewer;
                string title, tooltip;
                if (messages != null && dataSet.Tables.Count == 0)
                {
                    // The Messages tab opened on its own - a query with no results, opened for its statistics.
                    var dataSetTitle = dataSet.ExtendedProperties["Title"] as string;
                    viewer = null;
                    title = tooltip = string.IsNullOrWhiteSpace(dataSetTitle) ? fileName : dataSetTitle;
                }
                else if (dataSet.Tables.Count == 1)
                {
                    // The SSMS extension names the tab in the table's extended properties, rather than leaving it
                    // named after its temp file.
                    var table = dataSet.Tables[0];
                    var tableTitle = table.ExtendedProperties["Title"] as string;
                    var grid = new GridViewerControl(table, string.IsNullOrWhiteSpace(tableTitle) ? fileName : tableTitle)
                    {
                        Dock = DockStyle.Fill
                    };
                    if (messages == null && stamp is { } fileStamp)
                    {
                        grid.SetSource(path, fileStamp);
                        WireGridReload(page, grid);
                    }
                    (viewer, title, tooltip) = (grid, grid.Title, grid.TabToolTip);
                }
                else
                {
                    // A DataSet the DBA Dash service saved, such as one left in its Failed folder - or all of a query's
                    // result sets from the SSMS extension, which names the tab as it does for one.
                    var dataSetTitle = dataSet.ExtendedProperties["Title"] as string;
                    var dataSetViewer = new DataSetViewerControl(dataSet, string.IsNullOrWhiteSpace(dataSetTitle) ? fileName : dataSetTitle)
                    {
                        Dock = DockStyle.Fill
                    };
                    // Not for the SSMS extension's temp file: the results came from a query, not a file.
                    if (messages == null && stamp is { } fileStamp)
                    {
                        dataSetViewer.SetSource(path, fileStamp);
                        WireGridReload(page, dataSetViewer);
                    }
                    (viewer, title, tooltip) = (dataSetViewer, dataSetViewer.Title, dataSetViewer.TabToolTip);
                }

                if (messages != null)
                {
                    viewer = new QueryResultsViewerControl(viewer, title, tooltip, messages, dataSet) { Dock = DockStyle.Fill };
                }

                var loading = page.Controls[0];
                page.Controls.Clear();
                loading.Dispose();
                page.Controls.Add(viewer);
                page.Text = title;
                page.ToolTipText = tooltip;
                if (_documents.SelectedTab == page) ShowTitle();
            }
            catch (Exception ex)
            {
                if (!page.IsDisposed)
                {
                    if (_documents.TabCount == 1) AddStartTab();
                    CloseTab(page);
                }

                CommonShared.ShowExceptionDialog(ex, "Error opening grid", text: $"{path} could not be opened as a grid.");
            }
        }

        /// <summary>Lets the grid's Reload button and Watch setting read its file again on this tab.</summary>
        private void WireGridReload(TabPage page, IFileGridViewer grid) =>
            grid.ReloadRequested += (source, manual) => ReloadGridFile(page, source, manual);

        /// <summary>
        /// Reads a grid's file again, for one still being written: a log that has had records added since it was opened.
        /// The new grid keeps the filter and the Watch setting, but starts again at the top with the columns' widths
        /// fitted to the data - the file is read on a background thread, as opening one is.  A watch that finds nothing
        /// wrong with the read says nothing; the Reload button reports a file that can't be read.
        /// </summary>
        private void ReloadGridFile(TabPage page, IFileGridViewer grid, bool manual)
        {
            var path = grid.SourcePath;
            if (GridViewerControl.FileStamp(path) is not { } stamp)
            {
                if (manual) MessageBox.Show(this, $"{path} is no longer there.", "Reload", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // One read at a time: a change made during it is seen by the watch once it's done.  The stamp is only taken
            // as read when the read succeeds (SetSource) - a read that fails is tried again at the next change.
            if (grid.ReloadInProgress) return;
            grid.ReloadInProgress = true;
            Task.Run(() => GridSerializer.LoadDataSet(path)).ContinueWith(load =>
            {
                try
                {
                    BeginInvoke(() => ShowReloadedGridFile(page, grid, path, stamp, load, manual));
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                    // The window closed while the file loaded.
                    grid.ReloadInProgress = false;
                    if (load.Status == TaskStatus.RanToCompletion) load.Result.Dispose();
                }
            }, TaskScheduler.Default);
        }

        private void ShowReloadedGridFile(TabPage page, IFileGridViewer old, string path, (DateTime WriteUtc, long Length) stamp,
            Task<DataSet> load, bool manual)
        {
            // A chart is being set up for a grid that this could replace, so it waits for that: the chart is then remembered, and
            // the new grid shows it.  Disposed rather than closed, as the chart is added between the two.
            if (OwnedForms.OfType<ConfigureChart>().FirstOrDefault() is { } chartDialog)
            {
                chartDialog.Disposed += (_, _) =>
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(() => ShowReloadedGridFile(page, old, path, stamp, load, manual));
                };
                return;
            }

            DataSet dataSet = null;
            try
            {
                dataSet = load.GetAwaiter().GetResult();

                // The tab was closed, or its grid replaced by a later reload, while the file loaded.
                if (page.IsDisposed || page.Controls.Count == 0 || !ReferenceEquals(page.Controls[0], old) ||
                    dataSet.Tables.Count == 0)
                {
                    dataSet.Dispose();
                    return;
                }

                // A log that has only gained records: those are added, and the grid is left as it is - its scroll
                // position, sort, filter and column widths included.
                if (dataSet.Tables.Count == 1 && old is GridViewerControl oldGrid && oldGrid.TryAppendRows(dataSet.Tables[0]))
                {
                    old.SetSource(path, stamp);
                    dataSet.Dispose();
                    return;
                }

                // Anything else - a file rewritten, or with columns changed - is shown afresh: as one grid or a list of
                // tables, whichever it is now, as a workbook can have gained or lost a sheet.
                IFileGridViewer viewer;
                if (dataSet.Tables.Count == 1)
                {
                    var table = dataSet.Tables[0];
                    var grid = new GridViewerControl(table, old.Title) { Dock = DockStyle.Fill };
                    // A grid on its own keeps its filter whatever its table is called - a renamed sheet, say.
                    grid.ApplyRowFilter(old is GridViewerControl single
                        ? single.RowFilter
                        : old.TableFilters.GetValueOrDefault(table.TableName));
                    viewer = grid;
                }
                else
                {
                    var dataSetViewer = new DataSetViewerControl(dataSet, old.Title) { Dock = DockStyle.Fill };
                    dataSetViewer.ContinueFrom(old);
                    viewer = dataSetViewer;
                }

                viewer.SetSource(path, stamp);
                WireGridReload(page, viewer);
                // After SetSource: the watch needs the file to check.
                viewer.WatchForNewData = old.WatchForNewData;

                page.Controls.Clear();
                page.Controls.Add((Control)viewer);
                ((Control)old).Dispose();
                page.ToolTipText = viewer.TabToolTip;
                if (_documents.SelectedTab == page) ShowTitle();
            }
            catch (Exception ex)
            {
                dataSet?.Dispose();
                if (manual)
                {
                    CommonShared.ShowExceptionDialog(ex, "Error reloading grid", text: $"{path} could not be read again.");
                }
            }
            finally
            {
                old.ReloadInProgress = false;
            }
        }

        private void AddQueryPlanTab(ExecutionPlan plan, string sourceXml, string fileName, IViewerHost host, ILivePlanSource live = null,
            bool missingIndexes = false)
        {
            // A live plan is the request, not the XML. The same XML can be a static capture or another session, and a
            // refresh changes the XML, so neither is a reason to reuse a tab that is not following this request.
            if (live != null)
            {
                if (!string.IsNullOrEmpty(live.RequestKey))
                {
                    var following = _documents.TabPages.Cast<TabPage>()
                        .FirstOrDefault(p => p.Controls.Count > 0 && p.Controls[0] is QueryPlanViewerControl viewer &&
                                             string.Equals(viewer.LiveRequestKey, live.RequestKey, StringComparison.Ordinal));
                    if (following is not null)
                    {
                        _documents.SelectedTab = following;
                        return;
                    }
                }
            }
            else
            {
                var open = _documents.TabPages.Cast<TabPage>()
                    .FirstOrDefault(p => p.Controls.Count > 0 && p.Controls[0] is QueryPlanViewerControl viewer &&
                                         string.Equals(viewer.SourceXml, sourceXml, StringComparison.Ordinal));

                if (open is not null)
                {
                    _documents.SelectedTab = open;
                    if (missingIndexes) ((QueryPlanViewerControl)open.Controls[0]).OpenMissingIndexes();
                    return;
                }
            }

            var control = new QueryPlanViewerControl(plan, sourceXml, fileName, host, live) { Dock = DockStyle.Fill };
            if (missingIndexes) control.OpenMissingIndexes();
            AddTab(control, control.Title, control.TabToolTip);
        }

        /// <summary>
        /// The deadlock viewer the user is most likely looking at, for the GUI's MCP context - see <see cref="Showing{T}"/>.
        /// </summary>
        public static DeadlockViewerControl ShowingDeadlock() => Showing<DeadlockViewerControl>();

        /// <summary>The plan viewer the user is most likely looking at - see <see cref="Showing{T}"/>.</summary>
        public static QueryPlanViewerControl ShowingQueryPlan() => Showing<QueryPlanViewerControl>();

        /// <summary>
        /// The open viewer of a kind that the user is most likely looking at: the selected tab of the viewer window
        /// used last, then the selected tab of any other viewer window, then the newest tab of that kind in the
        /// window used last.  Null when none is open.  Called on the UI thread.
        /// </summary>
        private static T Showing<T>() where T : Control
        {
            static T Content(TabPage page) => page?.Controls.Count > 0 ? page.Controls[0] as T : null;

            var windows = Application.OpenForms.OfType<ViewerForm>().Where(w => !w.IsDisposed)
                .OrderBy(w => ReferenceEquals(w, _current) ? 0 : 1)
                .ToList();

            return windows.Select(w => Content(w._documents.SelectedTab)).FirstOrDefault(c => c is not null)
                   ?? windows.SelectMany(w => w._documents.TabPages.Cast<TabPage>().Reverse()).Select(Content)
                       .FirstOrDefault(c => c is not null);
        }

        private static QueryResultsViewerControl QueryResults(TabPage page) =>
            page?.Controls.Count > 0 ? page.Controls[0] as QueryResultsViewerControl : null;

        /// <summary>
        /// Compare Statistics With, on the right click menu of a tab with statistics: each run on every other tab with
        /// them - the whole query, or each part of one split at PRINT 'DBADash-Compare'.
        /// </summary>
        private void AddCompareStatisticsMenu(TabPage page, ContextMenuStrip menu)
        {
            if (CompareStatisticsMenu(page) is not { } compare) return;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(compare);
        }

        /// <summary>The Compare Statistics With item for <paramref name="page"/>'s menu, or null for a tab without statistics.</summary>
        public ToolStripMenuItem CompareStatisticsMenu(TabPage page)
        {
            if (QueryResults(page) is not { Runs.Count: > 0 } from) return null;

            var compare = new ToolStripMenuItem("Compare Statistics With");
            foreach (var other in _documents.TabPages.Cast<TabPage>().Where(p => !ReferenceEquals(p, page)))
            {
                if (QueryResults(other) is not { Runs.Count: > 0 } target) continue;
                foreach (var run in target.Runs)
                {
                    var text = target.IsSplit ? $"{other.Text} - {run.Label}" : other.Text;
                    compare.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, _) => CompareStatistics([.. from.Runs, run]))
                    {
                        ToolTipText = other.ToolTipText
                    });
                }
            }

            if (compare.DropDownItems.Count == 0)
            {
                compare.DropDownItems.Add(new ToolStripMenuItem("No other tab has statistics to compare with") { Enabled = false });
            }
            return compare;
        }

        /// <summary>Opens the runs' statistics compared, on a tab of their own.</summary>
        public void CompareStatistics(IEnumerable<StatisticsRun> runs)
        {
            var unique = StatisticsMessages.UniqueLabels(runs);
            const string title = "Statistics Comparison";
            var control = new StatisticsCompareControl(unique, title) { Dock = DockStyle.Fill };
            AddTab(control, title, string.Join(" vs ", unique.Select(r => r.Label)));
        }

        /// <summary>The plan viewers open in this window, in tab order.</summary>
        private IReadOnlyList<QueryPlanViewerControl> PlanViewers =>
            _documents.TabPages.Cast<TabPage>()
                .Select(p => p.Controls.Count > 0 ? p.Controls[0] as QueryPlanViewerControl : null)
                .Where(viewer => viewer is not null)
                .ToList();

        /// <summary>The plan viewers open in the window <paramref name="from"/> is on, for offering something to compare with.</summary>
        internal static IReadOnlyList<QueryPlanViewerControl> PlanViewersBeside(Control from) =>
            from?.FindForm() is ViewerForm window ? window.PlanViewers : [];

        /// <summary>
        /// Every statement of every plan open in the window, as a side a comparison can take.  A plan
        /// of several statements offers all of them together first - for a rewrite whose statements
        /// no longer pair up - then each one that has a plan, in batch order.
        /// </summary>
        private IReadOnlyList<PlanCompareSide> ComparableSides() =>
            PlanViewers
                .SelectMany(viewer =>
                {
                    var statements = viewer.Plan.StatementsWithPlans.ToList();
                    if (statements.Count == 0) statements = viewer.Plan.Statements.ToList();
                    var sides = statements.Select(statement => new PlanCompareSide(viewer.Title, viewer.Plan, statement));
                    return statements.Count > 1 ? sides.Prepend(new PlanCompareSide(viewer.Title, viewer.Plan)) : sides;
                })
                .ToList();

        /// <summary>All of the plan's statements where it has several with plans, otherwise the one shown.</summary>
        private static PlanCompareSide WholePlanSide(QueryPlanViewerControl viewer) =>
            viewer.Plan.StatementsWithPlans.Skip(1).Any()
                ? new PlanCompareSide(viewer.Title, viewer.Plan)
                : new PlanCompareSide(viewer.Title, viewer.Plan, viewer.CurrentStatement);

        /// <summary>
        /// Compare <paramref name="before"/> with <paramref name="after"/>, on a tab of their window:
        /// each plan's statements as a whole, or with <paramref name="afterStatement"/>, the statement
        /// shown in <paramref name="before"/> with that one.  Either side can then be changed to any
        /// statement of any plan open in the window.
        /// </summary>
        internal static void OpenPlanComparison(QueryPlanViewerControl before, QueryPlanViewerControl after, PlanStatement afterStatement = null)
        {
            if (before?.FindForm() is not ViewerForm window || after is null) return;

            // Two plans are compared whole - a rewritten procedure's statements rarely pair up - and a
            // statement asked for is compared with the one shown.
            var beforeSide = afterStatement is null ? WholePlanSide(before) : new PlanCompareSide(before.Title, before.Plan, before.CurrentStatement);
            var afterSide = afterStatement is null ? WholePlanSide(after) : new PlanCompareSide(after.Title, after.Plan, afterStatement);

            var control = new QueryPlanCompareControl(beforeSide, afterSide, window.ComparableSides)
            {
                Dock = DockStyle.Fill
            };

            var page = window.AddTab(control, control.Title, control.TabToolTip);
            control.TitleChanged += (_, _) =>
            {
                page.Text = control.Title;
                page.ToolTipText = control.TabToolTip;
                if (window._documents.SelectedTab == page) window.ShowTitle();
            };
        }

        /// <summary>
        /// Shows a plan on a tab of the window <paramref name="from"/> is on - one statement of the
        /// plan it shows, opened on its own.  A plan already open there is brought to the front rather
        /// than opened a second time.
        /// </summary>
        internal static void OpenQueryPlanBeside(Control from, ExecutionPlan plan, string sourceXml, string fileName, IViewerHost host)
        {
            if (from?.FindForm() is not ViewerForm window)
            {
                OpenQueryPlan(plan, sourceXml, fileName, host);
                return;
            }

            window.AddQueryPlanTab(plan, sourceXml, fileName, host);
        }

        /// <summary>
        /// Opens a plan file on a tab of the window <paramref name="from"/> is on - or finds it, if it's open already - and
        /// returns its viewer.  Null when the file couldn't be opened, or is the plan <paramref name="from"/> already
        /// shows, either of which has been reported.
        /// </summary>
        internal static QueryPlanViewerControl OpenPlanFileBeside(QueryPlanViewerControl from, string path)
        {
            if (from?.FindForm() is not ViewerForm window) return null;

            string sourceXml;
            ExecutionPlan plan;
            try
            {
                // SSMS saves plans as UTF-16 and other tools as UTF-8 - see ViewerLauncher.ShowQueryPlanFile.
                using (var reader = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    sourceXml = reader.ReadToEnd();
                }

                plan = PlanParser.Parse(sourceXml);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error opening query plan", text: $"{path} could not be opened as a query plan.");
                return null;
            }

            // Opening it would only find the tab it was chosen from - say so, rather than doing nothing.
            if (string.Equals(sourceXml, from.SourceXml, StringComparison.Ordinal))
            {
                MessageBox.Show(window,
                    "That file is the plan already open here." +
                    (from.Plan.StatementsWithPlans.Skip(1).Any() ? " To compare two of its statements, choose With Another Statement in This Plan." : string.Empty),
                    "Compare With Query Plan", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }

            window.AddQueryPlanTab(plan, sourceXml, Path.GetFileName(path), ViewerLauncher.DefaultHost);

            return window._documents.SelectedTab?.Controls.Count > 0 ? window._documents.SelectedTab.Controls[0] as QueryPlanViewerControl : null;
        }

        private void AddDeadlockTab(IReadOnlyList<DeadlockGraph> graphs, string sourceXml, string fileName, IViewerHost host)
        {
            // Only fold into an existing tab when there is a real key to match on: two graphs opened without a
            // source (null/blank) are not the same graph, and must not collapse into one.
            var open = string.IsNullOrWhiteSpace(sourceXml)
                ? null
                : _documents.TabPages.Cast<TabPage>()
                    .FirstOrDefault(p => p.Controls.Count > 0 && p.Controls[0] is DeadlockViewerControl viewer &&
                                         string.Equals(viewer.SourceXml, sourceXml, StringComparison.Ordinal));

            if (open is not null)
            {
                _documents.SelectedTab = open;
                return;
            }

            var control = new DeadlockViewerControl(graphs, sourceXml, fileName, host) { Dock = DockStyle.Fill };
            AddTab(control, control.Title, control.TabToolTip);
        }

        /// <summary>Adds a viewer on a tab of its own, replacing the placeholder tab if that's all there was.</summary>
        private TabPage AddTab(Control viewer, string title, string tooltip)
        {
            RemoveStartTab();

            var page = new TabPage(title) { ToolTipText = tooltip };
            page.Controls.Add(viewer);

            _documents.TabPages.Add(page);
            _documents.SelectedTab = page;
            ShowTitle();
            return page;
        }

        /// <summary>The placeholder tab shown when the window is opened with nothing to open - click or drag a file.
        /// Has its own Settings, same as a real tab's, since it's otherwise the only way to reach one before a file
        /// is open.</summary>
        private void AddStartTab()
        {
            var message = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 11F),
                Text = "Open a query plan (.sqlplan), deadlock graph (.xdl), grid file or Excel workbook (.xlsx)\n\n" +
                       "Click here to browse, or drag a file onto this window."
            };
            message.Click += (_, _) =>
            {
                var files = ViewerApp.PromptForFiles(this);
                if (files.Count > 0) ViewerApp.OpenFiles(files);
            };

            var toolbar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            var settings = new ToolStripDropDownButton("Settings", Resources.SettingsOutline_16x)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = "Settings"
            };
            ViewerApp.AddFileAssociationMenuItems(settings);
            ViewerApp.AddSettingsMenuItems(settings.DropDownItems);
            toolbar.Items.Add(settings);

            var content = new Panel { Dock = DockStyle.Fill };
            content.Controls.Add(message);
            content.Controls.Add(toolbar);

            _startTab = new TabPage("Start");
            _startTab.Controls.Add(content);

            _documents.TabPages.Add(_startTab);
            _documents.SelectedTab = _startTab;
            ShowTitle();

            // Built after the form's own ApplyTheme() already ran in the constructor, so it's missed unless
            // themed here - the bug that left the placeholder's text unreadable in dark mode.
            content.ApplyTheme();
        }

        private void RemoveStartTab()
        {
            if (_startTab is null) return;

            _documents.TabPages.Remove(_startTab);
            _startTab.Dispose();
            _startTab = null;
        }

        private void CloseTab(TabPage page)
        {
            _documents.TabPages.Remove(page);
            page.Dispose();
            if (ReferenceEquals(_startTab, page)) _startTab = null;

            if (_documents.TabCount == 0) Close();
            else ShowTitle();
        }

        /// <summary>
        /// The window is named, and iconed, for the tab in front, so it can be told apart on the taskbar.
        /// </summary>
        private void ShowTitle()
        {
            var content = _documents.SelectedTab?.Controls.Count > 0 ? _documents.SelectedTab.Controls[0] : null;

            Icon = content switch
            {
                DeadlockViewerControl => Resources.DeadlockIcon,
                QueryPlanCompareControl => Resources.PlanCompareIcon,
                GridViewerControl or DataSetViewerControl or QueryResultsViewerControl or StatisticsCompareControl => Resources.GridIcon,
                _ => Resources.PlanViewerIcon
            };
            Text = content switch
            {
                QueryPlanViewerControl => "Query Plan - " + _documents.SelectedTab.Text,
                QueryPlanCompareControl => "Plan Comparison - " + _documents.SelectedTab.Text,
                DeadlockViewerControl => "Deadlock - " + _documents.SelectedTab.Text,
                GridViewerControl => "Grid - " + _documents.SelectedTab.Text,
                // The Messages tab on its own: already named for it - "SQLQuery1.sql - Messages".
                QueryResultsViewerControl { Results: null } => _documents.SelectedTab.Text,
                StatisticsCompareControl compare => _documents.SelectedTab.Text + " - " + compare.Caption,
                DataSetViewerControl or QueryResultsViewerControl { Results: DataSetViewerControl } => "Data Set - " + _documents.SelectedTab.Text,
                QueryResultsViewerControl => "Grid - " + _documents.SelectedTab.Text,
                _ => ViewerApp.Identity.DisplayName
            };
        }

        /// <summary>The files in a drag that the window can open, by extension - the same ones the Open dialog offers.</summary>
        private static string[] DroppedFiles(IDataObject data) =>
            data?.GetData(DataFormats.FileDrop) is string[] files
                ? files.Where(ViewerApp.CanOpen).ToArray()
                : [];

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Close the tab in front, as in a browser or an editor.
            if (keyData is (Keys.Control | Keys.W) or (Keys.Control | Keys.F4) && _documents.SelectedTab is { } page)
            {
                CloseTab(page);
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (ReferenceEquals(_current, this)) _current = null;
            Dispose();
        }
    }
}
