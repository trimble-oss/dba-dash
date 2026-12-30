using DBADash;
using DBADashGUI.AgentJobs;
using DBADashGUI.CustomReports;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.ElasticJobs
{
    /// <summary>
    /// Elastic jobs with their status, from the job database of an elastic job agent - the counterpart of <see cref="AgentJobsView"/>.
    ///
    /// <para>Status uses the SQL Agent job thresholds and exclusions (dbo.AgentJobThresholds and dbo.AgentJobExclusions): set for the
    /// job, for the instance - the agent's job database - or at root level, which also applies to SQL Agent jobs.  So the same dialogs
    /// configure them.</para>
    /// </summary>
    internal class ElasticJobsView : CustomReportView
    {
        private ToolStripMenuItem mnuThresholdInstance;
        private ToolStripMenuItem mnuExclusionsInstance;

        public ElasticJobsView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            var tsConfigure = new ToolStripDropDownButton("Configure")
            {
                Name = "tsConfigure",
                ToolTipText = "Configure job thresholds, exclusions & acknowledge errors.  Shared with SQL Agent jobs.",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText
            };

            var mnuThresholdRoot = new ToolStripMenuItem("Configure Root Thresholds") { ToolTipText = "Root thresholds also apply to SQL Agent jobs" };
            mnuThresholdRoot.Click += (_, _) => ConfigureThresholds(-1, Guid.Empty);
            mnuThresholdInstance = new ToolStripMenuItem("Configure Instance Thresholds") { ToolTipText = "Thresholds for the elastic jobs of this job database" };
            mnuThresholdInstance.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigureThresholds(id, Guid.Empty);
            };
            var mnuExclusionsRoot = new ToolStripMenuItem("Configure Root Exclusions") { ToolTipText = "Root exclusions also apply to SQL Agent jobs" };
            mnuExclusionsRoot.Click += (_, _) => ConfigureExclusions(-1);
            mnuExclusionsInstance = new ToolStripMenuItem("Configure Instance Exclusions");
            mnuExclusionsInstance.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigureExclusions(id);
            };
            var mnuAcknowledgeErrors = new ToolStripMenuItem("Acknowledge Errors");
            mnuAcknowledgeErrors.Click += AcknowledgeErrors_Click;
            tsConfigure.DropDownItems.AddRange(new ToolStripItem[] { mnuThresholdInstance, mnuThresholdRoot, mnuExclusionsInstance, mnuExclusionsRoot, mnuAcknowledgeErrors });

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigure);
        }

        private bool TryGetSingleInstanceId(out int id)
        {
            id = -1;
            if (context == null) return false;
            if (context.InstanceID > 0) { id = context.InstanceID; return true; }
            if (context.InstanceIDs.Count == 1) { id = context.InstanceIDs.First(); return true; }
            return false;
        }

        #endregion Toolbar

        #region Configuration

        internal void ConfigureThresholds(int instanceID, Guid jobID)
        {
            AgentJobsView.ConfigureThresholds(instanceID, jobID, this);
        }

        private void ConfigureExclusions(int instanceID)
        {
            var levelName = instanceID == -1 ? "{Root}" : CommonData.GetDBADashContext(instanceID).InstanceName;
            using var frm = new AgentJobExclusionsConfig
            {
                InstanceID = instanceID,
                ConnectionString = Common.ConnectionString,
                LevelName = levelName
            };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                RefreshData();
            }
        }

        private void AcknowledgeErrors_Click(object sender, EventArgs e)
        {
            var grid = Grids.FirstOrDefault();
            if (grid?.DataSource is not DataView { Table: not null } dv) return;
            var warningsAndFailures = dv.Table.Select("JobStatus IN(1,2)");
            if (warningsAndFailures.Length == 0)
            {
                MessageBox.Show("No warnings/failures to acknowledge", "Acknowledge Failures", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (MessageBox.Show($"Are you sure you want to acknowledge {warningsAndFailures.Length} job failure(s)?", "Acknowledge Failures",
                         MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                foreach (var row in warningsAndFailures)
                {
                    AcknowledgeJobErrors((int)row["InstanceID"], (Guid)row["job_id"], false);
                }
                RefreshData();
            }
        }

        private static void AcknowledgeJobErrors(int instanceID, Guid jobId, bool clear)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.ElasticJobErrorAck", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddGuidIfNotEmpty("job_id", jobId);
            cmd.Parameters.AddWithValue("Clear", clear);
            cmd.ExecuteNonQuery();
        }

        #endregion Configuration

        #region Grid post-processing

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            foreach (var grid in Grids)
            {
                grid.LoadColumnLayout(Report.CustomReportResults[grid.ResultSetID].ColumnLayout);
                if (grid.Columns["Configure"] != null)
                {
                    grid.Columns["Configure"].AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells;
                }
                if (subscribedGrids.Add(grid))
                {
                    grid.RowsAdded += JobsGrid_RowsAdded;
                    AddContextMenuItems(grid);
                }
                JobsGrid_RowsAdded(grid, new DataGridViewRowsAddedEventArgs(0, grid.RowCount));
            }

            mnuThresholdInstance.Enabled = TryGetSingleInstanceId(out _);
            mnuExclusionsInstance.Enabled = TryGetSingleInstanceId(out _);
        }

        private readonly HashSet<DBADashDataGridView> subscribedGrids = new();

        /// <summary>The Acknowledge link says what it will do - acknowledge a warning/failure, or clear an acknowledgement</summary>
        private static void JobsGrid_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            if (sender is not DBADashDataGridView grid) return;
            var ackCol = grid.Columns["Acknowledge"];
            if (ackCol == null) return;
            for (var idx = e.RowIndex; idx < e.RowIndex + e.RowCount && idx < grid.RowCount; idx++)
            {
                if (grid.Rows[idx].DataBoundItem is not DataRowView drv) continue;
                if (!drv.Row.Table.Columns.Contains("JobStatus")) continue;
                grid.Rows[idx].Cells[ackCol.Index].Value = (DBADashStatusEnum)drv["JobStatus"] switch
                {
                    DBADashStatusEnum.Critical or DBADashStatusEnum.Warning => "Acknowledge",
                    DBADashStatusEnum.Acknowledged => "Clear",
                    _ => "",
                };
            }
        }

        /// <summary>Start/stop the job - as for SQL Agent jobs (<see cref="AgentJobsView.AddContextMenuItems"/>)</summary>
        private static void AddContextMenuItems(DBADashDataGridView grid)
        {
            grid.CellContextMenu ??= new ContextMenuStrip();
            var strip = grid.CellContextMenu;
            var lblJobName = new ToolStripLabel();
            lblJobName.Font = new Font(lblJobName.Font, FontStyle.Italic);
            var tsStartJob = new ToolStripMenuItem("Start/Stop Job", Properties.Resources.ProjectSystemModelRefresh_16x)
            {
                ToolTipText = "Start the job, or stop (cancel) it while it's running.  Needs the service login to be a member of jobs_admin in the job database."
            };
            var tsHistory = new ToolStripMenuItem("History", Properties.Resources.history);
            var tsJobActions = new ToolStripMenuItem("Elastic Job Actions", Properties.Resources.MonthCalendar_16x);
            tsJobActions.DropDownItems.AddRange(new ToolStripItem[] { lblJobName, new ToolStripSeparator(), tsHistory, tsStartJob });

            DataRowView ClickedRow() => grid.ClickedRowIndex >= 0 && grid.ClickedRowIndex < grid.RowCount
                ? grid.Rows[grid.ClickedRowIndex].DataBoundItem as DataRowView
                : null;

            tsStartJob.Click += (_, _) =>
            {
                if (ClickedRow() is not { } row) return;
                new ElasticJobExecutionDialog((int)row["InstanceID"], (Guid)row["job_id"], AgentJobsView.GetJobName(row)).Show();
            };
            tsHistory.Click += (_, _) =>
            {
                if (ClickedRow() is not { } row) return;
                var instanceId = (int)row["InstanceID"];
                ElasticJobHistoryReport.ShowHistory(CommonData.GetDBADashContext(instanceId), instanceId, (Guid)row["job_id"]);
            };
            strip.Opening += (_, _) =>
            {
                var row = ClickedRow();
                var isJobRow = row != null && row.Row.Table.Columns.Contains("job_id") && row.Row.Table.Columns.Contains("InstanceID");
                tsJobActions.Visible = isJobRow;
                if (!isJobRow) return;
                lblJobName.Text = AgentJobsView.GetJobName(row);
                lblJobName.Visible = !string.IsNullOrEmpty(lblJobName.Text);
                tsStartJob.Visible = DBADashUser.AllowJobExecution;
            };
            strip.Items.Insert(0, new ToolStripSeparator());
            strip.Items.Insert(0, tsJobActions);
        }

        #endregion Grid post-processing

        #region Custom links

        internal sealed class JobConfigureLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not ElasticJobsView view) return;
                var instanceId = row.Cells["InstanceID"].Value as int? ?? -1;
                var jobId = row.Cells["job_id"].Value is Guid g ? g : Guid.Empty;
                view.ConfigureThresholds(instanceId, jobId);
            }
        }

        internal sealed class AcknowledgeLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not ElasticJobsView view || row.DataBoundItem is not DataRowView drv) return;
                var status = (DBADashStatusEnum)drv["JobStatus"];
                if (status is not (DBADashStatusEnum.Critical or DBADashStatusEnum.Warning or DBADashStatusEnum.Acknowledged)) return;
                try
                {
                    AcknowledgeJobErrors((int)drv["InstanceID"], (Guid)drv["job_id"], status == DBADashStatusEnum.Acknowledged);
                    view.RefreshData();
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex);
                }
            }
        }

        internal sealed class MessageLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                Convert.ToString(drv["LastMessage"]).OpenAsTextFile();
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport Instance => ElasticJobsReport.Instance;

        #endregion Report definition
    }
}
