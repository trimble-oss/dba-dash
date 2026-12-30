using DBADash;
using DBADashGUI.CustomReports;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.ElasticJobs
{
    /// <summary>
    /// Execution history of an elastic job (dbo.ElasticJobHistory_Get) - the counterpart of the SQL Agent job history report.
    /// One row per job execution by default, with a link to its executions against each target.
    /// </summary>
    internal static class ElasticJobHistoryReport
    {
        internal sealed class MessageLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                Convert.ToString(drv["last_message"]).OpenAsTextFile();
            }
        }

        /// <summary>The executions of the job execution's steps against each target</summary>
        internal sealed class ViewTargetsLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                ShowExecution(context, (int)drv["InstanceID"], (Guid)drv["job_id"], (Guid)drv["job_execution_id"], sender);
            }
        }

        /// <summary>
        /// Show the executions of a job execution's steps against each target.  In place of the report in <paramref name="sender"/>
        /// where it's a report view (Ctrl+click for a new window) - otherwise in a new window.
        /// </summary>
        internal static void ShowExecution(DBADashContext context, int instanceId, Guid jobId, Guid jobExecutionId, ContainerControl sender)
        {
            var report = TargetsInstance;
            var newContext = (DBADashContext)context.Clone();
            newContext.Report = report;
            var customParams = report.GetCustomSqlParameters();
            SetParam(customParams, "@InstanceID", instanceId);
            SetParam(customParams, "@JobID", jobId);
            SetParam(customParams, "@job_execution_id", jobExecutionId);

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

        /// <summary>Show the execution history of a job in a new window</summary>
        internal static void ShowHistory(DBADashContext context, int instanceId, Guid jobId)
        {
            var report = Instance;
            var newContext = (DBADashContext)context.Clone();
            newContext.Report = report;
            var customParams = report.GetCustomSqlParameters();
            SetParam(customParams, "@InstanceID", instanceId);
            SetParam(customParams, "@JobID", jobId);
            var viewer = new CustomReportViewer { Context = newContext, CustomParams = customParams };
            viewer.ShowSingleInstance();
        }

        private static void SetParam(List<CustomSqlParameter> customParams, string name, object value)
        {
            var p = customParams.FirstOrDefault(p => p.Param.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (p == null) return;
            p.Param.Value = value;
            p.UseDefaultValue = false;
        }

        public static SystemReport Instance => ElasticJobHistory.Instance;

        private static SystemReport TargetsInstance => ElasticJobHistory.TargetsInstance;
    }
}
