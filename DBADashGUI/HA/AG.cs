using DBADash;
using DBADashGUI.CustomReports;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADash.Reports.HighlightingCondition;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.HA
{
    public partial class AG : UserControl, ISetContext, INavigation, IRefreshData
    {
        #region "Report Definitions"

        private SystemReport AGSummaryReport = AvailabilityGroupsReport.AGSummaryReport;

        private SystemReport AGDetailReport = AvailabilityGroupsReport.AGDetailReport;

        #endregion "Report Definitions"

        private readonly ToolStripMenuItem navigateBackMenuItem =
            new("Navigate Back", Properties.Resources.Previous_grey_16x)
            { DisplayStyle = ToolStripItemDisplayStyle.Image };

        private readonly ToolStripMenuItem metricsConfigMenuItem =
            new("Configure Metrics", Properties.Resources.SettingsOutline_16x)
            { DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };

        private readonly ToolStripMenuItem metricsConfigRootMenuItem =
            new("Configure Metrics (Root)")
            { DisplayStyle = ToolStripItemDisplayStyle.Text };

        private readonly ToolStripMenuItem metricsConfigInstanceMenuItem =
            new("Configure Metrics (Instance)")
            { DisplayStyle = ToolStripItemDisplayStyle.Text };

        /// <summary>
        /// Date range for the Role Changes and AlwaysOn Health Events results.  The tab's own rather than the global time
        /// filter: failovers are rare, so the useful range is days or months, where the global filter defaults to an hour.
        /// The current AG state results aren't affected.
        /// </summary>
        private readonly DateRangeToolStripMenuItem eventsDateRange = new()
        {
            DefaultTimeSpan = TimeSpan.FromDays(30),
            MinimumTimeSpan = TimeSpan.FromHours(1),
            ToolTipText = "Date range for role changes and AlwaysOn health events"
        };

        public AG()
        {
            InitializeComponent();
            metricsConfigMenuItem.DropDownItems.Add(metricsConfigRootMenuItem);
            metricsConfigMenuItem.DropDownItems.Add(metricsConfigInstanceMenuItem);
            eventsDateRange.SetTimeSpan(eventsDateRange.DefaultTimeSpan);
            eventsDateRange.DateRangeChanged += (sender, e) =>
            {
                if (customReportView1.Report != null) customReportView1.RefreshData();
            };
            customReportView1.BeforeRefresh += (sender, e) =>
            {
                customReportView1.SetParameterValue("@EventsFromDate", eventsDateRange.DateFromUtc);
                customReportView1.SetParameterValue("@EventsToDate", eventsDateRange.DateToUtc);
            };
            customReportView1.PostGridRefresh += PostGridRefresh;
            customReportView1.ToolStrip.Items.Add(navigateBackMenuItem);
            customReportView1.ToolStrip.Items.Add(eventsDateRange);
            customReportView1.ToolStrip.Items.Add(metricsConfigMenuItem);
            navigateBackMenuItem.Click += (sender, e) => NavigateBack();
            metricsConfigRootMenuItem.Click += (sender, e) => ConfigureMetrics(-1);
            metricsConfigInstanceMenuItem.Click += (sender, e) => ConfigureMetrics(ReportContext.InstanceID);
        }

        private static void ConfigureMetrics(int instanceId)
        {
            using var metricsConfig = new RepositoryMetricsConfig() { InstanceID = instanceId, MetricType = RepositoryMetricsConfig.RepositoryMetricTypes.AG };
            metricsConfig.ShowDialog();
        }

        private void PostGridRefresh(object sender, EventArgs e)
        {
            foreach (var grid in customReportView1.Grids)
            {
                grid.CellContentClick -= Dgv_CellContentClick;
                grid.CellContentClick += Dgv_CellContentClick;
            }
        }

        private List<int> InstanceIDs => CurrentContext?.RegularInstanceIDs.ToList();

        private DBADashContext CurrentContext;
        private DBADashContext ReportContext;

        public void SetContext(DBADashContext _context) => SetContext(_context, false);

        public void SetContext(DBADashContext _context, bool forceRefresh)
        {
            if (!forceRefresh && _context == CurrentContext) return;
            CurrentContext = _context;
            // Metrics config visible to App role and admin users.  Not visible to AppReadOnly role.
            metricsConfigMenuItem.Visible = DBADashUser.IsAdmin || DBADashUser.Roles.Contains("App");
            ResetAndRefreshData(_context);
        }

        /// <summary>
        /// Saves report layout when changing context (until app is restarted)
        /// </summary>
        private void SaveLayout()
        {
            if (customReportView1.Grids.Count <= 0) return;
            switch (customReportView1.Report?.ProcedureName)
            {
                case "AvailabilityGroup_Get":
                    AGDetailReport.CustomReportResults[0].ColumnLayout =
                        customReportView1.Grids[0].GetColumnLayout();
                    break;

                case "AvailabilityGroupSummary_Get":
                    AGSummaryReport.CustomReportResults[0].ColumnLayout =
                        customReportView1.Grids[0].GetColumnLayout();
                    break;
            }
        }

        public void ResetAndRefreshData(DBADashContext _context)
        {
            SaveLayout(); // Persist layout before changing context
            // Detail report needs an instance node: a group node that happens to contain one instance has no InstanceID,
            // so @InstanceID would be NULL.  Show the summary there instead.
            customReportView1.Report = _context.InstanceID > 0 ? AGDetailReport : AGSummaryReport;
            customReportView1.SetContext(_context);
            navigateBackMenuItem.Enabled = _context != CurrentContext;
            ReportContext = _context;
            metricsConfigInstanceMenuItem.Enabled = _context.InstanceID > 0;
        }

        public void RefreshData()
        {
            customReportView1.RefreshData();
        }

        private void Dgv_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            var dgv = (DataGridView)sender;
            if (e.RowIndex >= 0 && dgv.Columns[e.ColumnIndex].Name == "Instance")
            {
                var row = (DataRowView)dgv.Rows[e.RowIndex].DataBoundItem;
                var instanceId = (int)row["InstanceID"];
                var tempContext = (DBADashContext)CurrentContext.Clone();
                tempContext.InstanceID = instanceId;
                tempContext.RegularInstanceIDsWithHidden = new HashSet<int> { instanceId };
                tempContext.AzureInstanceIDsWithHidden = new HashSet<int>();
                ResetAndRefreshData(tempContext);
            }
        }

        public bool NavigateBack()
        {
            if (CanNavigateBack)
            {
                ResetAndRefreshData(CurrentContext);
                return true;
            }
            else
            {
                return false;
            }
        }

        public bool CanNavigateBack => navigateBackMenuItem.Enabled;
    }
}