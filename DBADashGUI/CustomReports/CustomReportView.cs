using DBADash;
using DBADash.Messaging;
using DBADashGUI.Charts;
using DBADashGUI.CommunityTools;
using DBADashGUI.Interface;
using DBADashGUI.Messaging;
using DBADashGUI.Performance;
using DBADashGUI.SchemaCompare;
using DBADashGUI.Theme;
using LiveChartsCore.SkiaSharpView.WinForms;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DataTable = System.Data.DataTable;

namespace DBADashGUI.CustomReports
{
    public partial class CustomReportView : UserControl, ISetContext, IRefreshData, ISetStatus, INavigation, IChartLegendScope
    {
        public event EventHandler ReportNameChanged;

        protected DataSet reportDS;

        /// <summary>A result set of the report as it was loaded: all of the rows, with dates in the app's time zone.  Null if it isn't in the results.</summary>
        internal DataTable GetResultSet(int index) => reportDS != null && index >= 0 && index < reportDS.Tables.Count ? reportDS.Tables[index] : null;

        private bool suppressCboResultsIndexChanged;
        public ToolStripStatusLabel StatusLabel => lblDescription;
        protected DBADashContext context;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public CustomReport Report { get; set; }

        protected List<CustomSqlParameter> customParams = new();

        /// <summary>
        /// A report's results with the informational messages the procedure raised alongside them - see
        /// <see cref="CustomReport.ShowInfoMessages"/>.  Carried with the results rather than in a field, so the
        /// messages stay with the run that raised them when a newer one supersedes it.  A property rather than one of
        /// the data set's ExtendedProperties, which GetXmlSchema writes into the schema <see cref="ShowTable"/>
        /// compares: a note that changed between refreshes would rebuild the grids and lose their filters and sorting.
        /// </summary>
        private sealed class ReportDataSet : DataSet
        {
            [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
            public string InfoMessages { get; set; }

            /// <summary>The cards for the results, taken out of the result sets - see <see cref="CustomReport.ShowInsights"/></summary>
            [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
            public List<Insight> Insights { get; set; }
        }

        #region Insights

        internal const string InsightSeverityColumn = "InsightSeverity";
        internal const string InsightColumn = "Insight";

        /// <summary>The cards above the results - see <see cref="CustomReport.ShowInsights"/></summary>
        private readonly InsightsPanel insightsPanel = new() { Visible = false, AutoScroll = true };

        /// <summary>
        /// Above the charts and grids, which fill the rest.  Added after them, so it docks first.  Its height is capped so the
        /// results always get most of the space - the cards scroll if there are more.
        /// </summary>
        private void AddInsightsPanel()
        {
            splitResultsAndParams.Panel1.Controls.Add(insightsPanel);
            splitResultsAndParams.Panel1.SizeChanged += (_, _) => LimitInsightsHeight();
            insightsPanel.SizeChanged += (_, _) => UpdateMinimumChartHeight();
            insightsPanel.VisibleChanged += (_, _) => UpdateMinimumChartHeight();
            tsInsights.Click += (_, _) => ToggleInsightsCollapsed();
            // The charts follow the shared setting themselves, so there's nothing more to do here when it changes
            tsBaseline = PerformanceBaselineCache.CreateBaselineButton(() => context?.InstanceID ?? 0, () => { });
            // The charts follow a change of baseline source too, but the insights are this view's.  Before the charts, as they were created after
            // this, so the insights' detailed read is under way when they ask for theirs
            insightsRefresh = new RefreshWhenShown(this, LoadProviderInsights);
            BaselineSources.OnChanged(tsBaseline, instanceId =>
            {
                if (!IsDisposed && Report?.ShowBaselineToggle == true && context?.InstanceID == instanceId) insightsRefresh.Request();
            });
            tsBaseline.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
            tsBaseline.Margin = new Padding(8, 1, 0, 2);
            tsBaseline.Visible = false;
            toolStrip1.Items.Add(tsBaseline);
            toolStrip1.Items.Add(tsInsights);
            LimitInsightsHeight();
        }

        /// <summary>The cards' height is capped so the results get most of the space - the cards scroll if there are more</summary>
        private void LimitInsightsHeight() =>
            insightsPanel.MaximumSize = new Size(0, Math.Max(LogicalToDeviceUnits(100), splitResultsAndParams.Panel1.ClientSize.Height * 2 / 5));

        /// <summary>
        /// Shows and hides the cards, with how many there are of each severity - so hidden cards take no space, and a critical one is still
        /// seen.  Checked while the cards are shown
        /// </summary>
        private readonly ToolStripButton tsInsights = new()
        {
            Visible = false,
            // The Running Queries tab's Insights button has the same icon
            Image = Properties.Resources.Lightbulb_16x,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            Margin = new Padding(8, 1, 0, 2)
        };

        /// <summary>Baseline lines on or off for all the report's charts - see <see cref="CustomReport.ShowBaselineToggle"/></summary>
        private BaselineButton tsBaseline;

        /// <summary>For a baseline that now comes from somewhere else</summary>
        private RefreshWhenShown insightsRefresh;

        /// <summary>The insights shown, kept so Show can put the cards back without running anything</summary>
        private List<Insight> currentInsights;

        /// <summary>"Insights: 1 critical, 3 warnings, 2 notes" - every card counts, so the numbers match what's shown</summary>
        private void SetInsightsButton(List<Insight> insights, bool collapsed)
        {
            var critical = insights.Count(i => i.Severity == InsightSeverity.Critical);
            var warning = insights.Count(i => i.Severity == InsightSeverity.Warning);
            var info = insights.Count(i => i.Severity == InsightSeverity.Info);
            var parts = new List<string>();
            if (critical > 0) parts.Add($"{critical} critical");
            if (warning > 0) parts.Add(warning == 1 ? "1 warning" : $"{warning} warnings");
            if (info > 0) parts.Add(info == 1 ? "1 note" : $"{info} notes");
            tsInsights.Text = "Insights: " + string.Join(", ", parts);
            tsInsights.Checked = !collapsed;
            tsInsights.ToolTipText = (collapsed ? "Show" : "Hide") + " the insight cards.  Remembered for this report.";
            // The worst severity's colour, so a critical insight stands out while the cards are hidden
            tsInsights.ForeColor = critical > 0 ? DashColors.Fail : warning > 0 ? DashColors.Warning : toolStrip1.ForeColor;
            tsInsights.Font = critical > 0 || warning > 0 ? insightsBoldFont ??= new Font(toolStrip1.Font, FontStyle.Bold) : toolStrip1.Font;
        }

        private Font insightsBoldFont;

        /// <summary>A card for each insight, or none.  Only the toolbar button when the user has hidden this report's cards</summary>
        private void ShowInsights(List<Insight> insights)
        {
            currentInsights = insights;
            if (insights is not { Count: > 0 })
            {
                tsInsights.Visible = false;
                insightsPanel.Visible = false;
                insightsPanel.ClearInsights();
                return;
            }
            var collapsed = IsInsightsCollapsed();
            SetInsightsButton(insights, collapsed);
            tsInsights.Visible = true;
            if (collapsed)
            {
                insightsPanel.Visible = false;
                insightsPanel.ClearInsights();
            }
            else
            {
                insightsPanel.SetInsights(insights);
                insightsPanel.Visible = true;
            }
        }

        private void ToggleInsightsCollapsed()
        {
            SetInsightsCollapsed(!IsInsightsCollapsed());
            ShowInsights(currentInsights);
        }

        private const char CollapsedInsightsSeparator = '\n';

        /// <summary>Reports whose cards the user has hidden - by report name, so it's remembered for the report wherever it's opened</summary>
        private static HashSet<string> CollapsedInsightsReports() =>
            (Properties.Settings.Default.CollapsedInsightsReports ?? string.Empty)
            .Split(CollapsedInsightsSeparator, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        private string InsightsReportKey => Report?.ReportName ?? string.Empty;

        private bool IsInsightsCollapsed() => CollapsedInsightsReports().Contains(InsightsReportKey);

        private void SetInsightsCollapsed(bool collapsed)
        {
            var reports = CollapsedInsightsReports();
            if (collapsed) reports.Add(InsightsReportKey);
            else reports.Remove(InsightsReportKey);
            Properties.Settings.Default.CollapsedInsightsReports = string.Join(CollapsedInsightsSeparator, reports.OrderBy(r => r, StringComparer.OrdinalIgnoreCase));
            Properties.Settings.Default.Save();
        }

        /// <summary>
        /// Charts are kept at least this tall (at 96 DPI).  When the cards and the charts don't fit at that height, the area above the parameters
        /// scrolls - the cards scroll away with it - rather than squashing the charts.
        /// </summary>
        internal const int MinimumChartHeight = 200;

        /// <summary>
        /// Let the results scroll when the charts would be shorter than <see cref="MinimumChartHeight"/> a row.  Only when the charts are all
        /// that's shown: a report with grids as well has its own splitter to share the space.
        /// </summary>
        private void UpdateMinimumChartHeight()
        {
            var panel = splitResultsAndParams.Panel1;
            var rows = ShownChartRows();
            if (Report == null || rows == 0 || IsChartPanelCollapsed() || !IsTablePanelCollapsed())
            {
                panel.AutoScrollMinSize = Size.Empty;
                panel.AutoScroll = false;
                return;
            }
            var above = insightsPanel.Visible ? insightsPanel.Height : 0;
            // Setting a minimum size turns AutoScroll on.  The docked charts fill the scrolled area, so they're laid out at its height
            panel.AutoScrollMinSize = new Size(0, above + rows * LogicalToDeviceUnits(MinimumChartHeight));
        }

        /// <summary>Rows of the chart layout with something in - not the ones a maximized chart has shrunk to nothing</summary>
        private int ShownChartRows()
        {
            if (chartLayout.Parent == null || chartLayout.Controls.Count == 0) return 0;
            return chartLayout.RowStyles.Cast<RowStyle>().Count(r => !(r.SizeType == SizeType.Absolute && r.Height <= 0));
        }

        /// <summary>
        /// Take the result sets with just <see cref="InsightSeverityColumn"/> and <see cref="InsightColumn"/> out of
        /// <paramref name="ds"/>, as an insight for each row.  Taken out wherever they come, so the other result sets have
        /// the same index in the data set as in the procedure's results only when they're last.
        /// </summary>
        private static List<Insight> TakeInsights(DataSet ds)
        {
            var insights = new List<Insight>();
            foreach (var table in ds.Tables.Cast<DataTable>().Where(IsInsights).ToList())
            {
                insights.AddRange(table.Rows.Cast<DataRow>()
                    .Where(row => row[InsightColumn] is string { Length: > 0 })
                    .Select(row => new Insight(
                        Enum.TryParse<InsightSeverity>(row[InsightSeverityColumn] as string, true, out var severity) ? severity : InsightSeverity.Info,
                        (string)row[InsightColumn])));
                ds.Tables.Remove(table);
            }
            return insights;
        }

        private static bool IsInsights(DataTable table) =>
            table.Columns.Count == 2 && table.Columns.Contains(InsightSeverityColumn) && table.Columns.Contains(InsightColumn);

        /// <summary>The run of <see cref="InsightsReport.InsightsProvider"/> in progress - cancelled when another starts</summary>
        private CancellationTokenSource insightsCts;

        /// <summary>The dates the report was last refreshed for, so cards loaded again on their own match the charts</summary>
        private (DateTime FromUtc, DateTime ToUtc) insightsRange;

        /// <summary>
        /// Run the report's <see cref="InsightsReport.InsightsProvider"/>, if it has one, and show its cards when they're ready.  Started with the
        /// refresh, on the UI thread, so whatever the provider starts before its first await - the Performance tab's detailed read - is under
        /// way before the charts ask for the same figures.  Its queries run in the background, so the charts never wait for it.  A newer run (a
        /// refresh, or another instance) supersedes it.
        /// </summary>
        private async void LoadProviderInsights()
        {
            insightsRefresh?.Refreshed();
            var old = Interlocked.Exchange(ref insightsCts, null);
            try { old?.Cancel(); }
            catch (ObjectDisposedException) { }
            var provider = (Report as InsightsReport)?.InsightsProvider;
            var ctx = context;
            if (provider == null || ctx == null) return;
            // Not the last instance's cards while this one's load
            ShowInsights(null);

            using var cts = new CancellationTokenSource();
            insightsCts = cts;
            List<Insight> insights;
            try
            {
                insights = await provider(ctx, insightsRange, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                insights = new List<Insight> { new(InsightSeverity.Warning, "Insights couldn't be loaded: " + ex.Message) };
            }
            finally
            {
                // Before the CTS is disposed, so a newer run doesn't cancel a disposed one
                Interlocked.CompareExchange(ref insightsCts, null, cts);
            }
            if (cts.IsCancellationRequested || IsDisposed) return;
            ShowInsights(insights);
        }

        #endregion Insights

        /// <summary>
        /// The parameter values this report is currently showing, including whatever the pickers and the
        /// parameters dialog have been set to.  Read by drill-downs that carry the report's filters into
        /// the report they open - see <see cref="BaseDrillDownLinkColumnInfo.CarryUserParameters"/>.
        /// </summary>
        public IReadOnlyList<CustomSqlParameter> CurrentParameters => customParams;

        /// <summary>The context the view is showing, which after a drill-down or a report switch is not the one its host passed in.</summary>
        public DBADashContext CurrentContext => context;

        /// <summary>
        /// When true, the Report property will not be overwritten by SetContext when a
        /// context contains a Report. This allows hosts to lock the initially-assigned
        /// Report (for example, the Performance report) so subsequent SetContext calls
        /// don't replace it.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool PreventReportOverwrite { get; set; }
        private CancellationTokenSource cancellationTokenSource;
        private Guid CurrentMessageGroup;
        public EventHandler PostGridRefresh;
        public ToolStrip ToolStrip => toolStrip1;
        public StatusStrip StatusStrip => statusStrip1;
        public DateTime RefreshDate { private set; get; }

        public TimeSpan TimeSinceRefresh => DateTime.Now.Subtract(RefreshDate);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool SuppressRefresh { get; set; }

        private bool AutoLoad => !SuppressRefresh && Report is not DirectExecutionReport;

        private const string ResultSetLabelControlName = "ResultLabel";

        private ChartLayoutHelper chartLayoutHelper = new();

        // Keep track of GridFilterChanged handlers so we can unsubscribe them when disposing/clearing
        private readonly Dictionary<DBADashDataGridView, EventHandler> gridFilterHandlers = new();

        // Caches each grid's summed row height (the only O(rowCount) part of NaturalPanelHeight) so resize events,
        // which fire frequently during a window/splitter drag, don't re-walk every row. Keyed by grid and validated
        // against the row count; cleared with the grids in CleanupGrids.
        private readonly Dictionary<DBADashDataGridView, (int RowCount, int RowsHeight)> rowsHeightCache = new();

        private bool wasTableCollapsedBeforeMaximize = false;
        private readonly Dictionary<Panel, (DockStyle Dock, int Height)> savedPanelState = new();
        private bool savedAutoScroll;

        #region Navigation stack for in-place drill-down

        /// <summary>
        /// Represents a saved navigation state for back-navigation.  <see cref="StatusFilter"/> captures the
        /// status filter selection (null when the report has no status filter) so back-navigation restores it -
        /// the checkbox state is a separate source of truth from <see cref="Params"/> and would otherwise be
        /// re-applied stale over the restored parameters by <see cref="ApplyStatusFilterParams"/>.
        /// </summary>
        private sealed record NavigationState(CustomReport Report, DBADashContext Context, List<CustomSqlParameter> Params, Dictionary<int, string> GridFilters, StatusFilterSelection StatusFilter, DateRangeSelection DateRange);

        /// <summary>The view's own date range (<see cref="UseOwnDateRange"/>) as it was - relative, or from and to</summary>
        private sealed record DateRangeSelection(TimeSpan? TimeSpan, DateTime? From, DateTime? To);

        /// <summary>
        /// Snapshot of the status filter selection for back-navigation.
        /// </summary>
        private sealed record StatusFilterSelection(bool Critical, bool Warning, bool NA, bool OK, bool Acknowledged);

        private readonly Stack<NavigationState> navigationStack = new();
        private ToolStripButton tsBack;

        /// <summary>
        /// Programmatic grid filters applied by drill-down navigation, when the grids are first built.  After that the
        /// grids keep whatever filter they have across refreshes, so the user can add to or clear these.
        /// Key = result set index, Value = DataView RowFilter expression.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Dictionary<int, string> DrillDownGridFilters { get; set; }

        public bool CanNavigateBack => navigationStack.Count > 0;

        public bool NavigateBack()
        {
            if (!CanNavigateBack) return false;
            var state = navigationStack.Pop();
            Report = state.Report;
            DrillDownGridFilters = state.GridFilters;
            // Restore the status filter selection before refreshing: the refresh re-applies the checkbox state into
            // the @Include* parameters, so it must reflect the saved state rather than whatever the drill-down left.
            RestoreStatusFilter(state.StatusFilter);
            // And the date range: a drill-down into a time bucket shows its dates in it, and the page Back goes to reads it
            if (tsDateRange != null && state.DateRange != null)
            {
                if (state.DateRange.TimeSpan is { } span)
                {
                    tsDateRange.SetTimeSpan(span);
                }
                else if (state.DateRange.From is { } from && state.DateRange.To is { } to)
                {
                    tsDateRange.SetDateRange(from, to);
                }
            }
            if (state.Context == context)
            {
                // Context reference unchanged (e.g., switching between summary/detail on same tree node).
                // Restore params and refresh directly since SetContext would short-circuit.
                customParams = state.Params;
                ShowDrillDownDatesInDateRange();
                // Clear the drilled-down view's grids so their filters aren't kept: the view Back goes to starts
                // from its own drill-down filters, as it would through SetContext.
                ClearResults();
                RefreshData();
            }
            else
            {
                _ = SetContext(state.Context, state.Params);
            }
            UpdateBackButtonVisibility();
            // SetContext updates the switch itself, but the same-context branch above only refreshes
            UpdateSwitchReportButton();
            return true;
        }

        /// <summary>
        /// Saves the current report, context, and parameters onto the navigation stack.
        /// Call before modifying the view in-place (e.g., drill-down or report switch).
        /// </summary>
        public void PushNavigationState()
        {
            // Copies of the parameters: choosing a date range changes the current ones, which mustn't change what Back goes to
            navigationStack.Push(new NavigationState(Report, context, CloneParameters(customParams), DrillDownGridFilters, CaptureStatusFilter(),
                tsDateRange == null ? null : new DateRangeSelection(tsDateRange.SelectedTimeSpan, tsDateRange.SelectedDateFrom, tsDateRange.SelectedDateTo)));
            UpdateBackButtonVisibility();
        }

        /// <summary>
        /// Clears the entire navigation stack (e.g., when returning to a known home state).
        /// </summary>
        public void ClearNavigationStack()
        {
            navigationStack.Clear();
            UpdateBackButtonVisibility();
        }

        private void UpdateBackButtonVisibility()
        {
            if (tsBack != null)
            {
                tsBack.Visible = navigationStack.Count > 0;
            }
        }

        private void AddBackButton()
        {
            tsBack = new ToolStripButton() { ToolTipText = "Navigate back to previous view", Visible = false, Image = Properties.Resources.arrow_back_16xLG, DisplayStyle = ToolStripItemDisplayStyle.Image };
            tsBack.Click += (_, _) => NavigateBack();
            toolStrip1.Items.Insert(0, tsBack);
        }

        private ToolStripButton tsEmail;

        private void AddEmailButton()
        {
            tsEmail = new ToolStripButton("Email this report", Properties.Resources.SendEmail_16x)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                ToolTipText = "Email this report on a schedule",
                Visible = false
            };
            tsEmail.Click += (_, _) => EmailReport();
            toolStrip1.Items.Insert(toolStrip1.Items.IndexOf(tsExcel) + 1, tsEmail);
        }

        private void EmailReport()
        {
            try
            {
                var chartsNotEmailed = ScheduledReport.GetChartsNotEmailed(Report);
                if (chartsNotEmailed.Count > 0 && MessageBox.Show(this,
                        $"Emails can't include these charts, which load their own data:\n\n{string.Join("\n", chartsNotEmailed)}\n\nSchedule the report without them?",
                        "Email this report", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                {
                    return;
                }
                var period = tsDateRange != null ? tsDateRange.DateToUtc - tsDateRange.DateFromUtc : DateRange.ToUTC - DateRange.FromUTC;
                // As it looks now, saved or not
                var view = new DBADash.Reports.ReportView
                {
                    ShowTables = !IsTablePanelCollapsed(),
                    Columns = Grids.GroupBy(g => g.ResultSetID).ToDictionary(g => g.Key, g => g.First().Columns.Cast<DataGridViewColumn>()
                        .Select(c => new DBADash.Reports.ReportColumnView(string.IsNullOrEmpty(c.DataPropertyName) ? c.Name : c.DataPropertyName, c.Visible, c.DisplayIndex)).ToList())
                };
                var config = ScheduledReport.Create(Report, context, customParams, period, !IsChartPanelCollapsed(), view);
                using var frm = new DBADashAlerts.DailyReports.DailyReportEditForm(config, Common.ConnectionString);
                if (frm.ShowDialog(this) == DialogResult.OK)
                {
                    SetStatus("Report scheduled. Change it, or send it now, from Daily Reports on the Alerts tab.", null, DashColors.Success);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error scheduling the report");
            }
        }

        private ToolStripButton tsSwitchReport;

        /// <summary>
        /// Offer the report's <see cref="CustomReport.SwitchTo"/> button.  Off for a host that filters the report on a
        /// parameter the switch target doesn't declare - the target would open unfiltered, showing far more than the
        /// host is about.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool AllowSwitchReport { get; set; } = true;

        /// <summary>Straight after Back, so the two ways of moving between reports sit together.</summary>
        private void AddSwitchReportButton()
        {
            tsSwitchReport = new ToolStripButton { Visible = false, DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
            tsSwitchReport.Click += (_, _) => SwitchReport();
            toolStrip1.Items.Insert(toolStrip1.Items.IndexOf(tsBack) + 1, tsSwitchReport);
        }

        private void UpdateSwitchReportButton()
        {
            if (tsSwitchReport == null) return;
            var target = AllowSwitchReport ? Report?.SwitchTo : null;
            tsSwitchReport.Visible = target != null;
            if (target == null) return;
            tsSwitchReport.Text = target.Text;
            tsSwitchReport.ToolTipText = target.ToolTipText;
            tsSwitchReport.Image = target.Icon.GetImage();
        }

        /// <summary>
        /// Replaces the report in place with the one <see cref="CustomReport.SwitchTo"/> names, for the same
        /// context.  The target opens on its own defaults rather than on whatever the current report was drilled
        /// down to - a slice or a time bucket filter belongs to the view it was clicked in - but a filter the user
        /// set that both reports declare, such as leaving the rollups out, is carried across.
        /// </summary>
        private void SwitchReport()
        {
            if (context == null || Report?.SwitchTo == null) return;
            var target = CustomReports.SystemReports.FirstOrDefault(r => r.ProcedureName == Report.SwitchTo.ProcedureName);
            if (target == null) return;

            var newContext = (DBADashContext)context.Clone();
            newContext.Report = target;
            var targetParams = target.GetCustomSqlParameters();
            BaseDrillDownLinkColumnInfo.CarryFilters(customParams, targetParams);

            PushNavigationState();
            Report = target;
            DrillDownGridFilters = null;
            _ = SetContext(newContext, targetParams);
        }

        #region Child report panel

        private SplitContainer splitChildReport;
        private CustomReportView childReportView;
        private CustomReportView parentReportView;
        private ChildReportFrame childFrame;

        public void ShowChildReport(CustomReport report, DBADashContext newContext, List<CustomSqlParameter> customParams, Dictionary<int, string> filters, string title = null)
        {
            EnsureChildSplitContainer();

            // The report's own view, not one derived from it: a plain report in another's view would get its extras too - the
            // script beside Table Indexes' grid
            var viewType = report.GetViewType();
            if (childReportView != null && childReportView.GetType() != viewType)
            {
                HideChildReport();
            }

            if (childReportView == null)
            {
                childReportView = (CustomReportView)Activator.CreateInstance(viewType);
                childReportView.Dock = DockStyle.Fill;
                childReportView.parentReportView = this;
                childReportView.statusStrip1.Visible = false;
                childFrame = new ChildReportFrame(childReportView);
                childFrame.MaximizeClicked += ParentChildMaximize_Click;
                childFrame.CloseClicked += (_, _) => HideChildReport();
                splitChildReport.Panel2.Controls.Add(childFrame);
            }

            childReportView.Report = report;
            childReportView.PreventReportOverwrite = true;
            childReportView.DrillDownGridFilters = filters;
            childFrame.Title = title ?? report.ReportName;
            splitChildReport.Panel2Collapsed = false;
            SetChildSplitterDistance();
            _ = childReportView.SetContext(newContext, customParams);
        }

        public void HideChildReport()
        {
            if (splitChildReport == null) return;
            splitChildReport.Panel1Collapsed = false;
            splitChildReport.Panel2Collapsed = true;
            if (childFrame != null)
            {
                splitChildReport.Panel2.Controls.Remove(childFrame);
                childFrame.Dispose(); // With the child report in it
                childFrame = null;
                childReportView = null;
            }
        }

        private void ParentChildMaximize_Click(object sender, EventArgs e)
        {
            if (splitChildReport == null || childFrame == null) return;
            if (splitChildReport.Panel1Collapsed)
            {
                splitChildReport.Panel1Collapsed = false;
                SetChildSplitterDistance();
                childFrame.Maximized = false;
            }
            else
            {
                splitChildReport.Panel1Collapsed = true;
                childFrame.Maximized = true;
            }
        }

        private void SetChildSplitterDistance()
        {
            if (splitChildReport == null || splitChildReport.Panel2Collapsed) return;
            try
            {
                splitChildReport.SplitterDistance = Math.Max(splitChildReport.Height / 2, splitChildReport.Panel1MinSize);
            }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
        }

        private void EnsureChildSplitContainer()
        {
            if (splitChildReport != null) return;

            splitChildReport = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                Panel2Collapsed = true,
            };

            var parent = splitResultsAndParams.Parent;
            var idx = parent.Controls.GetChildIndex(splitResultsAndParams);
            parent.Controls.Remove(splitResultsAndParams);
            splitChildReport.Panel1.Controls.Add(splitResultsAndParams);
            parent.Controls.Add(splitChildReport);
            parent.Controls.SetChildIndex(splitChildReport, idx);
        }


        #endregion Child report panel

        #region Results side panel

        private SplitContainer splitResultsSide;

        /// <summary>
        /// A panel to the right of the results, for a view that shows something beside its grids - the table's script beside
        /// its indexes, say.  Made on first use: the results move into the left panel, the right one is the caller's.
        /// </summary>
        protected SplitContainer ResultsSidePanel()
        {
            if (splitResultsSide != null) return splitResultsSide;

            splitResultsSide = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
            var parent = splitTablesCharts.Parent;
            parent.Controls.Remove(splitTablesCharts);
            splitResultsSide.Panel1.Controls.Add(splitTablesCharts);
            parent.Controls.Add(splitResultsSide);
            return splitResultsSide;
        }

        #endregion Results side panel

        private void TsSinglePage_CheckedChanged(object sender, EventArgs e)
        {
            if (Report == null || Report.SinglePageLayout == tsToggleSinglePage.Checked) return;
            Report.SinglePageLayout = tsToggleSinglePage.Checked;
            if (Report.CanEditReport)
            {
                try { Report.Update(); } catch (Exception ex) { Debug.WriteLine($"Error saving SinglePageLayout: {ex}"); }
            }
            ApplyLayoutMode();
        }

        /// <summary>
        /// Applies the current layout mode to the table container: a scrollable report lets the stacked result
        /// sets expand and the page scroll, a single-page report fits them into the available height.
        /// </summary>
        private void ApplyLayoutMode()
        {
            var multi = TablePanel.Controls.OfType<Panel>().Count(p => p.Tag is int) > 1;
            TablePanel.AutoScroll = multi && !(Report?.SinglePageLayout ?? false);
            ResizeResultPanels();
        }

        #endregion

        // Map chart location to the appropriate split panel.
        // For Top or Left charts we host them in Panel1; for Bottom or Right use Panel2.
        private Panel ChartPanel => Report != null && Report.ChartLocation is CustomReport.ChartLocations.Top or CustomReport.ChartLocations.Left ? splitTablesCharts.Panel1 : splitTablesCharts.Panel2;

        private Panel TablePanel => Report != null && ChartPanel == splitTablesCharts.Panel1 ? splitTablesCharts.Panel2 : splitTablesCharts.Panel1;

        // Helpers to set collapsed state on the underlying split panels depending on which side
        private void SetChartPanelCollapsed(bool collapsed)
        {
            if (splitTablesCharts.Panel1 == ChartPanel) splitTablesCharts.Panel1Collapsed = collapsed;
            else splitTablesCharts.Panel2Collapsed = collapsed;
            UpdateMinimumChartHeight();
        }

        private void SetTablePanelCollapsed(bool collapsed)
        {
            if (splitTablesCharts.Panel1 == TablePanel) splitTablesCharts.Panel1Collapsed = collapsed;
            else splitTablesCharts.Panel2Collapsed = collapsed;
            UpdateMinimumChartHeight();
        }

        private bool IsChartPanelCollapsed()
        {
            return splitTablesCharts.Panel1 == ChartPanel ? splitTablesCharts.Panel1Collapsed : splitTablesCharts.Panel2Collapsed;
        }

        private bool IsTablePanelCollapsed()
        {
            return splitTablesCharts.Panel1 == TablePanel ? splitTablesCharts.Panel1Collapsed : splitTablesCharts.Panel2Collapsed;
        }

        public CustomReportView()
        {
            Grids = new();
            InitializeComponent();
            AddInsightsPanel();
            AddBackButton();
            AddSwitchReportButton();
            AddEmailButton();
            // Re-flow stacked result sets when the available area changes (window resize / splitter move).
            splitTablesCharts.Panel1.SizeChanged += (_, _) => { if (Grids.Count > 0) ResizeResultPanels(); };
            splitTablesCharts.Panel2.SizeChanged += (_, _) => { if (Grids.Count > 0) ResizeResultPanels(); };
            ShowParamPrompt(false);
            this.ApplyTheme();
            scriptDataTablesToolStripMenuItem.Click += (_, _) => ScriptDataTables(false);
            scriptGridsToolStripMenuItem.Click += (_, _) => ScriptDataTables(true);
            chartLayoutHelper.PanelMaximizeChanged += ChartLayoutHelper_PanelMaximizeChanged;
            // Ensure managed resources are cleaned up when the control is disposed
            this.Disposed += (s, e) => DisposeManagedResources();
            chartLayout.ColumnStyles.Clear();
            chartLayout.ColumnCount = 1;
            chartLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            AddPlacementMenuItems();
        }

        private ToolStripMenuItem moveToFolderToolStripMenuItem;
        private ToolStripMenuItem visibilityToolStripMenuItem;

        /// <summary>Configure menu options to organize the report into a folder and control which instances it's shown for</summary>
        private void AddPlacementMenuItems()
        {
            moveToFolderToolStripMenuItem = new ToolStripMenuItem("Move to Folder...", Properties.Resources.FolderOpened_16x)
            {
                ToolTipText = "Organize the report into a folder within the Reports folder of the tree"
            };
            moveToFolderToolStripMenuItem.Click += (_, _) => ReportFolderDialog.MoveReport(Report);
            visibilityToolStripMenuItem = new ToolStripMenuItem("Visibility...", Properties.Resources.Filter_16x)
            {
                ToolTipText = "Control which instances the report is shown for based on instance type, tags or specific instances"
            };
            visibilityToolStripMenuItem.Click += (_, _) => ReportVisibilityDialog.ConfigureVisibility(Report);
            // Configure menu items are in alphabetical order
            tsConfigure.DropDownItems.Insert(tsConfigure.DropDownItems.IndexOf(renameResultSetToolStripMenuItem), moveToFolderToolStripMenuItem);
            tsConfigure.DropDownItems.Add(visibilityToolStripMenuItem);
        }

        private void DisposeManagedResources()
        {
            try
            {
                // Unsubscribe events from chartLayoutHelper
                if (chartLayoutHelper != null)
                {
                    chartLayoutHelper.PanelMaximizeChanged -= ChartLayoutHelper_PanelMaximizeChanged;
                }
                // Perform UI cleanup (dispose controls, unhook handlers)
                CleanupUI();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"DisposeManagedResources error: {ex}");
            }
        }

        // Centralized cleanup routine used by ClearResults and DisposeManagedResources to avoid duplication
        private void CleanupUI()
        {
            try
            {
                // If the designer-owned TableLayoutPanel (`chartLayout`) exists, disable resizing and
                // unhook events for its child panels without disposing the TableLayoutPanel itself.
                // If `chartLayout` is not available, fall back to disposing any table layouts found in the split panels.
                try
                {
                    Action<Control> unhook = control =>
                    {
                        if (control is Panel pnl)
                        {
                            foreach (var ts in pnl.Controls.OfType<ToolStrip>())
                            {
                                foreach (ToolStripItem item in ts.Items)
                                {
                                    try { if (item is ToolStripButton btn) btn.Click -= Maximize_Click; } catch { }
                                }
                            }

                            // Ensure layout is visible and charts are invalidated so they render
                            try
                            {
                                chartLayout.Visible = true;
                                chartLayout.ResumeLayout(true);
                                chartLayout.Invalidate(true);
                                foreach (var panelChild in chartLayout.Controls.OfType<Panel>())
                                {
                                    foreach (Control child in panelChild.Controls)
                                    {
                                        try
                                        {
                                            child.Visible = true;
                                            child.Invalidate();
                                            child.Refresh();
                                        }
                                        catch { }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"CleanupUI error: {ex}");
                            }
                        }
                    };

                    if (chartLayout != null)
                    {
                        try { chartLayoutHelper.DisableResizingAndUnhookTableLayout(chartLayout, unhook); } catch { }
                    }
                    else
                    {
                        try { chartLayoutHelper.DisposeTableLayoutWithResizablePanels(splitTablesCharts.Panel1, unhook); } catch { }
                        try { chartLayoutHelper.DisposeTableLayoutWithResizablePanels(splitTablesCharts.Panel2, unhook); } catch { }
                    }
                }
                catch { }

                // Unsubscribe and dispose grids
                try { CleanupGrids(); } catch (Exception ex) { Debug.WriteLine($"CleanupUI: CleanupGrids error: {ex}"); }

                // Dispose and clear chart panels (separate helper so it can be reused)
                try { CleanupCharts(); } catch (Exception ex) { Debug.WriteLine($"CleanupUI: CleanupCharts error: {ex}"); }

                previousSchema = string.Empty;
                try { UpdateClearFilter(); } catch { }
            }
            catch { }
        }

        private void ChartLayoutHelper_PanelMaximizeChanged(object sender, ChartLayoutHelper.PanelMaximizeChangedEventArgs e)
        {
            if (e.IsMaximized)
            {
                wasTableCollapsedBeforeMaximize = IsTablePanelCollapsed();
            }

            SetTablePanelCollapsed(e.IsMaximized || wasTableCollapsedBeforeMaximize);
            // A maximized chart has the whole height - one row's minimum, not every row's
            UpdateMinimumChartHeight();
        }

        // Cleanup helper for grids
        private void CleanupGrids()
        {
            try
            {
                if (this.InvokeRequired)
                {
                    this.Invoke((Action)CleanupGrids);
                    return;
                }

                foreach (var grid in Grids.ToArray())
                {
                    if (grid == null) continue;
                    try
                    {
                        grid.DataSource = null;
                        grid.RowsAdded -= Dgv_RowsAdded;
                        grid.DataBarChanged -= Dgv_DataBarChanged;
                        grid.SaveDataBars = null;
                        grid.CellContentClick -= Dgv_CellContentClick;
                        grid.DataBindingComplete -= Dgv_DataBindingComplete;
                        if (gridFilterHandlers.TryGetValue(grid, out var handler))
                        {
                            try { grid.GridFilterChanged -= handler; } catch (Exception ex) { Debug.WriteLine($"CleanupGrids: error removing handler: {ex}"); }
                            gridFilterHandlers.Remove(grid);
                        }
                        try { grid.Dispose(); } catch (Exception ex) { Debug.WriteLine($"CleanupGrids: error disposing grid: {ex}"); }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"CleanupGrids: unexpected error: {ex}");
                    }
                }

                // Remove and dispose any Panel containers that were created for grids in ShowTable
                // Panels created there use the resultset index as the Tag (an int). Use that to identify and remove them.
                try
                {
                    var panels = new List<Panel>();
                    panels.AddRange(splitTablesCharts.Panel1.Controls.OfType<Panel>());
                    panels.AddRange(splitTablesCharts.Panel2.Controls.OfType<Panel>());
                    foreach (var pnl in panels.ToArray())
                    {
                        try
                        {
                            if (pnl.Tag is int)
                            {
                                // Remove from parent then dispose
                                pnl.Parent?.Controls.Remove(pnl);
                                pnl.Dispose();
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"CleanupGrids: error disposing grid panel: {ex}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"CleanupGrids: error removing grid panels: {ex}");
                }

                Grids.Clear();
                gridFilterHandlers.Clear();
                rowsHeightCache.Clear();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CleanupGrids: error cleaning up grids: {ex}");
            }
        }

        // Cleanup helper for charts and layout
        private void CleanupCharts()
        {
            try
            {
                if (this.InvokeRequired)
                {
                    this.Invoke((Action)CleanupCharts);
                    return;
                }

                // Dispose chart controls tracked in Charts and remove them from their parents
                try
                {
                    foreach (var chart in Charts.ToArray())
                    {
                        if (chart == null) continue;

                        // The custom tooltip is a window of its own, held in a table keyed by the chart
                        // rather than parented to it, so disposing the chart leaves it on screen - which is
                        // what a reader sees after clicking a point and drilling away from the chart.
                        try
                        {
                            if (chart is CartesianChart cartesianChart) cartesianChart.DisableCustomTooltips();
                            else if (chart is PieChart pieChart) pieChart.DisableCustomTooltips();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"CleanupCharts: failed disabling chart tooltips: {ex}");
                        }

                        try
                        {
                            var parent = chart.Parent;
                            if (parent != null && parent.Controls.Contains(chart))
                            {
                                parent.Controls.Remove(chart);
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"CleanupCharts: failed removing chart from parent: {ex}");
                        }

                        try { chart.Dispose(); }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"CleanupCharts: failed disposing chart: {ex}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"CleanupCharts: error disposing charts collection: {ex}");
                }

                Charts.Clear();

                // Clear chartLayout children and styles
                try
                {
                    foreach (var ctrl in chartLayout.Controls.OfType<Control>().ToArray())
                    {
                        try { chartLayout.Controls.Remove(ctrl); ctrl.Dispose(); }
                        catch (Exception ex) { Debug.WriteLine($"CleanupCharts: error disposing chartLayout child: {ex}"); }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"CleanupCharts: error clearing chartLayout controls: {ex}");
                }

                try { chartLayout.RowStyles.Clear(); } catch (Exception ex) { Debug.WriteLine($"CleanupCharts: error clearing row styles: {ex}"); }
                try { chartLayout.ColumnStyles.Clear(); } catch (Exception ex) { Debug.WriteLine($"CleanupCharts: error clearing column styles: {ex}"); }

                // Do not remove controls from the split panels here — grid panels are hosted in the same split
                // containers and should be managed by CleanupGrids / ShowTable. Only clear `chartLayout` children
                // and chart tracking to avoid disposing non-chart UI when toggling visibility.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CleanupCharts: unexpected error: {ex}");
            }
        }

        private void ScriptDataTables(bool fromGrid)
        {
            try
            {
                var i = 0;
                StringBuilder sb = new();
                foreach (var grid in Grids)
                {
                    if (i > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("/*********************************************************");
                        sb.AppendLine($" Result Set {i + 1}");
                        sb.AppendLine("*********************************************************/");
                        sb.AppendLine();
                    }
                    var tableName = $"#DBADashGrid{i + 1}";
                    sb.Append(grid.ScriptTable(fromGrid, i == 0, tableName));
                    sb.AppendLine();
                    i += 1;
                }

                var frm = new CodeViewer() { Code = sb.ToString(), Language = CodeEditorModes.SQL };
                frm.ShowDialog();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error scripting tables");
            }
        }

        private void SetCellHighlightingRules(DBADashDataGridView dgv)
        {
            if (dgv == null) return;
            try
            {
                var customReportResult = Report.CustomReportResults[dgv.ResultSetID];
                var columnName = dgv.Columns[dgv.ClickedColumnIndex].DataPropertyName;
                var colInfo = GetColumnMetadata(customReportResult, columnName);

                var frm = new CellHighlightingRulesConfig()
                {
                    ColumnList = dgv.Columns,
                    CellHighlightingRules = new KeyValuePair<string, CellHighlightingRuleSet>(columnName,
                          colInfo.Highlighting.DeepCopy() ?? new CellHighlightingRuleSet() { TargetColumn = columnName }),
                    CellValue = dgv.ClickedRowIndex >= 0
                        ? dgv.Rows[dgv.ClickedRowIndex].Cells[dgv.ClickedColumnIndex].Value
                        : null,
                    CellValueIsNull = dgv.ClickedRowIndex >= 0 &&
                                      dgv.Rows[dgv.ClickedRowIndex].Cells[dgv.ClickedColumnIndex].Value
                                          .DBNullToNull() == null
                };

                frm.ShowDialog();
                if (frm.DialogResult != DialogResult.OK) return;

                colInfo.Highlighting = frm.CellHighlightingRules.Value;

                Report.Update();
                ShowTable();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error setting highlighting rules");
            }
        }

        private void AddLink_Click(DBADashDataGridView dgv)
        {
            var tableIndex = dgv.ResultSetID;
            try
            {
                var customReportResult = Report.CustomReportResults[tableIndex];
                var col = dgv.Columns[dgv.ClickedColumnIndex].DataPropertyName;
                var colInfo = GetColumnMetadata(customReportResult, col);
                var colList = dgv.Columns.Cast<DataGridViewColumn>().Select(c => c.DataPropertyName).ToList();
                var frm = new LinkColumnTypeSelector()
                { LinkColumnInfo = colInfo.Link, ColumnList = colList, Context = context, LinkColumn = col };
                frm.ShowDialog();
                if (frm.DialogResult != DialogResult.OK) return;

                colInfo.Link = frm.LinkColumnInfo;
                previousSchema = null; // Force grids to be re-generated
                dgv.Columns.Clear();
                Report.Update();
                ShowTable();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error adding link");
            }
        }

        private void SetFormatStringMenuItem_Click(DBADashDataGridView dgv)
        {
            var formatString = dgv.Columns[dgv.ClickedColumnIndex].DefaultCellStyle.Format;
            var colName = dgv.Columns[dgv.ClickedColumnIndex].Name;
            var result = Report.CustomReportResults[dgv.ResultSetID];
            if (CommonShared.ShowInputDialog(ref formatString, "Enter format string (e.g. N1, P1, yyyy-MM-dd)") !=
                DialogResult.OK) return;
            dgv.Columns[dgv.ClickedColumnIndex].DefaultCellStyle.Format = formatString;

            var colInfo = GetColumnMetadata(result, colName);
            colInfo.FormatString = formatString;

            Report.Update();
        }

        private ColumnMetadata GetColumnMetadata(CustomReportResult result, string colName)
        {
            var colInfo = result.Columns?.TryGetValue(colName, out var column) is true
                ? column
                : new ColumnMetadata();
            result.Columns.TryAdd(colName, colInfo);
            return colInfo;
        }

        private void ConvertLocalMenuItem_Click(object sender, DBADashDataGridView dgv)
        {
            var convertLocalMenuItem = (ToolStripMenuItem)sender;
            if (dgv.ClickedColumnIndex < 0) return;
            var name = dgv.Columns[dgv.ClickedColumnIndex].DataPropertyName;
            var colInfo = GetColumnMetadata(Report.CustomReportResults[dgv.ResultSetID], name);
            switch (convertLocalMenuItem.Checked)
            {
                case true when Report.CustomReportResults[dgv.ResultSetID].DoNotConvertToLocalTimeZone.Contains(name):
                    if (MessageBox.Show("Convert column from UTC to local time?", "Convert?", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question) == DialogResult.No) return;
                    colInfo.ConvertToLocalTimeZone = true;
                    break;

                case false when !Report.CustomReportResults[dgv.ResultSetID].DoNotConvertToLocalTimeZone.Contains(name):
                    if (MessageBox.Show("Remove UTC to local time zone conversion for this column?", "Convert?",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.No) return;
                    colInfo.ConvertToLocalTimeZone = false;
                    break;
            }

            try
            {
                Report.Update();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving time zone preference");
            }

            RefreshData();
        }

        private void RenameColumnMenuItem_Click(DBADashDataGridView dgv)
        {
            if (dgv.ClickedColumnIndex < 0) return;
            // Show a dialog for renaming
            var newName = dgv.Columns[dgv.ClickedColumnIndex].HeaderText;
            if (CommonShared.ShowInputDialog(ref newName, "Enter new column name:") != DialogResult.OK) return;
            if (string.IsNullOrEmpty(newName))
            {
                newName = dgv.Columns[dgv.ClickedColumnIndex].DataPropertyName;
            }

            dgv.Columns[dgv.ClickedColumnIndex].HeaderText = newName;
            try
            {
                var alias = dgv.Columns.Cast<DataGridViewColumn>()
                    .Where(column => column.DataPropertyName != column.HeaderText)
                    .ToDictionary(column => column.DataPropertyName, column => column.HeaderText);
                Report.CustomReportResults[dgv.ResultSetID].ColumnAlias = alias;
                Report.Update();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving alias");
            }
        }

        private void SetColumnTooltip_Click(DBADashDataGridView dgv)
        {
            if (dgv.ClickedColumnIndex < 0) return;
            // Show a dialog for renaming
            var columnName = dgv.Columns[dgv.ClickedColumnIndex].DataPropertyName;
            // The description as saved rather than the tooltip, which is wrapped for display - see WrapToolTip
            var description = Report.CustomReportResults[dgv.ResultSetID].Columns?.TryGetValue(columnName, out var saved) == true && saved?.Description != null
                ? saved.Description
                : dgv.Columns[dgv.ClickedColumnIndex].ToolTipText;
            if (CommonShared.ShowInputDialog(ref description, "Enter Tooltip:") != DialogResult.OK) return;

            dgv.Columns[dgv.ClickedColumnIndex].ToolTipText = description.WrapToolTip();
            try
            {
                var colInfo = GetColumnMetadata(Report.CustomReportResults[dgv.ResultSetID], columnName);
                colInfo.Description = description;
                Report.Update();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving tooltip");
            }
        }

        /// <summary>
        /// Param prompt is shown instead of grid if we have a 201 error indicating that parameter values are required.
        /// </summary>
        /// <param name="show">True = parameter prompt is visible.  False = Grid is visible</param>
        private void ShowParamPrompt(bool show)
        {
            splitResultsAndParams.Panel2Collapsed = !show;
            splitResultsAndParams.Panel1Collapsed = show;
        }

        /// <summary>
        /// Convert DateTime columns to local timezone unless user has specified that conversion should be excluded for the column
        /// </summary>
        /// <param name="ds"></param>
        private void ConvertDateTimeColsToLocalTimeZone(DataSet ds)
        {
            for (var i = 0; i < ds.Tables.Count; i++)
            {
                if (!Report.CustomReportResults.TryGetValue(i, out var result)) continue;
                var dt = ds.Tables[i];
                var convertCols = dt.Columns.Cast<DataColumn>()
                    .Where(column =>
                        (column.DataType == typeof(DateTime) || column.DataType == typeof(DateTimeOffset)) &&
                        !result.DoNotConvertToLocalTimeZone.Contains(column.ColumnName))
                    .Select(column => column.ColumnName).ToList();
                if (convertCols.Count > 0)
                {
                    DateHelper.ConvertUTCToAppTimeZone(ref dt, convertCols);
                }
            }
        }

        /// <summary>
        /// Results combobox allows user to select which result set to display if the report returns multiple result sets
        /// </summary>
        protected void LoadResultsCombo()
        {
            suppressCboResultsIndexChanged = true;
            for (var i = 0; i < reportDS.Tables.Count; i++)
            {
                if (Report.CustomReportResults.TryGetValue(i, out var result))
                {
                    result.ResultName ??= "Result" + (i + 1); // ensure we have a name
                }
                else
                {
                    Report.CustomReportResults.Add(i, new CustomReportResult() { ResultName = "Result" + (i + 1) });
                }
            }

            cboResults.Items.Clear();
            for (var i = 0; i < reportDS.Tables.Count; i++)
            {
                cboResults.Items.Add(Report.CustomReportResults[i].ResultName);
            }

            cboResults.Items.Add("ALL");

            cboResults.Visible = cboResults.Items.Count > 2;
            lblSelectResults.Visible = cboResults.Items.Count > 2;
            cboResults.SelectedIndex = cboResults.Items.Count - 1;
            suppressCboResultsIndexChanged = false;
        }

        private bool ShowAllResults => cboResults.SelectedIndex == cboResults.Items.Count - 1;

        /// <summary>
        /// The result sets shown when ALL is selected - those not hidden with <see cref="CustomReportResult.ShowWithAllResults"/>, which are
        /// still in the results combo to view on their own.  All of them if every one is hidden, rather than an empty table panel.
        /// </summary>
        private int[] ResultsShownWithAll()
        {
            var all = Enumerable.Range(0, reportDS.Tables.Count).ToArray();
            var shown = all.Where(i => !Report.CustomReportResults.TryGetValue(i, out var result) || result.ShowWithAllResults).ToArray();
            return shown.Length > 0 ? shown : all;
        }

        public void RefreshData()
        {
            if (!Report.HasAccess())
            {
                MessageBox.Show("You do not have access to this report", "Access Denied", MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            // Push the shared status filter selection (when enabled) into the @Include* parameters, then allow
            // derived views to apply any further view-specific parameters into customParams before the query runs.
            // Called for every refresh path, including the initial auto-load from SetContext.
            ApplyStatusFilterParams();
            tsBaseline.Visible = Report?.ShowBaselineToggle == true;
            tsBaseline.UpdateSource();
            OnBeforeRefresh();
            BeforeRefresh?.Invoke(this, EventArgs.Empty);

            if (Report is DirectExecutionReport)
            {
                RefreshDataMessage();
            }
            else
            {
                StartTimer();
                // Replace any existing CTS and request cancellation of the old one.
                // Do NOT dispose the old CTS here because the running task may still be
                // using its Token/registrations; disposal is performed in the completion
                // path (RefreshDataRepository) to avoid races.
                var newCts = new CancellationTokenSource();
                var old = Interlocked.Exchange(ref cancellationTokenSource, newCts);
                try { old?.Cancel(); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"RefreshData: error cancelling previous CTS: {ex}");
                }
                IsMessageInProgress = true;
                // Before the report's own load, so anything the provider reads that the charts also need is already under way
                insightsRange = Performance.DateRange.Current;
                LoadProviderInsights();
                // Pass the CTS instance so the repository runner can dispose the exact CTS it used when it completes
                Task.Run(() => { _ = RefreshDataRepository(newCts); });
            }
            RefreshDate = DateTime.Now;
        }

        private void StartTimer()
        {
            ResetTimer();
            timer1.Start();
        }

        private void StopTimer()
        {
            timer1.Stop();
            UpdateTimer();
        }

        private void ResetTimer()
        {
            timer1.Stop();
            TimerStart = DateTime.Now;
            lblTimer.Text = "00:00:00";
        }

        public async Task RefreshDataRepository(CancellationTokenSource cts)
        {
            var token = cts.Token;
            try
            {
                while (!IsHandleCreated)
                {
                    await Task.Delay(100, token);
                }
                SetStatus("Running report", string.Empty, DashColors.Information);
                reportDS = await GetReportDataAsync(token);
                this.Invoke(() =>
                {
                    // Guard: if this CTS has been superseded by a newer RefreshData call,
                    // discard results to avoid rendering stale data with the wrong Report.
                    if (!ReferenceEquals(cts, cancellationTokenSource)) return;
                    ShowParamPrompt(false); // Show grid
                    LoadResultsCombo();
                    // A report with a provider shows its cards when they're ready - started with the refresh
                    if ((Report as InsightsReport)?.InsightsProvider == null) ShowInsights((reportDS as ReportDataSet)?.Insights);
                    if (reportDS.Tables.Count > 0)
                    {
                        ShowTable();
                    }
                    else if (Report?.Charts != null && Report.Charts.Any(c => c.Metric != null))
                    {
                        // Report returned no result sets but includes metric/system charts - render charts
                        ShowTable();
                    }
                    else
                    {
                        MessageBox.Show("Report didn't return a result set", "Warning", MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }
                    UpdateMinimumChartHeight();
                });
                if (ReferenceEquals(cts, cancellationTokenSource))
                {
                    // A note from the procedure about these results says more than "Completed" does - see CustomReport.ShowInfoMessages
                    if (reportDS is ReportDataSet { InfoMessages: { } infoMessages })
                        SetStatus(infoMessages, infoMessages, DashColors.Warning);
                    else
                        SetStatus("Completed", "Success", DashColors.Success);
                }
            }
            catch (SqlException ex) when (ex.Number == 201) // Parameter required
            {
                ShowParamPrompt(
                    true); // Show parameter prompt instead of grid as we have required parameters that were not supplied
            }
            catch (Exception ex)
            {
                SetStatus("Error running report:" + ex.Message, ex.ToString(), DashColors.Fail);
            }
            finally
            {
                if (ReferenceEquals(cts, cancellationTokenSource))
                {
                    IsMessageInProgress = false;
                    StopTimer();
                }
                try
                {
                    // Clear the static field if it still references this run's CTS
                    System.Threading.Interlocked.CompareExchange(ref cancellationTokenSource, null, cts);
                    // Dispose the CTS that was used for this run. It's safe to dispose here even if CancelProcessing
                    // attempted to cancel/dispose earlier; log any exceptions encountered during dispose.
                    try { cts.Dispose(); }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"RefreshDataRepository: error disposing CTS: {ex}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"RefreshDataRepository: unexpected error in finally block: {ex}");
                }
            }
        }

        public void ShowData(DataSet ds)
        {
            reportDS = ds;
            ShowInsights((reportDS as ReportDataSet)?.Insights); // New Window passes the data it already has
            ShowTable();
            LoadResultsCombo();
        }

        private bool IsMessageInProgress
        {
            get => tsCancel.Enabled;
            set
            {
                tsCancel.Enabled = value;
                tsRefresh.Enabled = !tsCancel.Enabled;
                tsExecute.Enabled = !tsCancel.Enabled;
            }
        }

        public void RefreshDataMessage()
        {
            if (IsMessageInProgress)
            {
                SetStatus("A message is already in progress.  Please wait for the current message to complete before running another.", "Warning", DashColors.Warning);
                return;
            }
            var rpt = Report as DirectExecutionReport;
            if (rpt == null)
            {
                SetStatus("Invalid report type.  Expected a DirectExecutionReport", tooltip: null, DashColors.Fail);
                return;
            }
            var msg = new ProcedureExecutionMessage
            {
                EmbeddedScript = rpt is SystemDirectExecutionReport srpt ? srpt.EmbeddedScript : null,
                ProcedureName = Report.ProcedureName,
                SchemaName = Report.SchemaName,
                Parameters = customParams,
                ConnectionID = context.ConnectionID,
                CollectAgent = context.CollectAgent,
                ImportAgent = context.ImportAgent,
                Lifetime = Config.DefaultCommandTimeout
            };

            SetStatus("Message sent", "Running", DashColors.Information);
            IsMessageInProgress = true;
            CurrentMessageGroup = Guid.NewGuid();
            StartTimer();
            Task.Run(() => MessagingHelper.SendMessageAndProcessReply(msg, context, SetStatus, ProcessCompletedMessage,
                CurrentMessageGroup));
        }

        private Task ProcessCompletedMessage(ResponseMessage reply, Guid messageGroup, MessagingHelper.SetStatusDelegate setStatus)
        {
            if (CurrentMessageGroup != messageGroup) // Context has changed.  Ignore
            {
                return Task.CompletedTask;
            }
            else if (reply.Type == ResponseMessage.ResponseTypes.Success && reply.Data is { Tables.Count: > 0 })
            {
                StopTimer();
                IsMessageInProgress = false;
                try
                {
                    reportDS = reply.Data;
                    this.Invoke(LoadResultsCombo);

                    if (reportDS.Tables.Count > 0)
                    {
                        this.Invoke(ShowTable);
                        SetStatus("Completed", "Success", DashColors.Success);
                    }
                    else
                    {
                        SetStatus("Report didn't return a result set", "Warning", Color.Orange);
                    }
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex, "Error running report");
                }
            }
            else if (reply.Type == ResponseMessage.ResponseTypes.Failure)
            {
                StopTimer();
                SetStatus(reply.Message, reply.Exception?.ToString(), DashColors.Fail);
                IsMessageInProgress = false;
            }
            else if (reply.Type == ResponseMessage.ResponseTypes.Success)
            {
                StopTimer();
                SetStatus(reply.Message, null, DashColors.Success);
                IsMessageInProgress = false;
            }
            else if (reply.Type == ResponseMessage.ResponseTypes.Progress)
            {
                SetStatus(reply.Message, null, DashColors.Information);
            }

            return Task.CompletedTask;
        }

        public void SetStatus(string message, string tooltip, Color color)
        {
            if (parentReportView != null)
            {
                parentReportView.SetStatus(message, tooltip, color);
                return;
            }
            this.Invoke(() =>
            {
                lblDescription.Text = message;
                lblDescription.ForeColor = color;
                lblDescription.ToolTipText = tooltip.WrapToolTip();
                lblDescription.Visible = true;
                statusStrip1.Visible = true;
            });
        }

        public List<DBADashDataGridView> Grids { get; }
        public List<Control> Charts { get; } = new();
        private string previousSchema;

        /// <summary>The report the grids were built for: filters are only kept across a refresh of the same report</summary>
        private CustomReport gridsReport;

        private void ClearResults()
        {
            CleanupUI();
        }

        private void LoadResultsIntoExistingGrids()
        {
            foreach (var grid in Grids)
            {
                grid.AutoGenerateColumns = false;
                var table = reportDS.Tables[grid.ResultSetID];
                grid.DataSource = new DataView(table, grid.RowFilter, grid.SortString, DataViewRowState.CurrentRows);
            }
            for (int ci = 0; ci < Charts.Count; ci++)
            {
                var chart = Charts[ci];
                if (chart == null || chart.IsDisposed)
                {
                    continue;
                }
                var chartWrapper = chart.Tag as CustomReportChart;
                if (chartWrapper != null)
                {
                    // If this CustomReportChart references a metric chart type, refresh it via IMetricChart
                    if (chartWrapper.Metric != null)
                    {
                        if (chart is IMetricChart metricChart && context != null)
                        {
                            try
                            {
                                metricChart.SetContext(context);
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Error refreshing metric chart: {ex}");
                            }
                        }
                        continue;
                    }

                    // configuration-based chart behavior
                    var chartConfig = ResolveChartConfig(chartWrapper);
                    // Ensure the configured table exists
                    if (chartConfig == null)
                    {
                        continue;
                    }
                    if (reportDS == null || reportDS.Tables.Count <= chartWrapper.TableIndex)
                    {
                        Debug.WriteLine($"Warning: Chart configured for result set {chartWrapper.TableIndex} but report only returned {reportDS?.Tables.Count ?? 0} result sets.  Chart will be skipped.");
                        continue;
                    }

                    var dt = reportDS.Tables[chartWrapper.TableIndex];

                    // If this is a CartesianChart, update in place
                    if (chart is CartesianChart cchart && chartConfig is ChartConfiguration crc)
                    {
                        ChartHelper.UpdateChart(cchart, dt, crc, GetChartOverlays(chartWrapper));
                    }
                    else
                    {
                        // For non-cartesian controls (e.g., PieChart), recreate the control and replace it in the parent panel
                        var parent = chart.Parent;
                        try
                        {
                            var newChart = ChartHelper.GetChartControlFromDataTable(dt, chartConfig, GetChartOverlays(chartWrapper));
                            newChart.Tag = chartWrapper;
                            ChartLegends.SetKey(newChart, LegendKey(chartWrapper));
                            AttachChartDrillDown(newChart, chartWrapper);

                            // Replace in the panel's controls keeping the ToolStrip in place
                            if (parent != null)
                            {
                                // Determine where the old chart was located so we can insert the new control at the same position
                                var oldIndex = parent.Controls.IndexOf(chart);
                                var toolStrip = parent.Controls.OfType<ToolStrip>().FirstOrDefault();

                                // Remove the old control from the parent before disposing to avoid leaving a disposed control in the collection
                                try { parent.Controls.Remove(chart); }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"Failed removing old chart from parent: {ex}");
                                }

                                // Add the new chart and set its index. Prefer the original index, otherwise place it before the ToolStrip (to preserve layout)
                                parent.Controls.Add(newChart);
                                if (oldIndex >= 0)
                                {
                                    try { parent.Controls.SetChildIndex(newChart, oldIndex); }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"Failed setting child index for new chart: {ex}");
                                    }
                                }
                                else if (toolStrip != null)
                                {
                                    try { parent.Controls.SetChildIndex(newChart, parent.Controls.IndexOf(toolStrip)); }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"Failed setting child index before toolStrip for new chart: {ex}");
                                    }
                                }
                            }
                            else
                            {
                                // If no parent, simply add to parent (null-safe) - keep previous behavior
                                parent?.Controls.Add(newChart);
                            }

                            // Dispose old chart and update our list reference
                            try { chart.Dispose(); }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Failed disposing old chart: {ex}");
                            }
                            Charts[ci] = newChart;
                        }
                        catch (Exception ex)
                        {
                            // If replacement fails, log and continue; keep the old chart in place
                            Debug.WriteLine($"Failed replacing chart control: {ex}");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The chart's overlays with the result sets they're drawn from.  An overlay whose result set the report
        /// didn't return - a proc that returns only a message in some cases - is left off.
        /// </summary>
        private List<ChartOverlayData> GetChartOverlays(CustomReportChart chartWrapper) =>
            chartWrapper.Overlays?
                .Where(o => o?.Overlay != null && reportDS != null && o.TableIndex >= 0 && o.TableIndex < reportDS.Tables.Count)
                .Select(o => new ChartOverlayData(o.Overlay, reportDS.Tables[o.TableIndex]))
                .ToList();

        /// <summary>
        /// The chart configuration to draw with, which is the report's own unless the chart asked to be drawn
        /// over the report's date range - see <see cref="CustomReportChart.BindXAxisToDateRange"/>.  The stored
        /// configuration is left alone: a copy carries the bounds, so the report is not rewritten with the
        /// dates of whichever range happened to be selected when it was last viewed.
        /// </summary>
        /// <summary>
        /// What the Legend menu knows a chart by across a reload: its place in the report and its title.  The definition
        /// object can be recreated when the report loads again, and two charts can share a title.
        /// </summary>
        private string LegendKey(CustomReportChart chartWrapper)
        {
            var index = Report?.Charts.FindIndex(c => ReferenceEquals(c, chartWrapper)) ?? -1;
            return $"report-chart:{index}:{chartWrapper?.Title ?? chartWrapper?.Config?.ChartTitle}";
        }

        private ChartConfigurationBase ResolveChartConfig(CustomReportChart chartWrapper)
        {
            if (chartWrapper.Config is not ChartConfiguration config) return chartWrapper.Config;
            if (!chartWrapper.BindXAxisToDateRange) return config;

            if (GetReportDateRangeUtc() is not { } range || range.ToUtc <= range.FromUtc) return config;

            // The result sets have already been converted to the app time zone for display, so the bounds have
            // to be in the same terms as the points they are bounding.
            var axisMin = range.FromUtc.ToAppTimeZone();
            // A bucket is stamped with its start, so where the range doesn't start on a bucket boundary the first
            // bucket is stamped before the range - 12:00 for an hourly chart from 12:45.  The axis starts there
            // instead, as it would without the range, so that bucket's activity isn't drawn off the chart.
            if (FirstXValue(chartWrapper.TableIndex, config.XColumn) is { } firstX && firstX < axisMin)
            {
                axisMin = firstX;
            }
            return config with
            {
                XAxisMin = axisMin,
                XAxisMax = range.ToUtc.ToAppTimeZone(),
                FixXAxisToRange = true
            };
        }

        /// <summary>The earliest date in a chart's X column, or null where the result set or column isn't there or has no dates</summary>
        private DateTime? FirstXValue(int tableIndex, string xColumn)
        {
            if (reportDS == null || tableIndex < 0 || tableIndex >= reportDS.Tables.Count) return null;
            var dt = reportDS.Tables[tableIndex];
            if (string.IsNullOrEmpty(xColumn) || !dt.Columns.Contains(xColumn)) return null;
            return dt.Rows.Cast<DataRow>()
                .Select(r => r[xColumn] as DateTime?)
                .Where(d => d.HasValue)
                .Min();
        }

        /// <summary>
        /// The date range the report was last run with, in UTC, or null where it was not run with one.
        ///
        /// <para>Read from the parameters rather than from <see cref="DateRange"/>, for three reasons: a
        /// drill-down overrides them, so a chart is bounded by what was drilled into rather than by the whole
        /// view; a relative range would otherwise move between running the query and drawing the chart, as
        /// DateRange.ToUTC is DateTime.UtcNow each time it is read; and a report with no date parameters is not
        /// filtered by date at all, so bounding its charts by the global range would hide its data rather than
        /// frame it.  The last case is why this returns null rather than falling back.</para>
        /// </summary>
        internal (DateTime FromUtc, DateTime ToUtc)? GetReportDateRangeUtc()
        {
            DateTime? ParamValue(string name) =>
                customParams?.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Param.Value as DateTime?;

            // Either bound missing means the query was not bounded there, so the data can lie outside anything
            // we would pin the axis to - and what falls outside the axis is not drawn.
            return ParamValue("@FromDate") is { } fromUtc && ParamValue("@ToDate") is { } toUtc
                ? (fromUtc, toUtc)
                : null;
        }

        /// <summary>
        /// Whether the chart is drawn for the parameters the report ran with - see <see cref="CustomReportChart.HideWhenParameterSet"/>.
        /// </summary>
        private bool IsChartShown(CustomReportChart chart)
        {
            if (string.IsNullOrEmpty(chart.HideWhenParameterSet)) return true;
            var param = customParams?.FirstOrDefault(p =>
                p.Param.ParameterName.Equals(chart.HideWhenParameterSet, StringComparison.OrdinalIgnoreCase));
            if (param == null) return true;
            // The rule GetReportDataAsync sends parameters by: a user parameter on its default isn't sent, so the
            // procedure runs with its own default whatever placeholder the parameter holds.
            var isSent = !param.UseDefaultValue || CustomReport.SystemParamNames.Contains(param.Param.ParameterName, StringComparer.OrdinalIgnoreCase);
            return !isSent || param.Param.Value == null || param.Param.Value == DBNull.Value;
        }

        private void GetChartPanels()
        {
            // Always move chartLayout to ChartPanel before any early return.
            // If this is skipped (e.g. different report with no charts), chartLayout can end up in
            // TablePanel from a previous report, covering the grids and making them invisible.
            try
            {
                if (chartLayout.Parent != ChartPanel)
                {
                    chartLayout.Parent?.Controls.Remove(chartLayout);
                    ChartPanel.Controls.Add(chartLayout);
                    chartLayout.Dock = DockStyle.Fill;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetChartPanels: error repositioning chartLayout: {ex}");
            }

            if (Report.Charts == null || Report.Charts.Count == 0) return;
            // Allow metric-chart-only reports to render even if there are no result tables
            if (reportDS == null || reportDS.Tables.Count == 0)
            {
                if (!Report.Charts.Any(c => c.Metric != null))
                {
                    return;
                }
            }
            // Dispose any existing chart controls and clear tracking before rebuilding to avoid leaks
            try { CleanupCharts(); } catch (Exception ex) { Debug.WriteLine($"GetChartPanels: CleanupCharts error: {ex}"); }

            var parentPanel = ChartPanel;
            var enableResize = Report.Charts.Count > 0;

            var shownCharts = Report.Charts.Where(IsChartShown).ToList();
            if (shownCharts.Count == 0) return;
            // A column fewer for each chart left out, so a layout of one wide chart over a row of the rest keeps its
            // shape rather than putting the wide one in a row of its own with a gap beside it.
            var hiddenCharts = Report.Charts.Count - shownCharts.Count;
            var layoutColumns = Report.ChartLayoutColumns > 0 ? Math.Max(1, Report.ChartLayoutColumns - hiddenCharts) : Report.ChartLayoutColumns;
            var layout = ChartBuilder.CalculateLayout(shownCharts.Count, Report.ChartLayoutRows, layoutColumns);

            // Configure TableLayoutPanel
            chartLayout.Controls.Clear();
            chartLayout.ColumnStyles.Clear();
            chartLayout.ColumnCount = layout.columns;
            for (int c = 0; c < layout.columns; c++)
            {
                chartLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / layout.columns));
            }

            chartLayout.RowStyles.Clear();
            chartLayout.RowCount = layout.rows;
            for (int r = 0; r < layout.rows; r++)
            {
                chartLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / layout.rows));
            }

            // Generic spanning logic: compute occupancy grid and let the first chart span to use spare cells
            var totalCells = layout.rows * layout.columns;
            var spare = Math.Max(0, totalCells - shownCharts.Count);
            var firstSpan = Math.Min(layout.columns, 1 + spare); // first chart occupies 1 + spare cells up to cols

            // occupancy grid
            var occupied = new bool[layout.rows, layout.columns];

            // mark space for first chart
            for (int c0 = 0; c0 < firstSpan && c0 < layout.columns; c0++)
            {
                occupied[0, c0] = true;
            }

            // Ensure the chartLayout is hosted in the ChartPanel
            try
            {
                if (chartLayout.Parent != ChartPanel)
                {
                    chartLayout.Parent?.Controls.Remove(chartLayout);
                    ChartPanel.Controls.Add(chartLayout);
                    chartLayout.Dock = DockStyle.Fill;
                }
            }
            catch { }

            // Create and place panels in row-major order
            for (int idx = 0; idx < Report.Charts.Count; idx++)
            {
                var chartWrapper = Report.Charts[idx];
                if (!IsChartShown(chartWrapper)) continue;
                var chartConfig = ResolveChartConfig(chartWrapper);
                // The chart's index in the report rather than its place on screen: the edit menu acts on Report.Charts
                var chartId = idx;
                var position = shownCharts.IndexOf(chartWrapper);

                Control chartControl = null;
                Panel pnl = null;

                // Defensive validation: chart must have either a metric type or a configuration
                // otherwise it can't be rendered.  Log and skip invalid entries to avoid
                // throwing during layout/render.
                if (chartWrapper.Metric == null && chartConfig == null)
                {
                    Debug.WriteLine($"GetChartPanels: skipping invalid CustomReportChart at index {idx} - no MetricType or Config");
                    continue;
                }

                // Metric chart path (instantiated from a type that implements IMetricChart)
                if (chartWrapper.Metric != null)
                {
                    try
                    {
                        IMetricChart metric = chartWrapper.Metric.GetChart();
                        ((Control)metric).Dock = DockStyle.Fill;
                        metric.MoveUpVisible = Report.CanEditReport;
                        metric.CloseVisible = Report.CanEditReport;
                        // Subscribe to metric events to support move/delete actions.
                        // Resolve the chart index at runtime to avoid capturing the loop variable
                        // (which becomes stale if charts are reordered or items removed).
                        metric.Close += (_, __) =>
                        {
                            try
                            {
                                var curIdx = Report.Charts.FindIndex(c => ReferenceEquals(c, chartWrapper));
                                if (curIdx >= 0 && curIdx < Report.Charts.Count)
                                {
                                    Report.Charts.RemoveAt(curIdx);
                                    Report.Update();
                                    previousSchema = null;
                                    ShowTable();
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Error removing metric chart: {ex}");
                            }
                        };
                        metric.MoveUp += (_, __) =>
                        {
                            try
                            {
                                var curIdx = Report.Charts.FindIndex(c => ReferenceEquals(c, chartWrapper));
                                if (curIdx > 0)
                                {
                                    RepositionChart(curIdx, curIdx - 1);
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Error moving metric chart: {ex}");
                            }
                        };

                        // Let the metric control set its context and refresh itself for the current context
                        try
                        {
                            // IMetricChart now implements ISetContext/IRefreshData. Call SetContext so the control
                            // can capture any necessary context (InstanceID/DatabaseID/ObjectID) and refresh as needed.
                            metric.SetContext(context);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Error refreshing metric data: {ex}");
                        }

                        chartControl = (Control)metric;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Error instantiating metric chart: {ex}");
                    }

                    if (chartControl != null)
                    {
                        chartControl.Tag = chartWrapper;
                        // On the metric control - the chart inside it looks for the key up its parents
                        ChartLegends.SetKey(chartControl, LegendKey(chartWrapper));
                        pnl = chartLayoutHelper.CreateResizablePanel(chartControl, chartId, enableResize, string.Empty, panelName: $"chart_{chartId}");
                    }
                    else
                    {
                        // Could not create metric control - skip
                        continue;
                    }
                }
                else if (chartConfig != null)
                {
                    if (reportDS.Tables.Count <= chartWrapper.TableIndex)
                    {
                        Debug.WriteLine($"Warning: Chart configured for result set {chartWrapper.TableIndex} but report only returned {reportDS.Tables.Count} result sets.  Chart will be skipped.");
                        continue;
                    }

                    var dt = reportDS.Tables[chartWrapper.TableIndex];
                    try
                    {
                        chartControl = ChartHelper.GetChartControlFromDataTable(dt, chartConfig, GetChartOverlays(chartWrapper));
                    }
                    // ArgumentException for a missing column, InvalidOperationException from the config's own
                    // Validate - both mean "this data can't drive this chart".
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        // The result set doesn't carry the columns this chart is configured for.  A proc that
                        // returns a different shape in some cases - a "collection not enabled" message row, say -
                        // is a chart we can't draw, not a reason to abandon the whole report: throwing here
                        // escapes ShowTable and leaves the view half built, which then misbehaves on the next
                        // click.  Skip the chart and render everything else.
                        Debug.WriteLine($"Warning: chart for result set {chartWrapper.TableIndex} skipped - {ex.Message}");
                        continue;
                    }
                    chartControl.Tag = chartWrapper;
                    ChartLegends.SetKey(chartControl, LegendKey(chartWrapper));
                    pnl = chartLayoutHelper.CreateResizablePanel(chartControl, chartId, enableResize, chartConfig.ChartTitle, panelName: $"chart_{chartId}");
                    // After the panel, so the drill-down's cursor handler runs after the one the panel's
                    // resize helper adds and can show the hand over a clickable point.
                    AttachChartDrillDown(chartControl, chartWrapper);
                }
                else
                {
                    // Nothing to render for this chart
                    continue;
                }

                var toolStrip = pnl?.Controls.OfType<ToolStrip>().FirstOrDefault();
                if (toolStrip != null && Report.CanEditReport)
                {
                    var edit = new ToolStripMenuItem("Edit", Properties.Resources.SettingsOutline_16x);

                    var configure = new ToolStripMenuItem("Configure", Properties.Resources.SettingsOutline_16x) { Tag = chartId };
                    configure.Click += ConfigureChart_Click;
                    edit.DropDownItems.Add(configure);

                    if (chartId > 0)
                    {
                        var up = new ToolStripMenuItem("Move Up", Properties.Resources.arrow_Up_16xLG) { Tag = chartId };
                        up.Click += MoveChartUp_Click;
                        edit.DropDownItems.Add(up);
                    }
                    if (chartId < Report.Charts.Count - 1)
                    {
                        var down = new ToolStripMenuItem("Move Down", Properties.Resources.arrow_Down_16xLG) { Tag = chartId };
                        down.Click += MoveChartDown_Click;
                        edit.DropDownItems.Add(down);
                    }

                    var delete = new ToolStripMenuItem("Delete", Properties.Resources.Close_red_16x) { Tag = chartId };
                    delete.Click += DeleteChart_Click;
                    edit.DropDownItems.Add(delete);
                    toolStrip.Items.Add(edit);
                }

                pnl.ApplyTheme();

                Charts.Add(chartControl);

                if (position == 0)
                {
                    // place first spanning chart at top-left
                    chartLayout.Controls.Add(pnl, 0, 0);
                    if (firstSpan > 1)
                    {
                        try { chartLayout.SetColumnSpan(pnl, firstSpan); } catch { }
                    }
                }
                else
                {
                    // find next free cell scanning row-major
                    bool placed = false;
                    for (int r = 0; r < layout.rows && !placed; r++)
                    {
                        for (int c = 0; c < layout.columns && !placed; c++)
                        {
                            if (!occupied[r, c])
                            {
                                occupied[r, c] = true;
                                chartLayout.Controls.Add(pnl, c, r);
                                placed = true;
                            }
                        }
                    }

                    // Fallback: if not placed (shouldn't happen) put at next sequential position
                    if (!placed)
                    {
                        var frow = position / layout.columns;
                        var fcol = position % layout.columns;
                        chartLayout.Controls.Add(pnl, fcol, frow);
                    }
                }
            }
        }

        private void MoveChartDown_Click(object sender, EventArgs e)
        {
            var mnu = sender as ToolStripMenuItem;
            if (mnu == null) return;
            var chartId = (int)mnu.Tag;
            RepositionChart(chartId, chartId + 1);
        }

        private void RepositionChart(int chartId, int newIndex)
        {
            if (chartId >= Report.Charts.Count || newIndex >= Report.Charts.Count || chartId == newIndex || newIndex < 0) return;
            var chart = Report.Charts[chartId];
            Report.Charts.RemoveAt(chartId);
            Report.Charts.Insert(newIndex, chart);
            Report.Update();
            previousSchema = null; // Force chart to be re-generated with new configuration
            ShowTable();
        }

        private void MoveChartUp_Click(object sender, EventArgs e)
        {
            var mnu = sender as ToolStripMenuItem;
            if (mnu == null) return;
            var chartId = (int)mnu.Tag;
            RepositionChart(chartId, chartId - 1);
        }

        private void DeleteChart_Click(object sender, EventArgs e)
        {
            var mnu = sender as ToolStripMenuItem;
            if (mnu == null) return;
            var chartId = (int)mnu.Tag;
            if (chartId >= Report.Charts.Count) return;
            if (MessageBox.Show("Confirm chart deletion?", "Delete Chart", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            Report.Charts.RemoveAt(chartId);
            Report.Update();
            previousSchema = null; // Force chart to be re-generated with new configuration
            ShowTable();
        }

        private async void ConfigureChart_Click(object sender, EventArgs e)
        {
            var mnu = sender as ToolStripMenuItem;
            if (mnu == null) return;
            var chartId = (int)mnu.Tag;
            if (chartId >= Report.Charts.Count) return;
            if (!await ConfigureChartAsync(chartId)) return;
            Report.Update();
            previousSchema = null; // Force chart to be re-generated with new configuration
            ShowTable();
        }

        /// <summary>
        /// Shows the dialog to change a chart of the report, or to add one where there's no <paramref name="chartId"/>.  Returns false
        /// if it was cancelled.  The report isn't saved.
        /// </summary>
        private async Task<bool> ConfigureChartAsync(int? chartId = null)
        {
            if (Report?.CustomReportResults == null || reportDS == null) return false;
            var existing = chartId.HasValue ? Report.Charts[chartId.Value] : null;
            using var frm = new ConfigureChart()
            {
                Tables = reportDS.Tables.Cast<DataTable>().ToList(),
                TableNames = Report.CustomReportResults.ToDictionary(r => r.Key, r => r.Value.ResultName),
                IsEdit = existing != null,
                Config = existing?.Config,
                TableIndex = existing?.TableIndex ?? 0,
                // Not an option in the dialog, so kept as it is
                MaxSeries = (existing?.Config as ChartConfiguration)?.MaxSeries,
                Overlays = existing?.Overlays?
                    .Where(o => o?.Overlay != null && o.TableIndex >= 0 && o.TableIndex < reportDS.Tables.Count)
                    .Select(o => new ChartOverlayData(o.Overlay, reportDS.Tables[o.TableIndex]))
                    .ToList()
            };
            await frm.ShowDialogAsync();
            if (frm.DialogResult != DialogResult.OK) return false;

            // The dialog doesn't edit the overlays, so they're kept as they are
            var chart = new CustomReportChart() { Config = frm.Config, TableIndex = frm.TableIndex, Overlays = existing?.Overlays };
            if (existing == null)
            {
                Report.Charts.Add(chart);
            }
            else
            {
                Report.Charts[chartId.Value] = chart;
            }
            return true;
        }

        private void SetChartTableLayout()
        {
            splitTablesCharts.Orientation = Report.ChartLocation is CustomReport.ChartLocations.Top or CustomReport.ChartLocations.Bottom ? Orientation.Horizontal : Orientation.Vertical;
            splitTablesCharts.SplitterDistance =
                Report.ChartLocation switch
                {
                    CustomReport.ChartLocations.Top => (int)(this.Height * Report.ChartSplitPercentage),
                    CustomReport.ChartLocations.Bottom => (int)(this.Height * (1 - Report.ChartSplitPercentage)),
                    CustomReport.ChartLocations.Right => (int)(this.Width * (1 - Report.ChartSplitPercentage)),
                    CustomReport.ChartLocations.Left => (int)(this.Width * Report.ChartSplitPercentage),
                    _ => splitTablesCharts.SplitterDistance
                };
        }

        private double GetCurrentChartSplitPercentage()
        {
            return Report.ChartLocation switch
            {
                CustomReport.ChartLocations.Top => (double)splitTablesCharts.SplitterDistance / this.Height,
                CustomReport.ChartLocations.Bottom => 1 - ((double)splitTablesCharts.SplitterDistance / this.Height),
                CustomReport.ChartLocations.Right => 1 - ((double)splitTablesCharts.SplitterDistance / this.Width),
                CustomReport.ChartLocations.Left => (double)splitTablesCharts.SplitterDistance / this.Width,
                _ => Report.ChartSplitPercentage
            };
        }

        protected void ShowTable()
        {
            var hasData = reportDS != null && reportDS.Tables.Count > 0;
            var hasCharts = Report?.Charts != null && Report.Charts.Count > 0;

            // If there's no data and no charts to render, nothing to show
            if (!hasData && !hasCharts) return;

            SetChartTableLayout();
            // Which charts are shown is part of it: the same results with a chart left out are a different layout
            var currentSchema = (reportDS?.GetXmlSchema() ?? string.Empty) + "\n" + Report.Serialize()
                                + "\n" + string.Concat(Report.Charts?.Select(c => IsChartShown(c) ? '1' : '0') ?? Enumerable.Empty<char>());
            // A view that swaps in another report and refreshes (e.g. DB Options' Summary/Detail) is navigating, not
            // refreshing: the grids are rebuilt without the previous report's filters.
            var sameReport = ReferenceEquals(gridsReport, Report);
            if (currentSchema == previousSchema && sameReport)
            {
                // The grids keep their DataView filters, so the filters the user added survive the refresh
                LoadResultsIntoExistingGrids();
                OnPostGridRefresh();
                return;
            }

            const int minDataGridViewHeight = 100; // Minimum height for a DataGridView
            var parentPanel = TablePanel;
            // A refresh that rebuilds the grids (results returned in a different shape, another result set picked,
            // the report edited) keeps the filters the grids had.  Navigating clears the grids first or changes the
            // report, so a new context, drill-down or report starts from its own filters.
            var previousFilters = sameReport ? CaptureGridFilters() : new Dictionary<int, string>();
            ClearResults();
            List<Panel> panels = new();
            GetChartPanels();
            UpdateMinimumChartHeight();
            // Show toggle controls only when charts exist AND there is dataset/table data to toggle
            var showToggles = Charts.Count > 0 && hasData;
            tsToggleGrids.Visible = showToggles;
            tsToggleCharts.Visible = showToggles;
            splitToggle1.Visible = showToggles;
            splitToggle2.Visible = showToggles;
            var hasGridToolbar = hasData && (reportDS.Tables.Count > 1 || Charts.Count > 0);
            tsCols.Visible = hasData && !hasGridToolbar;
            tsScriptResults.Visible = hasData;
            tsExcel.Visible = hasData;
            tsCopy.Visible = hasData && !hasGridToolbar;
            tsClearFilter.Visible = hasData && !hasGridToolbar;
            saveSystemChartStateToolStripMenuItem.Visible = Charts.Any(c => c.Tag is CustomReportChart crc && crc.Metric != null);
            SetChartPanelCollapsed(Charts.Count == 0 || !Report.ChartVisible);

            // Determine result tables to show (may be empty for system-only reports)
            var resultIndexes = !hasData ? Array.Empty<int>()
                : ShowAllResults ? ResultsShownWithAll()
                : new[] { cboResults.SelectedIndex };
            var tables = resultIndexes.Select(index => reportDS.Tables[index]).ToArray();
            // Shared between the grids shown, up to 3.  Clamped to avoid divide by zero when there are none (system-only chart reports)
            var maxDataGridViewHeight = Math.Max(300, this.Height / Math.Clamp(tables.Length, 1, 3));
            // With multiple result sets the panels are stacked (Dock=Top). In a scrollable report the container
            // scrolls so result sets keep a usable height and overflow scrolls off-screen rather than being
            // squashed to fit; in a single-page report the result sets are fitted into the available height.
            // A single result set always fills the panel.
            parentPanel.AutoScroll = tables.Length > 1 && !Report.SinglePageLayout;
            tsToggleSinglePage.Visible = tables.Length > 1;
            tsToggleSinglePage.Checked = Report.SinglePageLayout;
            foreach (var i in resultIndexes)
            {
                var table = reportDS.Tables[i];
                var pnl = new Panel()
                {
                    Dock = tables.Length == 1 ? DockStyle.Fill : DockStyle.Top, // Dock to the top of the panel
                    Tag = i,
                    Padding = new Padding(0, 0, 0, 5),
                    Width = parentPanel.Width, // Needed to ensure custom auto sizing works correctly which takes into account the width of the grid (otherwise we would need control adding to parent panel before data binding)
                };
                var dgv = new DBADashDataGridView()
                {
                    AutoGenerateColumns = false,
                    DataSource = new DataView(table),
                    ReadOnly = true,
                    Dock = DockStyle.Fill,
                    Padding = new Padding(0, 0, 0, 30),
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    AllowUserToOrderColumns = true,
                    ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                    RowHeadersVisible = false,
                    ResultSetID = i,
                    ResultSetName = Report.CustomReportResults[i].ResultName,
                    Width = parentPanel.Width, // Needed to ensure custom auto sizing works correctly which takes into account the width of the grid (otherwise we would need control adding to parent panel before data binding)
                };
                dgv.RowsAdded += Dgv_RowsAdded;
                dgv.CellContentClick += Dgv_CellContentClick;
                if (tables.Length > 1)
                {
                    pnl.MouseDown += DataGridPanel_MouseDown;
                    pnl.MouseMove += DataGridPanel_MouseMove;
                    pnl.MouseUp += DataGridPanel_MouseUp;
                    pnl.MouseLeave += DataGridPanel_MouseLeave;
                }

                var customReportResults = Report.CustomReportResults[i];
                dgv.AddColumns(table, customReportResults);
                dgv.SetDataBars(customReportResults.SessionDataBars?.Select(kvp => KeyValuePair.Create(kvp.Key, kvp.Value.Clone()))
                                ?? customReportResults.Columns.Where(kvp => kvp.Value.DataBar != null)
                                    .Select(kvp => KeyValuePair.Create(kvp.Key, kvp.Value.DataBar.Clone())));
                dgv.DataBarChanged += Dgv_DataBarChanged;
                dgv.DataBindingComplete += Dgv_DataBindingComplete;

                if (Report.CanEditReport) // Add context menu items for editing
                {
                    AddContextMenuItemsForEditing(dgv);
                }
                dgv.ApplyTheme();
                // Adjust height based on row count, with a maximum limit.  Allow for column height being adjusted from default.
                var rowsHeight = ((dgv.RowTemplate.Height) * table.Rows.Count) + dgv.Padding.Top + dgv.Padding.Bottom + (dgv.ColumnHeadersHeight * 3) + pnl.Padding.Top + pnl.Padding.Bottom;
                pnl.Height = Math.Max(Math.Min(rowsHeight, maxDataGridViewHeight), minDataGridViewHeight);

                Grids.Add(dgv);
                panels.Add(pnl);

                if (hasGridToolbar)
                {
                    var ts = new ToolStrip() { Dock = DockStyle.Top };
                    var maximizeButton = new ToolStripButton("+", null, Maximize_Click)
                    {
                        Alignment = ToolStripItemAlignment.Right,
                        DisplayStyle = ToolStripItemDisplayStyle.Text,
                        Tag = i,
                    };
                    ts.Items.Add(maximizeButton);
                    ts.Items.Add(new ToolStripLabel(Report.CustomReportResults[i].ResultName)
                    {
                        Alignment = ToolStripItemAlignment.Right,
                        Font = new Font(this.Font, FontStyle.Bold),
                        Name = ResultSetLabelControlName
                    });
                    ts.Items.Add(new ToolStripButton("Columns", Properties.Resources.Column_16x, Columns_Click)
                    {
                        Alignment = ToolStripItemAlignment.Left,
                        DisplayStyle = ToolStripItemDisplayStyle.Image,
                        Tag = i
                    });
                    ts.Items.Add(new ToolStripButton("Copy", Properties.Resources.ASX_Copy_blue_16x, Copy_Click)
                    {
                        Alignment = ToolStripItemAlignment.Left,
                        DisplayStyle = ToolStripItemDisplayStyle.Image,
                        Tag = i
                    });
                    var clearFilterMenuItem =
                        new ToolStripButton("Clear Filter", Properties.Resources.Eraser_16x, ClearFilter_Click)
                        {
                            Alignment = ToolStripItemAlignment.Left,
                            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                            Enabled = false,
                            Tag = i
                        };
                    ts.Items.Add(clearFilterMenuItem);
                    if (Report.CanEditReport)
                        ts.Items.Add(
                            new ToolStripButton("Rename", Properties.Resources.Rename_16x, RenameResultSet_Click)
                            {
                                Alignment = ToolStripItemAlignment.Right,
                                DisplayStyle = ToolStripItemDisplayStyle.Image,
                                Tag = i
                            });
                    ts.ApplyTheme();
                    pnl.Controls.AddRange(new Control[] { dgv, ts });
                    EventHandler gridFilterHandler = (sender, e) =>
                    {
                        clearFilterMenuItem.Enabled = !string.IsNullOrEmpty(dgv.RowFilter);
                        clearFilterMenuItem.Font = new Font(clearFilterMenuItem.Font, clearFilterMenuItem.Enabled ? FontStyle.Bold : FontStyle.Regular);
                        UpdateClearFilter();
                    };
                    dgv.GridFilterChanged += gridFilterHandler;
                    gridFilterHandlers[dgv] = gridFilterHandler;
                }
                else
                {
                    pnl.Controls.Add(dgv);
                    EventHandler gridFilterHandler = (sender, e) => { UpdateClearFilter(); };
                    dgv.GridFilterChanged += gridFilterHandler;
                    gridFilterHandlers[dgv] = gridFilterHandler;
                }
            }
            parentPanel.Controls.AddRange(panels.OrderByDescending(p => (int)p.Tag!).Cast<Control>().ToArray());
            ApplyInitialGridFilters(previousFilters);
            gridsReport = Report;
            OnPostGridRefresh();
            previousSchema = currentSchema;
        }

        private void UpdateClearFilter()
        {
            tsClearFilter.Enabled = Grids.Any(g => (g.DataSource as DataView)?.RowFilter != string.Empty);
            tsClearFilter.Font = new Font(tsClearFilter.Font, tsClearFilter.Enabled ? FontStyle.Bold : FontStyle.Regular);
        }

        private void ClearFilter_Click(object sender, EventArgs e)
        {
            var dgv = GetAssociatedGrid(sender);
            dgv.SetFilter(string.Empty);
        }

        private void AddContextMenuItemsForEditing(DBADashDataGridView dgv)
        {
            AddCellContextMenuItemsForEditing(dgv);
            AddColumnContextMenuItemsForEditing(dgv);
        }

        private void AddCellContextMenuItemsForEditing(DBADashDataGridView dgv)
        {
            var editReport = new ToolStripMenuItem("Edit Report", Properties.Resources.VBReport_16x);
            var highlight = new ToolStripMenuItem("Highlight Cell Value", Properties.Resources.HighlightHS);
            highlight.Click += (sender, e) => SetCellHighlightingRules(dgv);
            editReport.DropDownItems.Add(highlight);
            dgv.CellContextMenu.Items.Add(editReport);
        }

        private void AddColumnContextMenuItemsForEditing(DBADashDataGridView dgv)
        {
            var editReport = new ToolStripMenuItem("Edit Report", Properties.Resources.VBReport_16x) { Name = "EditReport" };

            var renameColumnMenuItem = new ToolStripMenuItem("Rename Column", Properties.Resources.Rename_16x);
            var setTooltipMenuItem = new ToolStripMenuItem("Set Column Tooltip", Properties.Resources.EditTooltip_16x);
            var setFormatStringMenuItem =
                new ToolStripMenuItem("Set Format String", Properties.Resources.Percentage_16x);
            var addLink = new ToolStripMenuItem("Add Link", Properties.Resources.WebURL_16x);
            var rules = new ToolStripMenuItem("Highlighting Rules", Properties.Resources.HighlightHS);
            var dataBar = new ToolStripMenuItem("Data Bar") { ToolTipText = "Save a data bar for the column with the report" };
            var convertLocalMenuItem = new ToolStripMenuItem("Convert to local timezone") { Checked = true, CheckOnClick = true, Name = "ConvertLocal" };
            renameColumnMenuItem.Click += (sender, e) => RenameColumnMenuItem_Click(dgv);
            setTooltipMenuItem.Click += (sender, e) => SetColumnTooltip_Click(dgv);
            convertLocalMenuItem.Click += (sender, e) => ConvertLocalMenuItem_Click(sender, dgv);
            setFormatStringMenuItem.Click += (sender, e) => SetFormatStringMenuItem_Click(dgv);
            addLink.Click += (sender, e) => AddLink_Click(dgv);
            rules.Click += (sender, e) => SetCellHighlightingRules(dgv);
            dataBar.Click += (sender, e) => SetDataBar_Click(dgv);
            dgv.SaveDataBars = () => SaveDataBars_Click(dgv); // Save Data Bars on the grid's own Data Bar menu

            editReport.DropDownItems.AddRange(new ToolStripItem[]
            {
                renameColumnMenuItem,
                setTooltipMenuItem,
                convertLocalMenuItem,
                setFormatStringMenuItem,
                addLink,
                rules,
                dataBar
            });

            dgv.ColumnContextMenu.Items.Add(editReport);
            dgv.ColumnContextMenuOpening += (sender, args) =>
            {
                if (args.ColumnIndex < 0) return;
                convertLocalMenuItem.Checked = dgv.Columns[args.ColumnIndex].ValueType == typeof(DateTime) &&
                                       !Report.CustomReportResults[dgv.ResultSetID].DoNotConvertToLocalTimeZone.Contains(dgv.Columns[args.ColumnIndex].DataPropertyName);
                convertLocalMenuItem.Visible = dgv.Columns[args.ColumnIndex].ValueType == typeof(DateTime);
                dataBar.Visible = dgv.Columns[args.ColumnIndex].ValueType?.IsNumericType() == true;
            };
        }

        /// <summary>
        /// Save a data bar for the clicked column with the report.  Starts from the bar showing in the grid, so one
        /// tried out from the grid's own Data Bar menu can be kept.
        /// </summary>
        private void SetDataBar_Click(DBADashDataGridView dgv)
        {
            if (dgv == null || dgv.ClickedColumnIndex < 0) return;
            try
            {
                var customReportResult = Report.CustomReportResults[dgv.ResultSetID];
                var column = dgv.Columns[dgv.ClickedColumnIndex];
                var key = DBADashDataGridView.DataBarKey(column);
                var colInfo = GetColumnMetadata(customReportResult, key);

                using var frm = new DataBarConfig(column.HeaderText, (dgv.DataBars.GetValueOrDefault(key) ?? colInfo.DataBar)?.Clone());
                if (frm.ShowDialog(this) != DialogResult.OK) return;

                colInfo.DataBar = frm.Settings;
                customReportResult.SessionDataBars?.Remove(key);
                if (frm.Settings != null) customReportResult.SessionDataBars?.Add(key, frm.Settings.Clone());
                dgv.SetDataBar(key, frm.Settings?.Clone());
                Report.Update();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error setting data bar");
            }
        }

        /// <summary>
        /// Make the data bars showing in the grid the ones saved with the report - including taking away a saved bar
        /// that was removed from the grid - so bars tried out from the grid's own menu, or copied to every column,
        /// can be kept in one go.
        /// </summary>
        private void SaveDataBars_Click(DBADashDataGridView dgv)
        {
            if (dgv == null) return;
            try
            {
                var result = Report.CustomReportResults[dgv.ResultSetID];
                foreach (DataGridViewColumn column in dgv.Columns)
                {
                    var key = DBADashDataGridView.DataBarKey(column);
                    var dataBar = dgv.DataBars.GetValueOrDefault(key);
                    if (dataBar == null && !result.Columns.ContainsKey(key)) continue; // Nothing to save, and no need to add metadata for the column
                    GetColumnMetadata(result, key).DataBar = dataBar?.Clone();
                }
                result.SessionDataBars = null; // What's saved is now what's showing
                Report.Update();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving data bars");
            }
        }

        /// <summary>
        /// A data bar added or changed from the grid's own menu lasts while the report is open.  Edit Report >
        /// Data Bar, or Save Data Bars on the grid's Data Bar menu, keeps it with the report.
        /// </summary>
        private void Dgv_DataBarChanged(object sender, string key)
        {
            if (sender is not DBADashDataGridView dgv) return;
            if (!Report.CustomReportResults.TryGetValue(dgv.ResultSetID, out var customReportResult)) return;
            customReportResult.SessionDataBars = dgv.DataBars.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        }

        private void Maximize_Click(object sender, EventArgs e)
        {
            savedAutoScroll = TablePanel.AutoScroll;
            TablePanel.SuspendLayout();
            TablePanel.AutoScroll = false;
            TablePanel.AutoScrollPosition = Point.Empty;
            foreach (var panel in chartLayout.Controls.OfType<Panel>().Union(TablePanel.Controls.OfType<Panel>()))
            {
                var ts = panel.Controls.OfType<ToolStrip>().FirstOrDefault();
                if (ts != null && ts.Items.Cast<object>().Any(itm => itm == sender))
                {
                    savedPanelState[panel] = (panel.Dock, panel.Height);
                    panel.Dock = DockStyle.Fill;
                    ts.Items[0].Text = "-";
                    ts.Items[0].Click -= Maximize_Click;
                    ts.Items[0].Click += Minimize_Click;
                    // Collapse the opposite panel so the selected panel fills the view
                    if (chartLayout.Controls.Contains(panel))
                    {
                        SetTablePanelCollapsed(true);
                        SetChartPanelCollapsed(false);
                    }
                    else
                    {
                        SetChartPanelCollapsed(true);
                        SetTablePanelCollapsed(false);
                    }
                }
                else
                {
                    panel.Visible = false;
                }
            }
            TablePanel.ResumeLayout(true);
        }

        private void Minimize_Click(object sender, EventArgs e)
        {
            foreach (var panel in chartLayout.Controls.OfType<Panel>().Union(TablePanel.Controls.OfType<Panel>()))
            {
                var ts = panel.Controls.OfType<ToolStrip>().FirstOrDefault();
                if (ts != null && ts.Items.Cast<object>().Any(itm => itm == sender))
                {
                    if (savedPanelState.TryGetValue(panel, out var saved))
                    {
                        panel.Dock = saved.Dock;
                        panel.Height = saved.Height;
                        savedPanelState.Remove(panel);
                    }
                    else
                    {
                        panel.Dock = DockStyle.Top;
                    }
                    ts.Items[0].Text = "+";
                    ts.Items[0].Click -= Minimize_Click;
                    ts.Items[0].Click += Maximize_Click;
                }
                else
                {
                    panel.Visible = true;
                }
            }
            SetChartPanelCollapsed(Charts.Count == 0);
            SetTablePanelCollapsed(false);
            TablePanel.AutoScroll = savedAutoScroll;
            ResizeResultPanels();
        }

        protected virtual void OnPostGridRefresh()
        {
            UpdateClearFilter();
            UpdateBackButtonVisibility();
            PostGridRefresh?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The filter each grid has, by result set, so it can be put back when the grids are rebuilt.  A grid with no
        /// filter is included (as an empty string) so a drill-down filter the user cleared isn't applied again.
        /// </summary>
        private Dictionary<int, string> CaptureGridFilters()
        {
            var filters = new Dictionary<int, string>();
            foreach (var grid in Grids.Where(g => !g.IsDisposed))
            {
                filters.TryAdd(grid.ResultSetID, grid.RowFilter ?? string.Empty);
            }
            return filters;
        }

        /// <summary>
        /// Filters newly built grids: a grid that was showing before the rebuild gets back the filter it had (which
        /// includes any drill-down filter, unless the user cleared it).  A grid that wasn't showing starts from its
        /// drill-down filter.  The grids are kept as they are between refreshes that don't rebuild them.
        /// </summary>
        private void ApplyInitialGridFilters(Dictionary<int, string> previousFilters)
        {
            foreach (var grid in Grids)
            {
                if (previousFilters.TryGetValue(grid.ResultSetID, out var previous))
                {
                    // Quietly dropped when it no longer applies, e.g. a column it names was renamed
                    if (!string.IsNullOrEmpty(previous) && !grid.TrySetFilter(previous))
                    {
                        Debug.WriteLine($"Grid filter for result set {grid.ResultSetID} no longer applies: {previous}");
                    }
                }
                else if (DrillDownGridFilters?.TryGetValue(grid.ResultSetID, out var drillDown) == true && !string.IsNullOrEmpty(drillDown))
                {
                    grid.SetFilter(drillDown);
                }
            }
        }

        private void RenameResultSet_Click(object sender, EventArgs e)
        {
            var dgv = GetAssociatedGrid(sender);
            if (dgv == null) return;
            var name = dgv.ResultSetName;
            if (CommonShared.ShowInputDialog(ref name, "Enter name") != DialogResult.OK) return;
            Report.CustomReportResults[dgv.ResultSetID].ResultName = name;
            suppressCboResultsIndexChanged = true;
            cboResults.Items[dgv.ResultSetID] = name;
            dgv.ResultSetName = name;

            if (sender is ToolStripItem tsRename)
            {
                var tsLabel = tsRename.Owner?.Items.OfType<ToolStripLabel>().Where(lbl => lbl.Name == ResultSetLabelControlName)
                    ?.FirstOrDefault();
                if (tsLabel != null) tsLabel.Text = name;
            }

            suppressCboResultsIndexChanged = false;
            Report.Update();
            ShowTable();
        }

        private DBADashDataGridView GetAssociatedGrid(object sender)
        {
            switch (Grids.Count)
            {
                case 0:
                    return null;

                case 1:
                    return Grids[0];
            }

            if (sender is not ToolStripButton tsb || tsb.Tag == null) return Grids[0];
            var resultSetID = (int)tsb.Tag;
            return Grids.FirstOrDefault(d => d.ResultSetID == resultSetID);
        }

        private void Copy_Click(object sender, EventArgs e)
        {
            var dgv = GetAssociatedGrid(sender);
            Common.CopyDataGridViewToClipboard(dgv);
        }

        private void Columns_Click(object sender, EventArgs e)
        {
            var dgv = GetAssociatedGrid(sender);
            dgv?.PromptColumnSelection();
        }

        #region DataGridPanelResizing

        private bool isResizing = false;
        private int initialResizeY;
        private Control resizingControl;

        private void DataGridPanel_MouseLeave(object sender, EventArgs e)
        {
            if (!isResizing) // Only reset the cursor if we're not currently resizing
            {
                ((Control)sender).Cursor = Cursors.Default;
            }
        }

        private void DataGridPanel_MouseDown(object sender, MouseEventArgs e)
        {
            // Start resizing if the mouse is near the edge of the panel
            if (e.Y < ((Control)sender).Height - 10) return;
            isResizing = true;
            initialResizeY = e.Y;
            resizingControl = (Control)sender;
            resizingControl.Cursor = Cursors.SizeNS; // Change cursor to resizing cursor
        }

        private void DataGridPanel_MouseMove(object sender, MouseEventArgs e)
        {
            if (isResizing && resizingControl != null)
            {
                // Calculate the new height
                var newHeight = resizingControl.Height + (e.Y - initialResizeY);
                if (newHeight <= 100) return; // Minimum height constraint
                resizingControl.Height = newHeight;
                initialResizeY = e.Y;
            }
            else if (e.Y >= ((Control)sender).Height - 10)
            {
                // Change cursor to indicate resizable area
                ((Control)sender).Cursor = Cursors.SizeNS;
            }
            else
            {
                // Change cursor back to default
                ((Control)sender).Cursor = Cursors.Default;
            }
        }

        private void DataGridPanel_MouseUp(object sender, MouseEventArgs e)
        {
            if (!isResizing) return;
            isResizing = false;
            resizingControl.Cursor = Cursors.Default; // Reset cursor
            resizingControl = null;
        }

        #endregion DataGridPanelResizing

        private void SetColumnLayout(DBADashDataGridView dgv)
        {
            if (Report.CustomReportResults.TryGetValue(dgv.ResultSetID, out var value) && value.ColumnLayout.Count > 0)
            {
                dgv.LoadColumnLayout(value.ColumnLayout);
                if (value.ColumnLayout.All(col => col.Value.Width == 0))
                {
                    dgv.ReplaceSpaceWithNewLineInHeaderTextToImproveColumnAutoSizing();
                    dgv.AutoResizeColumnsWithMaxColumnWidthWhenDisplayed();
                }
            }
            else
            {
                dgv.ReplaceSpaceWithNewLineInHeaderTextToImproveColumnAutoSizing();
                // Bound before its rows are displayed when the report first loads, so sized again once they are
                dgv.AutoResizeColumnsWithMaxColumnWidthWhenDisplayed();
            }
        }

        private void Dgv_DataBindingComplete(object sender, DataGridViewBindingCompleteEventArgs e)
        {
            if (sender is not DBADashDataGridView dgv) return;
            SetColumnLayout(dgv);
            dgv.DataBindingComplete -= Dgv_DataBindingComplete;
            // For stacked (multi result set) layouts, size each panel to its natural content height now that the
            // column headers and rows have been measured. A single result set is docked Fill and left untouched.
            if (dgv.Parent is Panel { Dock: DockStyle.Top })
            {
                ResizeResultPanels();
            }
        }

        private const int MinResultPanelHeight = 100;

        /// <summary>
        /// Sizes the stacked result-set panels.
        /// Scrollable report: each panel takes its full natural content height (header + all rows) so every row is
        /// shown without an internal grid scrollbar; the final panel grows to fill any gap and the container
        /// (AutoScroll) scrolls when the combined height exceeds the visible area.
        /// Single-page report: the panels are fitted into the available height, sharing it fairly so a small
        /// result set keeps its natural height while larger ones absorb the shortfall and scroll internally.
        /// </summary>
        private void ResizeResultPanels()
        {
            var parent = TablePanel;
            var panels = parent.Controls.OfType<Panel>()
                .Where(p => p.Tag is int && p.Dock == DockStyle.Top && p.Visible)
                .OrderBy(p => (int)p.Tag!)
                .ToList();
            if (panels.Count == 0) return;

            var viewport = parent.ClientSize.Height;
            var naturals = panels.Select(NaturalPanelHeight).ToList();

            if (Report?.SinglePageLayout == true)
            {
                var heights = AllocateFairHeights(naturals, viewport);
                for (var i = 0; i < panels.Count; i++) panels[i].Height = heights[i];
                return;
            }

            var total = 0;
            for (var i = 0; i < panels.Count; i++)
            {
                panels[i].Height = naturals[i];
                total += naturals[i];
            }
            // Consume any remaining space so the final result set doesn't leave an empty gap below it.
            if (total < viewport)
            {
                panels[^1].Height += viewport - total;
            }
        }

        /// <summary>
        /// Distributes <paramref name="viewport"/> pixels across result-set panels using max-min fair sharing:
        /// a panel whose natural height is no larger than its fair share keeps its natural height, and the space
        /// it leaves is shared among the larger panels (which then scroll internally). The result always sums to
        /// the viewport so the panels exactly fill a single page with no squashed gap at the bottom.
        /// </summary>
        private static int[] AllocateFairHeights(IReadOnlyList<int> naturals, int viewport)
        {
            var n = naturals.Count;
            var heights = new int[n];
            if (n == 0) return heights;
            if (viewport <= 0) // Not laid out yet - fall back to natural heights.
            {
                for (var i = 0; i < n; i++) heights[i] = naturals[i];
                return heights;
            }

            var settled = new bool[n];
            var remaining = viewport;
            var unsettled = n;
            bool progress;
            do
            {
                progress = false;
                var share = remaining / Math.Max(unsettled, 1);
                for (var i = 0; i < n; i++)
                {
                    if (settled[i] || naturals[i] > share) continue;
                    heights[i] = naturals[i];
                    remaining -= naturals[i];
                    settled[i] = true;
                    unsettled--;
                    progress = true;
                }
            } while (progress && unsettled > 0);

            if (unsettled == 0)
            {
                // Everything fits within its share - give any leftover to the last panel so the page is filled.
                if (remaining > 0) heights[n - 1] += remaining;
            }
            else
            {
                // The remaining (larger) panels split what's left equally and scroll internally.
                var share = remaining / unsettled;
                var rem = remaining - (share * unsettled);
                for (var i = 0; i < n; i++)
                {
                    if (settled[i]) continue;
                    heights[i] = share + (rem-- > 0 ? 1 : 0);
                }
            }
            return heights;
        }

        private int NaturalPanelHeight(Panel pnl)
        {
            var grid = pnl.Controls.OfType<DBADashDataGridView>().FirstOrDefault();
            if (grid == null) return MinResultPanelHeight;
            var toolStripHeight = pnl.Controls.OfType<ToolStrip>().FirstOrDefault()?.Height ?? 0;
            // GridBorderAllowance covers the grid's own border (and a little rounding headroom) on top of the
            // horizontal scrollbar allowance. Without it a wide grid that shows a horizontal scrollbar consumes
            // the full scrollbar allowance, leaving the border uncovered and forcing a (spurious) vertical
            // scrollbar too - a nested "double scroll" inside the already-scrollable container.
            const int GridBorderAllowance = 6;
            var content = grid.ColumnHeadersHeight
                          + GridRowsHeight(grid)
                          + grid.Padding.Top + grid.Padding.Bottom
                          + pnl.Padding.Top + pnl.Padding.Bottom
                          + toolStripHeight
                          + SystemInformation.HorizontalScrollBarHeight // room for a horizontal scrollbar on wide grids
                          + GridBorderAllowance;
            return Math.Max(MinResultPanelHeight, content);
        }

        /// <summary>
        /// Returns the summed height of the grid's rows, cached against the row count so frequent resize events
        /// don't re-walk every row (<see cref="DataGridViewRowCollection.GetRowsHeight"/> is O(rowCount)).
        /// </summary>
        private int GridRowsHeight(DBADashDataGridView grid)
        {
            var rowCount = grid.Rows.Count;
            if (rowsHeightCache.TryGetValue(grid, out var cached) && cached.RowCount == rowCount)
            {
                return cached.RowsHeight;
            }
            var rowsHeight = grid.Rows.GetRowsHeight(DataGridViewElementStates.Visible);
            rowsHeightCache[grid] = (rowCount, rowsHeight);
            return rowsHeight;
        }

        /// <summary>
        /// Run the query to get the data for the user custom report
        /// </summary>
        /// <returns></returns>
        protected virtual async Task<DataSet> GetReportDataAsync(CancellationToken cancellationToken)
        {
            // If no procedure is configured for this report (system-only charts), don't attempt to execute a stored procedure
            if (string.IsNullOrWhiteSpace(Report?.QualifiedProcedureName))
            {
                return new DataSet();
            }

            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand(Report.QualifiedProcedureName, cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Config.DefaultCommandTimeout };
            using var da = new SqlDataAdapter(cmd);
            var infoMessages = new List<string>();
            if (Report.ShowInfoMessages)
            {
                // The procedure's own messages only - PRINT is 0 and an ad hoc RAISERROR 50000.  The engine's
                // warnings come through the same event, and "Null value is eliminated by an aggregate" is not a
                // note for anyone reading the report.
                cn.InfoMessage += (_, e) => infoMessages.AddRange(e.Errors.Cast<SqlError>()
                    .Where(err => err.Number is 0 or 50000)
                    .Select(err => err.Message));
            }

            // Add system parameters unless they are overridden by user supplied parameters for drill down reports
            var pInstanceIDs = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@InstanceIDs", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pInstanceIDs != null)
            {
                var reportInstanceIDs = context.GetInstanceIDs(Report);
                // When a report is scoped to a subset of instances (e.g. SQL Patching excludes Azure SQL DB)
                // and none of the current context's instances apply, pass a non-existent InstanceID so the proc
                // returns no rows.  An empty @InstanceIDs table is treated as "all active instances" by the procs,
                // which would incorrectly widen the scope beyond the current context.
                if (reportInstanceIDs.Count == 0 && Report.HasVisibilityRules)
                {
                    reportInstanceIDs = new HashSet<int> { 0 };
                }
                pInstanceIDs.Param.Value = reportInstanceIDs.AsDataTable();
            }
            var pInstanceID = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@InstanceID", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pInstanceID != null)
            {
                pInstanceID.Param.Value = context.InstanceID > 0 ? context.InstanceID : DBNull.Value;
            }
            var pDatabaseID = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@DatabaseID", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pDatabaseID != null)
            {
                pDatabaseID.Param.Value = context.DatabaseID > 0 ? context.DatabaseID : DBNull.Value;
            }
            // Hidden instances are shown when a single instance is in context or the global ShowHidden preference is enabled.
            var pShowHidden = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@ShowHidden", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pShowHidden != null)
            {
                pShowHidden.Param.Value = context.InstanceIDs.Count == 1 || Common.ShowHidden;
            }
            var pFromDate = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@FromDate", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pFromDate != null)
            {
                pFromDate.Param.Value = tsDateRange != null ? tsDateRange.DateFromUtc : DateRange.FromUTC;
            }

            var pToDate = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@ToDate", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pToDate != null)
            {
                pToDate.Param.Value = tsDateRange != null ? tsDateRange.DateToUtc : DateRange.ToUTC;
            }

            var pObjectID = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals("@ObjectID", StringComparison.InvariantCultureIgnoreCase) && p.UseDefaultValue);
            if (pObjectID != null)
            {
                pObjectID.Param.Value = context.ObjectID > 0 ? context.ObjectID : DBNull.Value;
            }

            if (ContextIsObject)
            {
                var pObjectName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals("@ObjectName", StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pObjectName != null && !string.IsNullOrEmpty(context.ObjectName))
                {
                    pObjectName.Param.Value = context.ObjectName;
                    pObjectName.UseDefaultValue = false;
                }

                var pTableName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals("@TableName", StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pTableName != null && !string.IsNullOrEmpty(context.ObjectName) &&
                    context.Type == SQLTreeItem.TreeType.Table)
                {
                    pTableName.Param.Value = context.ObjectName;
                    pTableName.UseDefaultValue = false;
                }

                var pSchemaName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals("@SchemaName", StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pSchemaName != null && !string.IsNullOrEmpty(context.SchemaName))
                {
                    pSchemaName.Param.Value = context.SchemaName;
                    pSchemaName.UseDefaultValue = false;
                }
            }

            // Add user supplied parameters
            foreach (var p in customParams.Where(p => !p.UseDefaultValue || CustomReport.SystemParamNames.Contains(p.Param.ParameterName, StringComparer.OrdinalIgnoreCase)))
            {
                cmd.Parameters.Add(p.Param.Clone());
            }
            await using var registration = cancellationToken.Register(() =>
            {
                // ReSharper disable once AccessToDisposedClosure
                cmd.Cancel();
            });
            var ds = new ReportDataSet();
            try
            {
                da.Fill(ds);
                if (Report.ShowInsights)
                {
                    ds.Insights = TakeInsights(ds);
                }
                ConvertDateTimeColsToLocalTimeZone(ds);
            }
            finally
            {
                registration.Unregister();
            }
            if (infoMessages.Count > 0)
            {
                ds.InfoMessages = string.Join(Environment.NewLine, infoMessages);
            }
            return ds;
        }

        /// <summary>
        /// Whether the context is an object whose name the @ObjectName, @TableName and @SchemaName parameters can be
        /// filled from.  Not a database: its node carries the database's own ObjectID and the database name as its
        /// ObjectName, and passed as @ObjectName that filters a report down to nothing.
        /// </summary>
        private bool ContextIsObject =>
            context.ObjectID > 0 && context.Type is not (SQLTreeItem.TreeType.Database or SQLTreeItem.TreeType.AzureDatabase);

        public void SetContext(DBADashContext _context)
        {
            _ = SetContext(_context, null);
        }

        /// <summary>
        /// With <paramref name="forceRefresh"/>, reload the data if this view is already showing <paramref name="_context"/>.
        /// A drill-down replaces the view's context, so a drilled-in view is reset to <paramref name="_context"/> instead.
        /// </summary>
        public void SetContext(DBADashContext _context, bool forceRefresh)
        {
            if (forceRefresh && _context == this.context && AutoLoad)
            {
                RefreshData();
                return;
            }
            SetContext(_context);
        }

        public async Task SetContext(DBADashContext _context, List<CustomSqlParameter> sqlParams)
        {
            try
            {
                if (_context == this.context)
                {
                    // By default refresh is skipped unless context has changed.
                    if (Report.ForceRefreshWithoutContextChange && AutoLoad)
                    {
                        RefreshData();
                    }

                    return;
                }

                if (this.InvokeRequired)
                {
                    this.Invoke(new Action(() => _ = SetContext(_context, sqlParams)));
                    return;
                }

                cboResults.Visible = false;
                lblSelectResults.Visible = false;
                ResetTimer();
                if (IsMessageInProgress)
                {
                    await CancelProcessing();
                }

                ClearResults();
                // A child panel drills into a row of the results just cleared - it belongs to them, not to the view
                HideChildReport();
                IsMessageInProgress = false;
                CurrentMessageGroup = Guid.Empty;
                this.context = _context;
                // Only overwrite Report from context when not explicitly prevented by the host.
                if (!PreventReportOverwrite)
                {
                    Report = _context.Report ?? Report;
                }
                // Clear drill-down navigation state on tree navigation (not drill-down).
                // This prevents a stale back button when the user selects a different report
                // in the tree or navigates to a different level.
                if (sqlParams == null)
                {
                    ClearNavigationStack();
                }
                OnContextChanged(isDrillDown: sqlParams != null);
                customParams = sqlParams ?? Report.GetCustomSqlParameters();
                ShowDrillDownDatesInDateRange();
                SetContextParametersForDirectExecutionReport();
                EnsureStatusFilter();
                // Reset the filter on tree navigation only; drill-downs supply their own parameter state.
                // When refresh is suppressed (data already provided), restore filter state from params instead.
                if (SuppressRefresh)
                    RestoreStatusFilterFromParams();
                else if (sqlParams == null)
                    ResetStatusFilter();
                // When a status filter is shown it drives the @Include* parameters, so the generic params button is redundant.
                tsParams.Visible = Report.UserParams.Any() && Report.ShowStatusFilter != true && !Report.HideParametersButton;
                tsConfigure.Visible = Report.CanEditReport;
                moveToFolderToolStripMenuItem.Visible = CustomReports.CanOrganizeReports;
                // Visibility rules for system reports are set in code
                visibilityToolStripMenuItem.Visible = Report.GetType() == typeof(CustomReport) && Report.SupportsVisibilityRules;
                SetStatus(Report.Description, Report.Description, DBADashUser.SelectedTheme.ForegroundColor);
                lblDescription.Visible = !string.IsNullOrEmpty(Report.Description);
                if (Report.DeserializationException != null)
                {
                    MessageBox.Show(
                        "An error occurred deserializing the report. Preferences have been reset.\n" +
                        Report.DeserializationException.Message, "Warning", MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    Report.DeserializationException = null; // Display the message once
                }

                editPickersToolStripMenuItem.Enabled = Report.UserParams.Any();
                tsRefresh.Visible = Report is not DirectExecutionReport;
                tsExecute.Visible = Report is DirectExecutionReport;
                tsExecute.Enabled = Report is DirectExecutionReport rpt && _context.IsReportAllowed(rpt);
                associateCollectionToolStripMenuItem.Visible = Report is not DirectExecutionReport;
                lblURL.Text = Report.URL;
                lblURL.Visible = !string.IsNullOrEmpty(Report.URL);
                AddPickers();
                SetTriggerCollectionVisibility();
                UpdateSwitchReportButton();
                tsEmail.Visible = ScheduledReport.CanSchedule(Report);
                CheckChartLocation();
                SetTablePanelCollapsed(!Report.TableVisible);
                if (AutoLoad)
                {
                    RefreshData();
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error setting context");
            }
        }

        /// <summary>
        /// Called during SetContext after the new context is assigned but before parameters
        /// are built and data is refreshed. Override to reset report state (e.g., switch
        /// back to a default view) without incurring a wasted query.
        /// </summary>
        /// <param name="isDrillDown">True when the caller provided explicit parameters (e.g., drill-down navigation);
        /// false for tree navigation where the report should typically reset to its default view.</param>
        protected virtual void OnContextChanged(bool isDrillDown)
        {
        }

        /// <summary>
        /// Called at the start of every <see cref="RefreshData"/> before parameters are read and the
        /// query is executed. Override to write view-specific parameter values into <see cref="customParams"/>
        /// (for example, a custom status filter). Default implementation does nothing.
        /// </summary>
        protected virtual void OnBeforeRefresh()
        {
        }

        /// <summary>
        /// Raised at the start of every <see cref="RefreshData"/>, after <see cref="OnBeforeRefresh"/>.  The equivalent hook
        /// for a control that hosts this view rather than deriving from it - set parameter values with
        /// <see cref="SetParameterValue"/>.
        /// </summary>
        public event EventHandler BeforeRefresh;

        /// <summary>
        /// Sets a report parameter's value so it's used instead of the procedure's default.  Does nothing if the report
        /// doesn't have the parameter.
        ///
        /// <para>Copy on write: a new list is published rather than an element replaced, because a refresh already in
        /// flight enumerates <see cref="customParams"/> on a background task (see <see cref="RefreshDataRepository"/>) and
        /// changing the list under it would fail that enumeration.  The parameter is cloned rather than mutated, so it keeps
        /// its metadata and a navigation state captured earlier keeps its original value.</para>
        /// </summary>
        public void SetParameterValue(string parameterName, object value)
        {
            var current = customParams;
            var idx = current.FindIndex(p =>
                p.Param.ParameterName.Equals(parameterName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            var param = (SqlParameter)((ICloneable)current[idx].Param).Clone();
            param.Value = value ?? DBNull.Value;
            customParams = new List<CustomSqlParameter>(current)
            {
                [idx] = new CustomSqlParameter { Param = param, UseDefaultValue = false }
            };
        }

        #region Status filter

        private StatusFilterToolStrip statusFilter;

        /// <summary>
        /// The shared status filter created when <see cref="CustomReport.ShowStatusFilter"/> is set.  Exposed so a
        /// derived view (or a drill-down link) can adjust the selection - for example showing all statuses when
        /// drilling into a single instance.  Null when the current report does not use a status filter.
        /// </summary>
        protected StatusFilterToolStrip StatusFilter => statusFilter;

        /// <summary>
        /// Creates the status filter on first use and toggles its visibility (and that of the redundant generic
        /// Parameters button) to match the current report.  Called from SetContext so it tracks report changes,
        /// including drill-downs that swap to a report without a status filter.
        /// </summary>
        private void EnsureStatusFilter()
        {
            var show = Report?.ShowStatusFilter == true;
            if (show && statusFilter == null)
            {
                statusFilter = new StatusFilterToolStrip
                {
                    Name = "tsStatusFilter",
                    AcknowledgedVisible = ReportHasParam("@IncludeACK")
                };
                // StatusFilterToolStrip forces its own icon (FilterCircle), but only when the Image setter runs.
                statusFilter.Image = Properties.Resources.FilterCircle_16x_Colors;
                statusFilter.UserChangedStatusFilter += (_, _) =>
                {
                    if (context != null) RefreshData();
                };
                // Insert just after the Parameters button so the filter sits at the start of the toolbar.
                var insertAt = toolStrip1.Items.IndexOfKey("tsParams");
                insertAt = insertAt >= 0 ? insertAt + 1 : toolStrip1.Items.Count;
                toolStrip1.Items.Insert(insertAt, statusFilter);
            }
            if (statusFilter != null) statusFilter.Visible = show;
        }

        /// <summary>
        /// Resets the status filter on tree navigation: a single instance in context shows all statuses, multiple
        /// instances default to Critical + Warning only.
        /// </summary>
        private void ResetStatusFilter()
        {
            if (statusFilter == null || Report?.ShowStatusFilter != true) return;
            var single = context?.InstanceIDs.Count == 1;
            statusFilter.Critical = true;
            statusFilter.Warning = true;
            statusFilter.NA = single;
            statusFilter.OK = single;
            if (statusFilter.AcknowledgedVisible)
            {
                statusFilter.Acknowledged = true;
            }
        }

        private void RestoreStatusFilterFromParams()
        {
            if (statusFilter == null || Report?.ShowStatusFilter != true) return;
            statusFilter.Critical = GetBitParam("@IncludeCritical");
            statusFilter.Warning = GetBitParam("@IncludeWarning");
            statusFilter.NA = GetBitParam("@IncludeNA");
            statusFilter.OK = GetBitParam("@IncludeOK");
            if (statusFilter.AcknowledgedVisible)
                statusFilter.Acknowledged = GetBitParam("@IncludeACK");
        }

        private bool GetBitParam(string name)
        {
            var p = customParams.FirstOrDefault(p =>
                p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (p == null) return true;
            return p.Param.Value is true or 1;
        }

        /// <summary>
        /// Snapshots the current status filter selection for back-navigation, or null when no status filter is
        /// shown.  The captured values are the effective getters (an all-unchecked filter reads as all-true, which
        /// is the same ALL semantics) so restoring them reproduces identical @Include* parameters.
        /// </summary>
        private StatusFilterSelection CaptureStatusFilter() =>
            statusFilter == null
                ? null
                : new StatusFilterSelection(statusFilter.Critical, statusFilter.Warning, statusFilter.NA, statusFilter.OK, statusFilter.Acknowledged);

        /// <summary>
        /// Restores a status filter selection captured by <see cref="CaptureStatusFilter"/>.  Setting the checkbox
        /// properties only updates the control text (it does not raise UserChangedStatusFilter), so this is safe to
        /// call before a refresh without triggering a second one.
        /// </summary>
        private void RestoreStatusFilter(StatusFilterSelection selection)
        {
            if (selection == null || statusFilter == null) return;
            statusFilter.Critical = selection.Critical;
            statusFilter.Warning = selection.Warning;
            statusFilter.NA = selection.NA;
            statusFilter.OK = selection.OK;
            statusFilter.Acknowledged = selection.Acknowledged;
        }

        /// <summary>
        /// Pushes the current status filter selection into the report's @Include* parameters before a refresh.
        /// </summary>
        private void ApplyStatusFilterParams()
        {
            if (statusFilter == null || Report?.ShowStatusFilter != true) return;
            SetBitParam("@IncludeCritical", statusFilter.Critical);
            SetBitParam("@IncludeWarning", statusFilter.Warning);
            SetBitParam("@IncludeNA", statusFilter.NA);
            SetBitParam("@IncludeOK", statusFilter.OK);
            if (ReportHasParam("@IncludeACK")) SetBitParam("@IncludeACK", statusFilter.Acknowledged);
        }

        private bool ReportHasParam(string name) =>
            Report?.Params?.ParamList?.Any(p => p.ParamName.Equals(name, StringComparison.OrdinalIgnoreCase)) == true;

        private void SetBitParam(string name, bool value)
        {
            var p = customParams.FirstOrDefault(p =>
                p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (p == null) return;
            p.Param.Value = value;
            p.UseDefaultValue = false;
        }

        #endregion Status filter

        private void SetContextParametersForDirectExecutionReport() // Set DatabaseName
        {
            if (Report is not DirectExecutionReport dxReport) return;
            foreach (var p in customParams.Where(p =>
                         p.Param.ParameterName.TrimStart('@').Equals(dxReport.DatabaseNameParameter?.TrimStart('@'),
                             StringComparison.InvariantCultureIgnoreCase)))
            {
                p.Param.Value = string.IsNullOrEmpty(context.DatabaseName) ? DBNull.Value : context.DatabaseName;
                p.UseDefaultValue = string.IsNullOrEmpty(context.DatabaseName) && Report is not SystemDirectExecutionReport; // SystemDirectExecutionReport are scripts with no parameter default value
            }

            if (ContextIsObject)
            {
                var objectParamName =string.IsNullOrEmpty(dxReport.ObjectParameterName) ? "@ObjectName" : dxReport.ObjectParameterName;
                var schemaParamName = string.IsNullOrEmpty(dxReport.ObjectParameterName) ? "@SchemaName" : dxReport.ObjectParameterName;

                var pObjectName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals(objectParamName, StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pObjectName != null && !string.IsNullOrEmpty(context.ObjectName))
                {
                    pObjectName.Param.Value = context.ObjectName;
                    pObjectName.UseDefaultValue = false;
                }

                var pTableName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals("@TableName", StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pTableName != null && !string.IsNullOrEmpty(context.ObjectName) &&
                    context.Type == SQLTreeItem.TreeType.Table)
                {
                    pTableName.Param.Value = context.ObjectName;
                    pTableName.UseDefaultValue = false;
                }

                var pSchemaName = customParams.FirstOrDefault(p =>
                    p.Param.ParameterName.Equals(schemaParamName, StringComparison.InvariantCultureIgnoreCase) &&
                    p.UseDefaultValue);
                if (pSchemaName != null && !string.IsNullOrEmpty(context.ObjectName))
                {
                    pSchemaName.Param.Value = context.SchemaName;
                    pSchemaName.UseDefaultValue = false;
                }
            }

            // Some reports have a parameter to get all databases that we need to turn off
            foreach (var p in customParams.Where(p =>
                         string.Equals(p.Param.ParameterName, "@GetAllDatabases") ||
                         string.Equals(p.Param.ParameterName, "@get_all_databases",
                             StringComparison.OrdinalIgnoreCase)))
            {
                p.Param.Value = false;
                p.UseDefaultValue = false;
            }
        }

        public void SetTriggerCollectionVisibility()
        {
            tsTrigger.Visible = Report.TriggerCollectionTypes.Count > 0 &&
                (context.CanMessage || (context.InstanceID <= 0 && ContextHasMessagingEnabledInstances()));
            UpdateCollectionDisabledNotice();
        }

        /// <summary>
        /// Bumped every time the notice is refreshed, so a lookup that finishes after the user has moved on is
        /// discarded rather than labelling the report they are now looking at with the previous one's answer.
        /// </summary>
        private int collectionNoticeToken;

        /// <summary>
        /// Says in the toolbar when the collection behind the report is switched off for the instances in
        /// view, which is otherwise indistinguishable from an instance that simply has nothing to report -
        /// an empty deadlock grid reads as "no deadlocks" rather than "not collecting".
        ///
        /// <para>Only collections the repository positively reports as disabled are counted, so an instance
        /// whose service has never reported a schedule is left out rather than accused of not collecting -
        /// see <see cref="CommonData.GetDisabledCollections"/>.</para>
        /// </summary>
        private async void UpdateCollectionDisabledNotice()
        {
            var token = ++collectionNoticeToken;
            tsCollectionDisabled.Visible = false;
            var types = Report.TriggerCollectionTypes;
            if (types is not { Count: > 0 }) return;
            var instanceIDs = GetEffectiveInstanceIDs();
            if (instanceIDs.Count == 0) return;

            var disabled = await Task.Run(() => CommonData.GetDisabledCollections(instanceIDs, types));
            if (token != collectionNoticeToken || IsDisposed) return;

            var references = disabled.Select(d => d.Reference).Distinct()
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
            if (references.Count == 0) return;

            var names = string.Join(", ", references);
            var noun = references.Count == 1 ? "collection" : "collections";
            var disabledInstances = disabled.Select(d => d.InstanceID).Distinct().Count();

            if (instanceIDs.Count == 1)
            {
                tsCollectionDisabled.Text = $"{names} {noun} disabled";
                tsCollectionDisabled.ToolTipText =
                    $"This instance is not collecting {names}.  Enable it in the service config tool, or use Trigger Collection to run it once on demand.";
            }
            else
            {
                tsCollectionDisabled.Text = $"{names} {noun} disabled on {disabledInstances} of {instanceIDs.Count} instances";
                tsCollectionDisabled.ToolTipText =
                    $"{disabledInstances} of the {instanceIDs.Count} instances in view are not collecting {names}.  Triggering a collection skips them.";
            }
            tsCollectionDisabled.ForeColor = DashColors.Warning;
            tsCollectionDisabled.Visible = true;
        }

        /// <summary>
        /// True if the current (group/folder/root) context contains at least one messaging-enabled
        /// instance, allowing a collection to be triggered across all of them at once.
        /// </summary>
        private bool ContextHasMessagingEnabledInstances()
        {
            if (!DBADashUser.AllowMessaging) return false;
            var ids = GetEffectiveInstanceIDs();
            if (ids.Count == 0) return false;
            return CommonData.Instances.AsEnumerable()
                .Any(r => ids.Contains(r.Field<int>("InstanceID")) && r.Field<bool>("MessagingEnabled"));
        }

        /// <summary>
        /// The set of instances the report is currently scoped to.  Normally this is every instance in the
        /// tree context, but a drill-down narrows the scope by overriding the @InstanceID / @InstanceIDs
        /// parameter (without changing the context object) - in which case a triggered collection should
        /// target only the drilled-into instance(s) rather than the whole original context.
        /// </summary>
        private HashSet<int> GetEffectiveInstanceIDs()
        {
            // Drill-down to a single instance via @InstanceID.  Guard against the parameter carrying an
            // instance outside the current context - fall through to the wider scope rather than target it.
            var pInstanceID = customParams.FirstOrDefault(p => !p.UseDefaultValue &&
                p.Param.ParameterName.Equals("@InstanceID", StringComparison.OrdinalIgnoreCase));
            if (pInstanceID?.Param.Value is int id && id > 0 && context.InstanceIDs.Contains(id))
            {
                return new HashSet<int> { id };
            }

            // Drill-down to a narrowed set via @InstanceIDs (stored as a single-column DataTable).
            if (customParams.FirstOrDefault(p => !p.UseDefaultValue &&
                    p.Param.ParameterName.Equals("@InstanceIDs", StringComparison.OrdinalIgnoreCase))
                    ?.Param.Value is DataTable { Rows.Count: > 0 } dt)
            {
                var ids = dt.AsEnumerable().Select(r => r[0]).OfType<int>().ToHashSet();
                // Guard against the parameter carrying an instance outside the current context.
                ids.IntersectWith(context.InstanceIDs);
                if (ids.Count > 0) return ids;
            }

            return context.InstanceIDs;
        }

        private void AddPickers()
        {
            const string pickerTag = "Picker";
            tsParams.DropDownItems.Clear();
            foreach (var item in toolStrip1.Items.Cast<ToolStripItem>().Where(i => i.Tag?.ToString() == pickerTag).ToList())
            {
                toolStrip1.Items.Remove(item);
                item.Dispose();
            }
            tsParams.Click -= TsParameters_Click;
            if (Report.Pickers == null)
            {
                tsParams.Click += TsParameters_Click;

                return;
            }

            var pickers = Report.Pickers;
            if (customParams.Any(p => p.Param.ParameterName.TrimStart('@').Equals("Top", StringComparison.InvariantCultureIgnoreCase) && p.Param.SqlDbType == SqlDbType.Int) && !pickers.Any(p => p.ParameterName.TrimStart('@').Equals("Top", StringComparison.InvariantCultureIgnoreCase)))
            {
                pickers.Add(Picker.CreateTopPicker());
            }
            var baseIdx = toolStrip1.Items.IndexOf(tsParams);

            foreach (var picker in Report.Pickers.OrderBy(p => p.Name))
            {
                var param = customParams.FirstOrDefault(p =>
                        p.Param.ParameterName.TrimStart('@').Equals(picker.ParameterName.TrimStart('@'),
                            StringComparison.InvariantCultureIgnoreCase));
                if (param == null) continue;
                if (picker.DefaultValue == DBNull.Value)
                {
                    param.UseDefaultValue = false;
                    param.Param.Value = DBNull.Value;
                }
                else if (param.UseDefaultValue && !string.IsNullOrEmpty(picker.DefaultValue?.ToString()))
                {
                    param.Param.Value = picker.DefaultValue;
                    param.UseDefaultValue = false;
                }

                if (picker.IsText)
                {
                    var txtItem = new ToolStripTextBox() { Tag = pickerTag };
                    txtItem.Text = param.Param.Value?.ToString() ?? picker.DefaultValue?.ToString() ?? string.Empty;

                    txtItem.TextChanged += (_, _) =>
                    {
                        param.Param.Value = txtItem.Text;
                        param.UseDefaultValue = false;
                    };
                    txtItem.KeyDown += (_, args) =>
                    {
                        if (args.KeyData == Keys.Enter && AutoLoad)
                        {
                            RefreshData();
                        }
                    };
                    if (picker.MenuBar)
                    {
                        var lbl = new ToolStripLabel(picker.Name + ":") { Tag = pickerTag, ToolTipText = picker.Description.WrapToolTip() };
                        txtItem.ToolTipText = picker.Description.WrapToolTip();
                        if (picker.Icon != ReportIcon.None)
                        {
                            lbl.Image = picker.Icon.GetImage();
                            lbl.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
                        }
                        toolStrip1.Items.Insert(baseIdx + 1, lbl);
                        toolStrip1.Items.Insert(baseIdx + 2, txtItem);
                    }
                    else
                    {
                        var pickerMenu = new ToolStripMenuItem(picker.Name) { Tag = pickerTag };
                        pickerMenu.DropDownItems.Add(txtItem);
                        tsParams.DropDownItems.Add(pickerMenu);
                    }
                }
                else if (picker.MultiSelect)
                {
                    var pickerMenu = new ToolStripDropDownButton(picker.Name) { Tag = pickerTag, DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = picker.Description.WrapToolTip() };
                    if (picker.Icon != ReportIcon.None)
                    {
                        pickerMenu.Image = picker.Icon.GetImage();
                        pickerMenu.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
                    }
                    var selectedValues = param.UseDefaultValue
                        ? null
                        : param.Param.Value?.ToString()?.Split(',').Select(s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var itm in picker.GetItems() ?? new Dictionary<object, string>())
                    {
                        var isChecked = selectedValues == null || selectedValues.Contains(itm.Key.ToString());
                        var item = new ToolStripMenuItem(itm.Value)
                        {
                            Tag = itm.Key,
                            CheckOnClick = true,
                            Checked = isChecked,
                            Font = isChecked ? new Font(pickerMenu.Font, FontStyle.Bold) : new Font(pickerMenu.Font, FontStyle.Regular)
                        };
                        item.CheckedChanged += (_, _) => MultiSelectPickerChanged(pickerMenu, picker.ParameterName);
                        pickerMenu.DropDownItems.Add(item);
                    }
                    if (selectedValues != null)
                    {
                        pickerMenu.Font = new Font(pickerMenu.Font, FontStyle.Bold);
                    }
                    if (picker.MenuBar)
                    {
                        toolStrip1.Items.Insert(baseIdx + 1, pickerMenu);
                    }
                    else
                    {
                        tsParams.DropDownItems.Add(pickerMenu);
                    }
                }
                else
                {
                    var pickerMenu = new ToolStripMenuItem(picker.Name) { Tag = pickerTag, ToolTipText = picker.Description.WrapToolTip() };
                    if (picker.Icon != ReportIcon.None)
                    {
                        pickerMenu.Image = picker.Icon.GetImage();
                        pickerMenu.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
                    }
                    var isNonDefault = !param.UseDefaultValue && picker.DefaultValue != null
                        && param.Param.Value?.ToString() != picker.DefaultValue.ToString();
                    if (isNonDefault)
                    {
                        pickerMenu.Font = new Font(pickerMenu.Font, FontStyle.Bold);
                    }
                    foreach (var itm in picker.GetItems() ?? new Dictionary<object, string>())
                    {
                        var isChecked = (param.UseDefaultValue && string.IsNullOrEmpty(itm.Key.ToString())) || (!param.UseDefaultValue && param.Param.Value != null && param.Param.Value.ToString() == itm.Key.ToString());
                        var item = new ToolStripMenuItem(itm.Value)
                        {
                            Tag = itm.Key,
                            Checked = isChecked,
                            Font = isChecked ? new Font(pickerMenu.Font, FontStyle.Bold) : new Font(pickerMenu.Font, FontStyle.Regular)
                        };
                        var capturedPicker = picker;
                        item.Click += (sender, e) => PickerItem_Click(sender, itm, capturedPicker);
                        pickerMenu.DropDownItems.Add(item);
                    }
                    if (picker.MenuBar)
                    {
                        toolStrip1.Items.Insert(baseIdx + 1, pickerMenu);
                    }
                    else
                    {
                        tsParams.DropDownItems.Add(pickerMenu);
                    }
                }
            }

            tsParams.DropDownItems.Add(new ToolStripSeparator());

            var tsParameters = new ToolStripMenuItem("Parameters");
            tsParameters.Click += TsParameters_Click;
            tsParams.DropDownItems.Add(tsParameters);
        }

        private void PickerItem_Click(object sender, KeyValuePair<object, string> itm, Picker picker)
        {
            var menu = (ToolStripMenuItem)sender;
            var param = customParams.First(p => p.Param.ParameterName.TrimStart('@').Equals(picker.ParameterName.TrimStart('@'), StringComparison.InvariantCultureIgnoreCase));
            if (itm.Key != DBNull.Value && (itm.Key == null || string.IsNullOrEmpty(itm.Key.ToString())))
            {
                param.UseDefaultValue = true;
            }
            else
            {
                param.Param.Value = itm.Key;
                param.UseDefaultValue = false;
            }

            var isDefault = param.UseDefaultValue || (picker.DefaultValue != null && picker.DefaultValue.ToString() == itm.Key?.ToString());
            if (menu.Owner is ToolStripDropDownMenu ownerMenu)
            {
                foreach (var item in ownerMenu.Items.Cast<ToolStripMenuItem>())
                {
                    item.Checked = item == menu;
                    item.Font = item.Checked
                        ? new Font(item.Font, FontStyle.Bold)
                        : new Font(item.Font, FontStyle.Regular);
                }
                if (ownerMenu.OwnerItem != null)
                {
                    ownerMenu.OwnerItem.Font = isDefault
                        ? new Font(ownerMenu.OwnerItem.Font, FontStyle.Regular)
                        : new Font(ownerMenu.OwnerItem.Font, FontStyle.Bold);
                }
            }
            if (AutoLoad)
            {
                RefreshData();
            }
        }

        private void MultiSelectPickerChanged(ToolStripDropDownButton pickerMenu, string paramName)
        {
            var param = customParams.First(p => p.Param.ParameterName.TrimStart('@').Equals(paramName.TrimStart('@'), StringComparison.InvariantCultureIgnoreCase));
            var checkedItems = pickerMenu.DropDownItems.OfType<ToolStripMenuItem>()
                .Where(i => i.Checked)
                .Select(i => i.Tag?.ToString())
                .ToList();

            var allCount = pickerMenu.DropDownItems.OfType<ToolStripMenuItem>().Count();
            if (checkedItems.Count == allCount || checkedItems.Count == 0)
            {
                param.UseDefaultValue = true;
            }
            else
            {
                param.Param.Value = string.Join(",", checkedItems);
                param.UseDefaultValue = false;
            }

            pickerMenu.Font = checkedItems.Count > 0 && checkedItems.Count < allCount
                ? new Font(pickerMenu.Font, FontStyle.Bold)
                : new Font(pickerMenu.Font, FontStyle.Regular);
            foreach (var item in pickerMenu.DropDownItems.OfType<ToolStripMenuItem>())
            {
                item.Font = item.Checked ? new Font(item.Font, FontStyle.Bold) : new Font(item.Font, FontStyle.Regular);
            }

            if (AutoLoad)
            {
                RefreshData();
            }
        }

        private void TsRefresh_Click(object sender, EventArgs e)
        {
            RefreshData();
        }

        private void TsExcel_Click(object sender, EventArgs e)
        {
            Common.PromptSaveDataGridView(Grids.Cast<DataGridView>().ToArray());
        }

        private void SetTitleToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var title = Report.ReportName;
            if (CommonShared.ShowInputDialog(ref title, "Update Title") != DialogResult.OK) return;
            try
            {
                Report.ReportName = title;
                Report.Update();
                OnReportNameChanged(EventArgs.Empty);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving title");
            }
        }

        protected virtual void OnReportNameChanged(EventArgs e)
        {
            ReportNameChanged?.Invoke(this, e);
        }

        private void TsParameters_Click(object sender, EventArgs e)
        {
            PromptParams();
        }

        private void LnkParams_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            PromptParams();
        }

        private void PromptParams()
        {
            var frm = new ReportParams() { Params = customParams };
            frm.ShowDialog();
            if (frm.DialogResult != DialogResult.OK) return;
            customParams = frm.Params;
            AddPickers();// Update checks on picker items
            if (AutoLoad)
                RefreshData();
        }

        private void SaveLayoutToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show("Save Layout (column visibility, order and size)?", "Save", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var dgv in Grids)
            {
                Report.CustomReportResults[dgv.ResultSetID].ColumnLayout = dgv.GetColumnLayout();
            }
            Report.ChartVisible = !IsChartPanelCollapsed();
            Report.TableVisible = !IsTablePanelCollapsed();
            Report.ChartSplitPercentage = GetCurrentChartSplitPercentage();
            Report.Update();
        }

        private void ResetLayoutToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show("Reset Layout (column visibility, order and size)?", "Reset", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var dgv in Grids)
            {
                Report.CustomReportResults[dgv.ResultSetID].ColumnLayout = new();
            }
            Report.Update();
            RefreshData();
        }

        private void CboResults_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (suppressCboResultsIndexChanged) return;
            previousSchema = string.Empty; // Force re-generation of grids
            SetTablePanelCollapsed(false);
            ShowTable();
        }

        private void SetDescriptionToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var description = Report.Description;
            if (CommonShared.ShowInputDialog(ref description, "Enter description") != DialogResult.OK) return;
            Report.Description = description;
            Report.Update();
            lblDescription.Text = Report.Description;
            lblDescription.Visible = !string.IsNullOrEmpty(Report.Description);
        }

        private void ScriptReportToolStripMenuItem_Click(object sender, EventArgs e)
        {
            try
            {
                ScriptReport();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error scripting report");
            }
        }

        /// <summary>Visibility rule properties excluded when scripting a report as they only make sense in this repository</summary>
        private static readonly string[] RepositorySpecificVisibilityProperties =
            { nameof(CustomReport.VisibleTags), nameof(CustomReport.IncludeConnectionIDs), nameof(CustomReport.ExcludeConnectionIDs) };

        private void ScriptReport()
        {
            var options = new ScriptingOptions()
            {
                ScriptForCreateOrAlter = true,
                ScriptBatchTerminator = true,
                EnforceScriptingOptions = true
            }; /* EnforceScriptingOptions = true is required to generate CREATE OR ALTER */

            using var cn = new SqlConnection(Common.ConnectionString);
            var serverCn = new ServerConnection(cn);
            var server = new Server(serverCn);
            var db = server.Databases[cn.Database];

            var sb = new StringBuilder();
            sb.AppendFormat("/*\n\t{0}\n\t{1}\n\n\tCustom report for DBA Dash.\n\thttp://dbadash.com\n\tGenerated: {2:yyyy-MM-dd HH:mm:ss} \n*/\n\n",
                Report.ReportName.Replace("*/", ""), Report.Description?.Replace("*/", ""), DateTime.Now);

            if (Report is not DirectExecutionReport)
            {
                var proc = db.StoredProcedures[Report.ProcedureName, Report.SchemaName];
                if (proc != null)
                {
                    var parts = proc.Script(options);

                    foreach (var part in parts)
                    {
                        sb.AppendLine(part);
                        sb.AppendLine("GO");
                    }
                }
                else
                {
                    sb.AppendLine("/* WARNING: Stored Procedure not found */");
                }
            }
            try
            {
                foreach (var picker in Report.Pickers?.OfType<DBPicker>() ?? Enumerable.Empty<DBPicker>())
                {
                    sb.AppendLine($"/* Script picker {picker.Name.Replace("*", "")} */");

                    var (ObjectId, SchemaName, ObjectName) = CommonData.GetDBObject(picker.StoredProcedureName);
                    if (ObjectName == null || SchemaName == null)
                    {
                        sb.AppendLine($"/* Unable to find object {picker.StoredProcedureName.Replace("*", "")} */");
                        continue;
                    }

                    var pickerProc = db.StoredProcedures[ObjectName, SchemaName];
                    var pickerParts = pickerProc.Script(options);
                    foreach (var part in pickerParts)
                    {
                        sb.AppendLine(part);
                        sb.AppendLine("GO");
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"/* Error scripting pickers {ex.Message.Replace("*", "")} */");
            }

            // Tag & instance visibility rules are specific to this repository - other repositories will have different
            // tags and instances.  Instance type rules (AppliesTo) are portable so they are kept.
            var metaJson = Newtonsoft.Json.Linq.JObject.Parse(Report.Serialize());
            foreach (var repositorySpecific in RepositorySpecificVisibilityProperties)
            {
                metaJson.Remove(repositorySpecific);
            }
            var meta = metaJson.ToString(Newtonsoft.Json.Formatting.Indented);
            var schema = Report.SchemaName.SqlSingleQuote();
            var procName = Report.ProcedureName.SqlSingleQuote();
            sb.AppendLine();
            sb.AppendLine("/* Report customizations in GUI */");
            sb.AppendFormat("DECLARE @MetaData NVARCHAR(MAX) = N'{0}'\n\n", meta.SqlSingleQuote());
            sb.AppendLine("/*");
            sb.AppendLine("\tTag and instance visibility rules are specific to each repository so they are not scripted.");
            sb.AppendLine("\tKeep any existing rules for this report in the target repository.");
            sb.AppendLine("*/");
            sb.Append("SELECT @MetaData = ");
            sb.Append(string.Concat(Enumerable.Repeat("JSON_MODIFY(", RepositorySpecificVisibilityProperties.Length)));
            sb.Append("@MetaData");
            foreach (var repositorySpecific in RepositorySpecificVisibilityProperties)
            {
                sb.AppendFormat(",\n\t\t'$.{0}', JSON_QUERY(MetaData, '$.{0}'))", repositorySpecific);
            }
            sb.AppendFormat("\nFROM dbo.CustomReport\nWHERE SchemaName = '{0}'\nAND ProcedureName = '{1}'\nAND Type = 'CustomReport'\nAND ISJSON(MetaData) = 1\n\n", schema, procName);
            sb.AppendFormat("DELETE dbo.CustomReport\nWHERE SchemaName = '{0}'\nAND ProcedureName = '{1}'\n\n", schema, procName);
            sb.AppendLine("INSERT INTO dbo.CustomReport(SchemaName,ProcedureName,MetaData)");
            sb.AppendFormat("VALUES('{0}','{1}',@MetaData)", schema, procName);

            var frm = new CodeViewer() { Code = sb.ToString() };
            frm.ShowDialog();
        }

        private void Dgv_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            var dgv = (DBADashDataGridView)sender;
            if (e.RowIndex < 0) return;
            var col = dgv.Columns[e.ColumnIndex];
            var colName = string.IsNullOrEmpty(col.DataPropertyName) ? col.Name : col.DataPropertyName;
            LinkColumnInfo linkColumnInfo = null;
            Report.CustomReportResults[dgv.ResultSetID].LinkColumns?.TryGetValue(colName, out linkColumnInfo);
            try
            {
                linkColumnInfo?.Navigate(GetContext(), dgv.Rows[e.RowIndex], dgv.ResultSetID, this);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error navigating to link");
            }
        }

        /// <summary>
        /// Makes a chart's points clickable where the report gives the chart a drill-down.
        ///
        /// The row behind a point is resolved when the click happens rather than captured here: cartesian
        /// charts are updated in place when the report is refreshed, so the result the chart is showing is
        /// only reliably found through the report's current results.
        /// </summary>
        private void AttachChartDrillDown(Control chartControl, CustomReportChart chartWrapper)
        {
            if (chartControl == null || chartWrapper?.DrillDown == null || chartWrapper.Config == null) return;

            // The panel's resize helper also sets the cursor - AttachPointClick only clears a hand it set itself, leaving its resize arrows at the panel edges
            ChartHelper.AttachPointClick(chartControl,
                location => FindChartDrillDownRow(chartControl, chartWrapper, location) != null,
                location =>
                {
                    var row = FindChartDrillDownRow(chartControl, chartWrapper, location);
                    if (row == null) return;
                    try
                    {
                        chartWrapper.DrillDown.Navigate(GetContext(), new DataRowDrillDownSource(row), chartWrapper.TableIndex, this);
                    }
                    catch (Exception ex)
                    {
                        CommonShared.ShowExceptionDialog(ex, "Error navigating to link");
                    }
                });
        }

        /// <summary>
        /// The result row a chart point can be drilled into, or null where the pointer is not over a point,
        /// the point cannot be traced back to a row, or the row is one the chart excludes.
        /// </summary>
        private DataRow FindChartDrillDownRow(Control chartControl, CustomReportChart chartWrapper, System.Drawing.Point location)
        {
            if (reportDS == null || reportDS.Tables.Count <= chartWrapper.TableIndex) return null;
            var point = ChartHelper.GetPointAt(chartControl, location);
            if (point == null) return null;
            var row = ChartHelper.FindSourceRow(reportDS.Tables[chartWrapper.TableIndex], chartWrapper.Config, point);
            return row == null || IsExcludedFromDrillDown(chartWrapper, row) ? null : row;
        }

        /// <summary>
        /// True where a mapped value is one the chart says isn't drillable - a rolled up "Other" slice, or
        /// the "(none)" a report puts where the value was null.
        /// </summary>
        private static bool IsExcludedFromDrillDown(CustomReportChart chartWrapper, DataRow row)
        {
            if (chartWrapper.DrillDownExcludedValues is not { Count: > 0 } excluded) return false;
            return chartWrapper.DrillDown.ColumnToParameterMap.Values
                .Where(column => row.Table.Columns.Contains(column))
                .Select(column => row[column].DBNullToNull()?.ToString())
                .Any(value => value != null && excluded.Contains(value, StringComparer.OrdinalIgnoreCase));
        }

        private DBADashContext GetContext()
        {
            if (context.Report != null) return context;
            var tempContext = context.DeepCopy();
            tempContext.Report = Report;
            return tempContext;
        }

        private void Dgv_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            if (sender is not DBADashDataGridView dgv) return;
            if (!Report.CustomReportResults.TryGetValue(dgv.ResultSetID, out CustomReportResult value)) return;
            value.CellHighlightingRules.FormatRowsAdded(dgv, e);
        }

        private void TsClearFilter_Click(object sender, EventArgs e)
        {
            foreach (var dgv in Grids)
            {
                dgv.SetFilter(string.Empty);
            }
            tsClearFilter.Enabled = false;
            tsClearFilter.Font = new Font(tsClearFilter.Font, FontStyle.Regular);
            tsClearFilter.ToolTipText = string.Empty;
        }

        private async void TsTrigger_Click(object sender, EventArgs e)
        {
            if (context.InstanceID > 0)
            {
                if (context.CollectAgentID == null || context.ImportAgentID == null) return;
                await CollectionMessaging.TriggerCollection(context.ConnectionID, Report.TriggerCollectionTypes, context.CollectAgentID.Value, context.ImportAgentID.Value, this);
            }
            else
            {
                // Higher up the tree (or drilled-down into a subset) - trigger across the instances the
                // report is currently scoped to rather than the whole original context.
                BulkTriggerCollectionForm.Trigger(this, Report.TriggerCollectionTypes, GetEffectiveInstanceIDs(), this);
            }
        }

        private void AssociateCollectionToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var collectionTypes = string.Join(',', Report.TriggerCollectionTypes);
            if (CommonShared.ShowInputDialog(ref collectionTypes, "Enter collection types to associate with this report", default, "Enter name of collection to be associated with this report.\nThis will allow the collection to be triggered directly from this report.\nMultiple collections can be specified comma-separated.\ne.g.\nUserData.MyCustomCollection") != DialogResult.OK) return;

            Report.TriggerCollectionTypes = collectionTypes.Split(',').Select(c => c.Trim()).ToList();
            Report.Update();
            SetTriggerCollectionVisibility();
        }

        private void EditPickersToolStripMenuItem_Click(object sender, EventArgs e)
        {
            using var pickers = new Pickers() { Report = Report };
            pickers.ShowDialog();
            if (pickers.DialogResult != DialogResult.OK) return;
            AddPickers();
        }

        private void URL_Click(object sender, EventArgs e)
        {
            CommonShared.OpenURL(Report.URL);
        }

        private DateTime TimerStart;

        private void Timer1_Tick(object sender, EventArgs e)
        {
            UpdateTimer();
        }

        private void UpdateTimer()
        {
            if (this.InvokeRequired)
            {
                this.Invoke(UpdateTimer);
                return;
            }
            lblTimer.Text = (DateTime.Now - TimerStart).ToString(@"hh\:mm\:ss");
        }

        private async void TsCancel_Click(object sender, EventArgs e)
        {
            await CancelProcessing();
        }

        private async Task CancelProcessing()
        {
            if (!string.IsNullOrEmpty(Report.CancellationMessageWarning)
                && MessageBox.Show(Report.CancellationMessageWarning + "\nDo you want to continue?", "Warning", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            if (Report is DirectExecutionReport)
            {
                if (CurrentMessageGroup != Guid.Empty)
                {
                    var msg = new CancellationMessage()
                    {
                        CollectAgent = context.CollectAgent,
                        ImportAgent = context.ImportAgent,
                        Lifetime = Config.DefaultCommandTimeout,
                        CancelMessageId = CurrentMessageGroup
                    };
                    SetStatus("Cancellation requested", "", DashColors.Warning);
                    await MessagingHelper.SendMessageAndProcessReply(msg, context, SetStatus, ProcessCompletedMessage,
                        CurrentMessageGroup);
                }
                else
                {
                    SetStatus("Nothing to cancel", "", DashColors.Information);
                    IsMessageInProgress = false;
                }
            }
            else
            {
                // Atomically take ownership of the CTS and cancel/dispose it
                var cts = System.Threading.Interlocked.Exchange(ref cancellationTokenSource, null);
                try
                {
                    if (cts != null)
                    {
                        // Only request cancellation here. Do NOT dispose the CTS while the background
                        // operation may still be unregistering callbacks or using the token. Disposal is
                        // performed in the completion path (RefreshDataRepository) to avoid races.
                        await cts.CancelAsync();
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"CancelProcessing: error cancelling CTS: {ex}");
                }
            }
        }

        #region Date range of its own

        private DateRangeToolStripMenuItem tsDateRange;

        /// <summary>
        /// Gives the view a date range of its own, on its toolbar, in place of the app's - for a report in a window of its own
        /// (<see cref="CustomReportViewer"/>), so it can look further back without moving every other view.  It starts on the
        /// date range of the window it was opened from where that has one of its own, and the app's otherwise.  A drill-down
        /// that sets the dates (the errors for a collection's last failure, say) shows them in it, and choosing a range
        /// replaces them.
        /// </summary>
        public void UseOwnDateRange(CustomReportView openedFrom = null)
        {
            if (tsDateRange != null) return;
            tsDateRange = new DateRangeToolStripMenuItem { ToolTipText = "Date range for this window.  Starts on the app's - changing it here leaves the app's as it is." };
            var source = openedFrom?.tsDateRange;
            if (source?.SelectedTimeSpan is { } span)
            {
                tsDateRange.SetTimeSpan(span);
            }
            else if (source != null)
            {
                tsDateRange.SetDateRange(source.DateFrom, source.DateTo);
            }
            else if (DateRange.SelectedTimeSpan is { } appSpan)
            {
                tsDateRange.SetTimeSpan(appSpan);
            }
            else
            {
                tsDateRange.SetDateRangeUtc(DateRange.FromUTC, DateRange.ToUTC);
            }
            tsDateRange.DateRangeChanged += (_, _) =>
            {
                // The range chosen replaces dates a drill-down set
                foreach (var p in customParams.Where(p => IsDateParam(p.Param.ParameterName)))
                {
                    p.UseDefaultValue = true;
                }
                RefreshData();
            };
            toolStrip1.Items.Insert(toolStrip1.Items.IndexOf(tsRefresh) + 1, tsDateRange);
            ShowDrillDownDatesInDateRange();
        }

        /// <summary>Copies of the parameters and their SqlParameters, so changing one set leaves the other as it was</summary>
        internal static List<CustomSqlParameter> CloneParameters(IEnumerable<CustomSqlParameter> parameters) =>
            parameters?.Select(p => new CustomSqlParameter { Param = (SqlParameter)((ICloneable)p.Param).Clone(), UseDefaultValue = p.UseDefaultValue }).ToList()
            ?? new List<CustomSqlParameter>();

        private static bool IsDateParam(string name) =>
            name.Equals("@FromDate", StringComparison.OrdinalIgnoreCase) || name.Equals("@ToDate", StringComparison.OrdinalIgnoreCase);

        /// <summary>Shows dates a drill-down set in the view's own date range, so it says what the report is showing</summary>
        private void ShowDrillDownDatesInDateRange()
        {
            if (tsDateRange == null || customParams == null) return;
            DateTime? Explicit(string name) => customParams.FirstOrDefault(p => !p.UseDefaultValue && p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Param.Value as DateTime?;
            if (Explicit("@FromDate") is { } fromUtc && Explicit("@ToDate") is { } toUtc)
            {
                tsDateRange.SetDateRangeUtc(fromUtc, toUtc);
            }
        }

        #endregion Date range of its own

        private void TsNewWindow_Click(object sender, EventArgs e)
        {
            var frm = new CustomReportViewer();

            var ctx = context.DeepCopy();
            ctx.Report = Report;
            frm.Context = ctx;
            frm.DataSet = reportDS;
            frm.CustomParams = CloneParameters(customParams); // Its own - changing its date range mustn't change this view's
            frm.OpenedFrom = this;
            frm.Show();
        }

        private void Reset_Click(object sender, EventArgs e)
        {
            // Clearing the grids first means they're rebuilt without the filters the user added
            ClearResults();
            ShowTable();
        }

        private void ToggleCharts_Click(object sender, EventArgs e)
        {
            if (Charts.Count == 0) return;
            var newCollapsed = !IsChartPanelCollapsed();
            SetChartPanelCollapsed(newCollapsed);
            if (!newCollapsed)
            {
                GetChartPanels();
                UpdateMinimumChartHeight();
            }
        }

        private void ToggleGrids(object sender, EventArgs e)
        {
            SetTablePanelCollapsed(!IsTablePanelCollapsed());
        }

        private async void AddChartToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (!await ConfigureChartAsync()) return;
            Report.ChartVisible = true;
            Report.Update();
            previousSchema = null; // Force re-generation of grids and charts
            ShowTable();
        }

        private void SetChartLocation(object sender, EventArgs e)
        {
            var ts = (ToolStripMenuItem)sender;
            var location = ts.Tag.ToString();
            Report.ChartLocation = Enum.Parse<CustomReport.ChartLocations>(location);
            Report.Update();
            SetTablePanelCollapsed(false); // make table visible
            SetChartPanelCollapsed(!Charts.Any()); // Make chart panel visible if we have charts, otherwise hide it
            previousSchema = null; // Force re-generation of grids and charts
            CheckChartLocation();
            ShowTable();
        }

        private void CheckChartLocation()
        {
            foreach (ToolStripMenuItem ts in chartLocationToolStripMenuItem.DropDownItems)
            {
                var location = ts.Tag.ToString();
                ts.Checked = Report.ChartLocation == Enum.Parse<CustomReport.ChartLocations>(location);
            }
        }

        private void AddSystemChart_Click(object sender, EventArgs e)
        {
            var chartType = (IMetric.MetricTypes)Enum.Parse(typeof(IMetric.MetricTypes), ((ToolStripMenuItem)sender).Tag.ToString());

            // Create a sensible default persisted state for the newly added metric chart.
            IMetric metricState = null;
            switch (chartType)
            {
                case IMetric.MetricTypes.ResourceGovernorWorkloadGroups:
                    metricState = new ResourceGovernorWorkloadGroupsMetric
                    {
                        ShowTable = false,
                        MetricsToDisplay = new List<string> { ResourceGovernorWorkloadGroupsMetric.DefaultMetrics[0] }
                    };
                    break;

                case IMetric.MetricTypes.ResourceGovernorResourcePools:
                    metricState = new ResourceGovernorResourcePoolMetric
                    {
                        ShowTable = false,
                        MetricsToDisplay = new List<string> { ResourceGovernorResourcePoolMetric.DefaultMetrics[0] }
                    };
                    break;

                case IMetric.MetricTypes.PerformanceCounter:
                    metricState = new PerformanceCounterMetric();
                    break;

                case IMetric.MetricTypes.CPU:
                    metricState = new CPUMetric();
                    break;

                case IMetric.MetricTypes.IO:
                    metricState = new IOMetric();
                    break;

                case IMetric.MetricTypes.Blocking:
                    metricState = new BlockingMetric();
                    break;

                case IMetric.MetricTypes.ObjectExecution:
                    metricState = new ObjectExecutionMetric();
                    break;

                case IMetric.MetricTypes.Waits:
                    metricState = new WaitMetric();
                    break;

                default:
                    break;
            }
            if (metricState == null)
            {
                MessageBox.Show($"Unsupported chart type: {chartType}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Report.Charts.Add(new CustomReportChart
            {
                Metric = metricState
            });
            Report.Update();
            RefreshData();
        }

        private void SaveSystemChartState(object sender, EventArgs e)
        {
            try
            {
                if (Report?.Charts == null || Report.Charts.Count == 0)
                {
                    MessageBox.Show("No charts to save state for.", "Save State", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var saved = 0;

                foreach (var ctrl in Charts.ToArray())
                {
                    if (ctrl == null || ctrl.IsDisposed) continue;
                    if (ctrl.Tag is not CustomReportChart wrapper) continue;
                    if (wrapper.Metric == null) continue;
                    if (ctrl is IMetricChart metricChart)
                    {
                        IMetric state = null;
                        try
                        {
                            // Persist the metric POCO directly. Controls should expose their
                            // current configuration via the Metric property.
                            state = metricChart.Metric;
                        }
                        catch (Exception ex)
                        {
                            CommonShared.ShowExceptionDialog(ex, "Error getting chart state");
                            return;
                        }

                        wrapper.Metric = state; // IMetric POCO
                        saved++;
                    }
                }

                if (saved > 0)
                {
                    try
                    {
                        Report.Update();
                    }
                    catch (Exception ex)
                    {
                        CommonShared.ShowExceptionDialog(ex, "Error saving report state");
                        return;
                    }
                }

                MessageBox.Show(saved > 0 ? $"Saved state for {saved} system chart(s)." : "No chart state was saved.", "Save State", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving system chart state");
            }
        }

        private async void AddPerformanceCounter(object sender, EventArgs e)
        {
            var frm = new SelectPerformanceCounters() { ShowCurrent = false };
            await frm.ShowDialogAsync();
            if (frm.DialogResult != DialogResult.OK || frm.SelectedCounters == null || frm.SelectedCounters.Count == 0) return;

            var metric = new PerformanceCounterMetric();
            foreach (var kvp in frm.SelectedCounters)
            {
                metric.Counters.Add(kvp.Value);
            }
            var title = metric.GetTitle();
            if (Common.ShowInputDialog(ref title, "Edit Chart Title") == DialogResult.OK)
            {
                metric.Title = title;
            }
            Report.Charts ??= new();
            Report.Charts.Add(new CustomReportChart() { Metric = metric });

            Report.Update();
            RefreshData();
        }

        private void DeleteAllCharts(object sender, EventArgs e)
        {
            if (MessageBox.Show("Delete all charts from this report?", "Delete Charts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Report.Charts = new();
            Report.Update();
            RefreshData();
        }

        private void ChartLayout_Click(object sender, EventArgs e)
        {
            if (Report?.Charts == null || Report.Charts.Count == 0)
            {
                MessageBox.Show("No charts are configured for this report.", "Chart Layout", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var layout = new ChartLayout() { ChartCount = Report.Charts.Count, Columns = Report.ChartLayoutColumns, Rows = Report.ChartLayoutRows };
            layout.ShowDialog(this);
            if (layout.DialogResult != DialogResult.OK) return;
            Report.ChartLayoutColumns = layout.Columns;
            Report.Update();
            RefreshData();
        }
    }
}