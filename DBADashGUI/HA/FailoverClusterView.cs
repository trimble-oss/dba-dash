using DBADash;
using DBADashGUI.CustomReports;
using System.Collections.Generic;

namespace DBADashGUI.HA
{
    /// <summary>
    /// Failover cluster instances (FCI) - the node each is running on, whether the other nodes are up, failovers and restarts, and the
    /// shared disks.  The tab is only shown where there are any (see <see cref="DBADashContext.HasFailoverCluster"/>).
    /// </summary>
    internal class FailoverClusterView : CustomReportView
    {
        public FailoverClusterView()
        {
            Report = ReportInstance;
            PreventReportOverwrite = true;
        }

        /// <summary>The history reports open in this tab, so go back to the main report when something else is selected in the tree</summary>
        protected override void OnContextChanged(bool isDrillDown)
        {
            if (isDrillDown) return;
            Report = ReportInstance;
            DrillDownGridFilters = null;
        }

        /// <summary>Events collected around a failover or restart</summary>
        private static SystemReport EventsReport => FailoverClusterReport.EventsReport;

        /// <summary>Every recorded failover and restart of an instance</summary>
        private static SystemReport HistoryReport => FailoverClusterReport.HistoryReport;

        /// <summary>Every status change of a node, opened from its Status Changed date</summary>
        private static SystemReport NodeHistoryReport => FailoverClusterReport.NodeHistoryReport;

        public static SystemReport ReportInstance => FailoverClusterReport.ReportInstance;
    }
}
