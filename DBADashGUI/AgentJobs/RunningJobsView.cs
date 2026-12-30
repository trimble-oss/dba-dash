using DBADash;
using DBADashGUI.CustomReports;
using DBADashGUI.Performance;
using Humanizer;
using System;
using System.Collections.Generic;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.AgentJobs
{
    internal class RunningJobsView : CustomReportView
    {
        public RunningJobsView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
        }

        #region Grid post-processing

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            foreach (var grid in Grids)
            {
                grid.CellFormatting -= Grid_CellFormatting;
                grid.CellFormatting += Grid_CellFormatting;
            }
        }

        // Shows the estimated completion date with a humanized "+/- time from now" suffix and colors it
        // based on whether the estimate has already passed - custom text composition that doesn't fit the
        // declarative ColumnMetadata/CellHighlightingRuleSet model, so it's applied here instead.
        private static void Grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (sender is not DataGridView grid || e.RowIndex < 0) return;
            if (grid.Columns[e.ColumnIndex].Name != RunningJobsReport.EstimatedCompletionColumn) return;
            if (e.Value is not DateTime estimatedCompletion) return;

            var ts = estimatedCompletion.Subtract(DateTime.Now);
            e.Value = estimatedCompletion + " (" + (ts.Ticks > 0 ? "+" : "-") + ts.Humanize(2) + ")";
            e.CellStyle.SetStatusColor(ts.Ticks > 0 ? DBADashStatusEnum.OK : DBADashStatusEnum.Warning);
            e.FormattingApplied = true;
        }

        #endregion Grid post-processing

        #region Custom links

        internal sealed class RunningTimeLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.Cells["start_execution_date_utc"].Value.DBNullToNull() is not DateTime start) return;
                var instanceId = (int)row.Cells["InstanceID"].Value;
                var jobId = (Guid)row.Cells["job_id"].Value;
                var frm = new RunningQueriesViewer
                {
                    SnapshotDateFrom = start.ToUniversalTime(),
                    SnapshotDateTo = DateTime.UtcNow,
                    InstanceID = instanceId,
                    JobId = jobId
                };
                frm.ShowSingleInstance();
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport Instance => RunningJobsReport.Instance;

        #endregion Report definition
    }
}
