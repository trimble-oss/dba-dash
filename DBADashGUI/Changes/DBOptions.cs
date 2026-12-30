using DBADash;
using DBADash.Reports;
using DBADashGUI.HA;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    internal class DBOptionsReport : CustomReportView
    {
        private ToolStripDropDownButton tsConfigureMetrics;
        private ToolStripMenuItem tsConfigureRoot;
        private ToolStripMenuItem tsConfigureInstance;
        private ToolStripButton tsDetail;
        private ToolStripButton tsSummary;

        private bool IsSummaryMode => Report is SystemReport sr && sr.ProcedureName == "DBOptionsSummary_Get";

        public DBOptionsReport()
        {
            PostGridRefresh += DBOptionsReport_PostGridRefresh;
            Report = SummaryInstance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        private void AddToolbarButtons()
        {
            tsDetail = new ToolStripButton("Detail") { ToolTipText = "Switch to detail view showing all databases", Image = Properties.Resources.Table_16x };
            tsDetail.Click += (_, _) => SwitchToDetail();

            tsSummary = new ToolStripButton("Summary") { ToolTipText = "Switch back to summary view", Visible = false, Image = Properties.Resources.Table_16x };
            tsSummary.Click += (_, _) => SwitchToSummary();

            tsConfigureRoot = new ToolStripMenuItem("Root") { ToolTipText = "Configure database collection metrics at root level" };
            tsConfigureRoot.Click += (_, _) => ConfigureMetrics(-1);

            tsConfigureInstance = new ToolStripMenuItem("Instance") { ToolTipText = "Configure database collection metrics for this instance" };
            tsConfigureInstance.Click += (_, _) =>
            {
                if (context?.InstanceIDs?.Count == 1)
                {
                    ConfigureMetrics(context.InstanceIDs.First());
                }
            };

            tsConfigureMetrics = new ToolStripDropDownButton("Configure Metrics")
            {
                ToolTipText = "Configure database collection metrics",
                DropDownItems = { tsConfigureRoot, tsConfigureInstance },
                Image = Properties.Resources.SettingsOutline_16x
            };

            var insertAt = ToolStrip.Items.IndexOfKey("tsCols");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt++, tsDetail);
            ToolStrip.Items.Insert(insertAt++, tsSummary);
            ToolStrip.Items.Insert(insertAt, tsConfigureMetrics);
        }

        private void SwitchToDetail()
        {
            PushNavigationState();
            Report = DetailInstance;
            DrillDownGridFilters = null;
            customParams = Report.GetCustomSqlParameters();
            RefreshData();
        }

        private void SwitchToSummary()
        {
            ClearNavigationStack();
            Report = SummaryInstance;
            DrillDownGridFilters = null;
            customParams = Report.GetCustomSqlParameters();
            RefreshData();
        }

        /// <summary>
        /// Reset to summary mode when the context changes via tree navigation.
        /// This runs before parameters are built and data is refreshed, avoiding a wasted detail query.
        /// Drill-down navigation is excluded so clicking a summary row correctly shows detail.
        /// </summary>
        protected override void OnContextChanged(bool isDrillDown)
        {
            if (!isDrillDown && !IsSummaryMode)
            {
                ClearNavigationStack();
                Report = SummaryInstance;
                DrillDownGridFilters = null;
            }
        }

        private void DBOptionsReport_PostGridRefresh(object sender, EventArgs e)
        {
            tsConfigureInstance.Enabled = context?.InstanceIDs?.Count == 1;

            // Sync toolbar state with current mode
            tsDetail.Visible = IsSummaryMode;
            tsSummary.Visible = !IsSummaryMode;

            // Apply manual highlighting for detail mode (cross-column comparisons)
            if (!IsSummaryMode && Grids.Count > 0)
            {
                var detailGrid = Grids[0];
                detailGrid.RowsAdded -= Detail_RowsAdded;
                detailGrid.RowsAdded += Detail_RowsAdded;

                if (detailGrid.Rows.Count > 0)
                {
                    Detail_RowsAdded(detailGrid, new DataGridViewRowsAddedEventArgs(0, detailGrid.Rows.Count));
                }
            }
        }

        /// <summary>
        /// Manual highlighting for cross-column comparisons that can't be expressed with rules
        /// </summary>
        private void Detail_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            if (sender is not DataGridView dgv) return;

            for (var idx = e.RowIndex; idx < e.RowIndex + e.RowCount; idx += 1)
            {
                if (idx >= dgv.Rows.Count) break;
                if (dgv.Rows[idx].DataBoundItem is DataRowView drv) dgv.Rows[idx].ApplyCells(SystemReportCells.GetDBOption(drv.Row));
            }
        }

        private static void ConfigureMetrics(int instanceId)
        {
            using var metricsConfig = new RepositoryMetricsConfig() { InstanceID = instanceId, MetricType = RepositoryMetricsConfig.RepositoryMetricTypes.Databases };
            metricsConfig.ShowDialog();
        }

        #region Report metadata helpers

        #endregion

        #region Report definitions

        public static SystemReport SummaryInstance => DatabaseOptionsReport.SummaryInstance;

        public static SystemReport DetailInstance => DatabaseOptionsReport.DetailInstance;

        #endregion
    }
}
