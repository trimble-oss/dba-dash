using DBADash.Timeline;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.AgentJobs
{
    /// <summary>
    /// The job timeline as a control: a <see cref="TimelineView"/>, which has the rows, the zoom and the drawing, with the mouse and
    /// keyboard passed to it, and a right click menu.
    /// </summary>
    [DesignerCategory("")]
    internal sealed class JobTimelineChart : UserControl
    {
        private readonly SKControl _canvas;
        private readonly TimelineView _view = new(() => DateTime.UtcNow.ToAppTimeZone());

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetFocus();

        public JobTimelineChart()
        {
            _canvas = new SKControl { Dock = DockStyle.Fill, TabStop = true };
            _canvas.PaintSurface += (_, e) =>
            {
                _view.Theme = Theme;
                _view.IsFocused = _canvas.Focused;
                _view.Draw(e.Surface.Canvas, e.Info.Width, e.Info.Height);
            };
            _canvas.MouseDown += (_, e) =>
            {
                _canvas.Focus();
                _view.PointerDown(Pointer(e));
            };
            _canvas.MouseMove += (_, e) => Input(() => _view.PointerMove(Pointer(e)));
            _canvas.MouseUp += (_, e) => Input(() => _view.PointerUp(Pointer(e)));
            _canvas.MouseLeave += (_, _) => _view.PointerLeave();
            _canvas.MouseWheel += (_, e) => Input(() => _view.Wheel(Pointer(e), e.Delta / 120.0));
            _canvas.MouseDoubleClick += (_, e) => _view.DoubleClick(Pointer(e));
            _canvas.KeyDown += Canvas_KeyDown;
            _canvas.PreviewKeyDown += (_, e) => e.IsInputKey = e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Enter or Keys.Space or Keys.Apps;
            _canvas.Resize += (_, _) => ResizeView();
            // Focus on enter so the wheel and keyboard work without clicking first - but only while this window is the
            // active one, so a window opened from here isn't pulled behind it when the pointer crosses the chart.
            // Not while the user is typing somewhere else in the window, such as the job filter.
            _canvas.MouseEnter += (_, _) =>
            {
                if (ReferenceEquals(Form.ActiveForm, FindForm()) && FromHandle(GetFocus()) is not (TextBoxBase or ComboBox)) _canvas.Focus();
            };
            Controls.Add(_canvas);
            _view.Invalidated += (_, _) => _canvas.Invalidate();
            _view.MenuRequested += (_, p) => ShowContextMenu(p);
            ResizeView();
        }

        private static TimelineTheme Theme
        {
            get
            {
                var theme = DBADashUser.SelectedTheme;
                return new TimelineTheme(DBADashUser.IsDarkTheme, theme.TimelineChartBackColor, theme.TimelineLabelColor, theme.TimelineGridColor, theme.TimelineToolTipBackColor, theme.TimelineToolTipForeColor);
            }
        }

        private void ResizeView() => _view.Resize(_canvas.Width, _canvas.Height, DeviceDpi / 96f);

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ResizeView();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ResizeView(); // The DPI is known now
        }

        private static TimelinePointer Pointer(MouseEventArgs e) => new(e.X, e.Y,
            e.Button switch { MouseButtons.Left => TimelineButton.Left, MouseButtons.Right => TimelineButton.Right, _ => TimelineButton.None },
            (ModifierKeys & Keys.Shift) != 0, (ModifierKeys & Keys.Control) != 0);

        private void Input(Action action)
        {
            action();
            _canvas.Cursor = _view.Cursor switch
            {
                TimelineCursor.Hand => Cursors.Hand,
                TimelineCursor.Range => Cursors.IBeam,
                TimelineCursor.Move => Cursors.SizeAll,
                TimelineCursor.Shift => Cursors.SizeWE,
                TimelineCursor.Splitter => Cursors.VSplit,
                _ => Cursors.Default
            };
        }

        private void Canvas_KeyDown(object sender, KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Apps:
                case Keys.F10 when e.Shift:
                    ShowContextMenu(_view.MenuPlace, _view.SelectedBar, _view.FocusRow);
                    e.Handled = true;
                    return;

                case Keys.C when e.Control && _view.SelectedBar != null:
                    Clipboard.SetText(_view.BarDetailsText(_view.SelectedBar));
                    e.Handled = true;
                    return;
            }
            TimelineKey? key = e.KeyCode switch
            {
                Keys.Oemplus or Keys.Add => TimelineKey.ZoomIn,
                Keys.OemMinus or Keys.Subtract => TimelineKey.ZoomOut,
                Keys.Home or Keys.D0 or Keys.NumPad0 => TimelineKey.ResetZoom,
                Keys.Left => e.Control ? TimelineKey.PreviousBar : TimelineKey.Left,
                Keys.Right => e.Control ? TimelineKey.NextBar : TimelineKey.Right,
                Keys.Up => TimelineKey.Up,
                Keys.Down => TimelineKey.Down,
                Keys.PageUp => TimelineKey.PageUp,
                Keys.PageDown => TimelineKey.PageDown,
                Keys.Space => TimelineKey.Space,
                Keys.Enter => TimelineKey.Enter,
                Keys.Escape => TimelineKey.Escape,
                _ => null
            };
            if (key.HasValue && _view.Press(key.Value)) e.Handled = true;
        }

        #region The view's members

        /// <inheritdoc cref="TimelineView.BarActivated"/>
        public event EventHandler<TimelineBar> BarActivated
        {
            add => _view.BarActivated += value;
            remove => _view.BarActivated -= value;
        }

        /// <summary>Raised when "Open job" is picked from the menu.  The item is only offered when something handles this.</summary>
        public event EventHandler<TimelineBar> JobActivated;

        /// <inheritdoc cref="TimelineView.SelectedBarChanged"/>
        public event EventHandler<TimelineBar> SelectedBarChanged
        {
            add => _view.SelectedBarChanged += value;
            remove => _view.SelectedBarChanged -= value;
        }

        /// <inheritdoc cref="TimelineView.ChildrenRequested"/>
        public event EventHandler<TimelineRowModel> ChildrenRequested
        {
            add => _view.ChildrenRequested += value;
            remove => _view.ChildrenRequested -= value;
        }

        /// <inheritdoc cref="TimelineView.ViewChanged"/>
        public event EventHandler ViewChanged
        {
            add => _view.ViewChanged += value;
            remove => _view.ViewChanged -= value;
        }

        /// <inheritdoc cref="TimelineView.RowShifted"/>
        public event EventHandler<RowShift> RowShifted
        {
            add => _view.RowShifted += value;
            remove => _view.RowShifted -= value;
        }

        /// <inheritdoc cref="TimelineView.BarActivatedText"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string BarActivatedText { get => _view.BarActivatedText; set => _view.BarActivatedText = value; }

        /// <inheritdoc cref="TimelineView.ActivateHint"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ActivateHint { get => _view.ActivateHint; set => _view.ActivateHint = value; }

        /// <inheritdoc cref="TimelineView.Title"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Title { get => _view.Title; set => _view.Title = value; }

        /// <inheritdoc cref="TimelineView.EmptyText"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string EmptyText { get => _view.EmptyText; set => _view.EmptyText = value; }

        /// <inheritdoc cref="TimelineView.Filter"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Filter { get => _view.Filter; set => _view.Filter = value; }

        /// <inheritdoc cref="TimelineView.Sort"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public TimelineSort Sort { get => _view.Sort; set => _view.Sort = value; }

        /// <inheritdoc cref="TimelineView.LegendEntries"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public IReadOnlyList<LegendEntry> LegendEntries { get => _view.LegendEntries; set => _view.LegendEntries = value; }

        /// <inheritdoc cref="TimelineView.BusyPeriods"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public IReadOnlyList<(DateTime Start, DateTime End)> BusyPeriods { get => _view.BusyPeriods; set => _view.BusyPeriods = value; }

        /// <inheritdoc cref="TimelineView.ShowBusyPeriods"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowBusyPeriods { get => _view.ShowBusyPeriods; set => _view.ShowBusyPeriods = value; }

        /// <inheritdoc cref="TimelineView.ShowConcurrency"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowConcurrency { get => _view.ShowConcurrency; set => _view.ShowConcurrency = value; }

        /// <inheritdoc cref="TimelineView.ShowCpu"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowCpu { get => _view.ShowCpu; set => _view.ShowCpu = value; }

        /// <inheritdoc cref="TimelineView.Banner"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Banner { get => _view.Banner; set => _view.Banner = value; }

        /// <inheritdoc cref="TimelineView.ShowNowLine"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowNowLine { get => _view.ShowNowLine; set => _view.ShowNowLine = value; }

        /// <inheritdoc cref="TimelineView.BarDetailsProvider"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<TimelineBar, IEnumerable<(string, string)>> BarDetailsProvider { get => _view.BarDetailsProvider; set => _view.BarDetailsProvider = value; }

        /// <inheritdoc cref="TimelineView.RowShiftSnap"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public TimeSpan? RowShiftSnap { get => _view.RowShiftSnap; set => _view.RowShiftSnap = value; }

        /// <inheritdoc cref="TimelineView.RowShiftOffset"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<TimelineBar, TimeSpan> RowShiftOffset { get => _view.RowShiftOffset; set => _view.RowShiftOffset = value; }

        /// <inheritdoc cref="TimelineView.ShiftsWith"/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<TimelineBar, TimelineBar, bool> ShiftsWith { get => _view.ShiftsWith; set => _view.ShiftsWith = value; }

        public TimelineBar SelectedBar => _view.SelectedBar;
        public DateTime ViewFrom => _view.ViewFrom;
        public DateTime ViewTo => _view.ViewTo;
        public DateTime PeriodFrom => _view.PeriodFrom;
        public DateTime PeriodTo => _view.PeriodTo;
        public float ChartPixelWidth => _view.TimeAxisWidth;
        public float TimeAxisWidth => _view.TimeAxisWidth;

        /// <inheritdoc cref="TimelineView.SelectBar"/>
        public void SelectBar(Func<TimelineBar, bool> match) => _view.SelectBar(match);

        /// <inheritdoc cref="TimelineView.SetData"/>
        public void SetData(JobTimelineModel model, DateTime periodFrom, DateTime periodTo, bool resetView = false) => _view.SetData(model, periodFrom, periodTo, resetView);

        /// <inheritdoc cref="TimelineView.SetChildren"/>
        public void SetChildren(TimelineRowModel row, JobTimelineModel children) => _view.SetChildren(row, children);

        public void SetChildrenError(TimelineRowModel row, string message) => _view.SetChildrenError(row, message);

        /// <inheritdoc cref="TimelineView.SetConcurrency"/>
        public void SetConcurrency(DateTime[] edges, int[] peaks) => _view.SetConcurrency(edges, peaks);

        /// <inheritdoc cref="TimelineView.SetCpu"/>
        public void SetCpu(IEnumerable<TimelineView.CpuSample> samples) => _view.SetCpu(samples);

        public void ResetZoom() => _view.ResetZoom();

        #endregion The view's members

        private ContextMenuStrip _contextMenu;

        private void ShowContextMenu(Point p) => ShowContextMenu(p, _view.BarAt(p), _view.RowAt(p.Y));

        private void ShowContextMenu(Point p, TimelineBar bar, TimelineRowModel row)
        {
            if (bar != null) _view.SetSelectedBar(bar);

            _contextMenu?.Dispose();
            _contextMenu = new ContextMenuStrip();
            if (bar is { IsSummary: true })
            {
                if (bar.Row.Collapsed)
                {
                    _contextMenu.Items.Add(new ToolStripMenuItem("Show jobs", null, (_, _) => _view.ToggleCollapsed(bar.Row)) { Font = new Font(_contextMenu.Font, FontStyle.Bold) });
                }
                _contextMenu.Items.Add("Zoom to span", null, (_, _) => _view.ZoomToBar(bar));
                _contextMenu.Items.Add("Copy details", null, (_, _) => Clipboard.SetText(_view.BarDetailsText(bar)));
                _contextMenu.Items.Add(new ToolStripSeparator());
            }
            else if (bar != null)
            {
                if (_view.CanActivate)
                {
                    _contextMenu.Items.Add(new ToolStripMenuItem(BarActivatedText, null, (_, _) => _view.Activate(bar))
                    {
                        Enabled = bar.IsSingleExecution,
                        Font = new Font(_contextMenu.Font, FontStyle.Bold),
                        ToolTipText = bar.IsSingleExecution ? null : "This bar combines several executions.  Zoom in to see each one (or set the date grouping to None)."
                    });
                }
                if (JobActivated != null)
                {
                    _contextMenu.Items.Add(new ToolStripMenuItem("Open job", null, (_, _) => JobActivated?.Invoke(this, bar)) { Enabled = bar.JobId != Guid.Empty });
                }
                _contextMenu.Items.Add("Zoom to execution", null, (_, _) => _view.ZoomToBar(bar));
                _contextMenu.Items.Add("Copy details", null, (_, _) => Clipboard.SetText(_view.BarDetailsText(bar)));
                _contextMenu.Items.Add(new ToolStripSeparator());
            }
            else if (row != null && row.JobId != Guid.Empty && JobActivated != null)
            {
                var first = row.AllBars.FirstOrDefault();
                if (first != null) _contextMenu.Items.Add(new ToolStripMenuItem("Open job", null, (_, _) => JobActivated?.Invoke(this, first)) { Font = new Font(_contextMenu.Font, FontStyle.Bold) });
                _contextMenu.Items.Add(new ToolStripSeparator());
            }
            if (row is { IsGroup: true }) _contextMenu.Items.Add(row.Collapsed ? "Expand" : "Collapse", null, (_, _) => _view.ToggleCollapsed(row));
            if (_view.HasGroups)
            {
                _contextMenu.Items.Add("Expand all", null, (_, _) => _view.SetAllCollapsed(false));
                _contextMenu.Items.Add("Collapse all", null, (_, _) => _view.SetAllCollapsed(true));
                _contextMenu.Items.Add(new ToolStripSeparator());
            }
            _contextMenu.Items.Add("Reset zoom", null, (_, _) => ResetZoom()).Enabled = _view.IsZoomed;
            // The legend's status filter, for keyboard users - the legend itself is only clickable
            var statuses = new ToolStripMenuItem("Show statuses");
            foreach (var (status, shown) in _view.Statuses)
            {
                statuses.DropDownItems.Add(new ToolStripMenuItem(TimelineBar.StatusText(status), null, (_, _) => _view.ToggleStatus(status)) { Checked = shown });
            }
            if (_view.Statuses.Any(s => !s.Shown))
            {
                statuses.DropDownItems.Add(new ToolStripSeparator());
                statuses.DropDownItems.Add("Show all", null, (_, _) => _view.ShowAllStatuses());
            }
            if (statuses.HasDropDownItems) _contextMenu.Items.Add(statuses);
            _contextMenu.Items.Add("Copy image", null, (_, _) => CopyImage());
            _canvas.Invalidate();
            _contextMenu.Show(_canvas, p);
        }

        /// <summary>Render every row (not just those scrolled into view) at the current zoom and copy it as an image.</summary>
        public void CopyImage()
        {
            using var image = _view.DrawAll();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream(data.ToArray());
            using var bmp = new Bitmap(ms);
            Clipboard.SetImage(bmp);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _contextMenu?.Dispose();
                _view.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
