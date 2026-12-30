using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using DBADashGUI.Performance;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace DBADashGUI.CollectionDates
{
    /// <summary>
    /// How well each collection is working over the selected period - success rate, failures in a row, retries and partial
    /// failures - and what it costs: duration, and CPU and logical reads on the monitored instance where the service measures
    /// them (LogInternalPerformanceCounters).  Read from the hourly rollup of collection runs (dbo.CollectionRuns_60MIN).
    ///
    /// <para>Status is from the failures in a row now and the failure rate over the period, with thresholds configured from the
    /// grid (<see cref="CollectionHealthThresholdsDialog"/>) - the same as the summary's DBA Dash Errors status
    /// (dbo.CollectionHealthStatus).  The summary rates the last 24hrs whatever period is selected here, so that rate has a
    /// column of its own, and a collection failing now is listed even with no runs in the period.</para>
    ///
    /// <para>What to do about the instances' errors, where there's something to suggest (WMI failing for several collections),
    /// is a card at the top rather than a column repeated on each collection's row.</para>
    /// </summary>
    internal class CollectionHealthView : CustomReportView
    {
        public CollectionHealthView()
        {
            Report = ReportInstance;
            PreventReportOverwrite = true;
        }

        /// <summary>
        /// The thresholds for the collection on the row - for its instance, or every instance where the grid shows each
        /// collection.  Refreshes the report once they're saved.
        /// </summary>
        internal sealed class ThresholdsLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                var columns = row.DataGridView.Columns;
                var instanceID = columns.Contains("InstanceID") && row.Cells["InstanceID"].Value is int id ? id : -1;
                var instance = columns.Contains("InstanceDisplayName") ? row.Cells["InstanceDisplayName"].Value as string : null;
                var reference = row.Cells["Reference"].Value as string;
                using var frm = new CollectionHealthThresholdsDialog(instanceID, instance, reference);
                frm.ShowDialog(sender);
                if (frm.Saved && sender is IRefreshData refresh)
                {
                    refresh.RefreshData();
                }
            }
        }

        public static SystemReport ReportInstance => CollectionHealthReport.ReportInstance;
    }
}
