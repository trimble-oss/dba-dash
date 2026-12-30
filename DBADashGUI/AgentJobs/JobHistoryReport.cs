using DBADashGUI.CustomReports;
using DBADashGUI.Performance;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.AgentJobs
{
    internal static class JobHistoryReport
    {
        internal sealed class RunDurationLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                var from = ((DateTime)drv["RunDateTime"]).ToUniversalTime();
                var to = from.AddSeconds(Convert.ToDouble(drv["RunDurationSec"]));
                var instanceId = (int)drv["InstanceID"];
                var jobId = (Guid)drv["job_id"];
                var viewer = new RunningQueriesViewer { SnapshotDateFrom = from, SnapshotDateTo = to, InstanceID = instanceId, JobId = jobId };
                viewer.ShowSingleInstance();
            }
        }

        internal sealed class MessageLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                Convert.ToString(drv["message"]).OpenAsTextFile();
            }
        }

        internal sealed class ViewStepsLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;

                var report = StepsInstance;
                var newContext = (DBADashContext)context.Clone();
                newContext.Report = report;
                var customParams = report.GetCustomSqlParameters();

                // Set @instance_id to filter to this specific execution
                var pInstanceId = customParams.FirstOrDefault(p => p.Param.ParameterName == "@instance_id");
                if (pInstanceId != null)
                {
                    pInstanceId.Param.Value = (int)drv["instance_id"];
                    pInstanceId.UseDefaultValue = false;
                }

                // Set @StepID to NULL to show all steps
                var pStepId = customParams.FirstOrDefault(p => p.Param.ParameterName == "@StepID");
                if (pStepId != null)
                {
                    pStepId.Param.Value = DBNull.Value;
                    pStepId.UseDefaultValue = false;
                }

                // Carry forward @InstanceID and @JobID
                var pInstId = customParams.FirstOrDefault(p => p.Param.ParameterName == "@InstanceID");
                if (pInstId != null)
                {
                    pInstId.Param.Value = (int)drv["InstanceID"];
                    pInstId.UseDefaultValue = false;
                }
                var pJobId = customParams.FirstOrDefault(p => p.Param.ParameterName == "@JobID");
                if (pJobId != null)
                {
                    pJobId.Param.Value = (Guid)drv["job_id"];
                    pJobId.UseDefaultValue = false;
                }

                if (Control.ModifierKeys.HasFlag(Keys.Control) || sender is not CustomReportView view)
                {
                    var viewer = new CustomReportViewer { Context = newContext, CustomParams = customParams };
                    viewer.ShowSingleInstance();
                }
                else
                {
                    view.PushNavigationState();
                    view.Report = report;
                    _ = view.SetContext(newContext, customParams);
                }
            }
        }

        public static SystemReport Instance => JobHistory.Instance;

        private static SystemReport StepsInstance => JobHistory.StepsInstance;
    }
}
