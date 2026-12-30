using DBADashGUI.CustomReports;
using System;
using System.Collections.Generic;
using System.Data;
using System.Windows.Forms;

namespace DBADashGUI.ElasticJobs
{
    /// <summary>
    /// The definition of an elastic job (dbo.ElasticJobSteps_Get): its steps, and the members of the target groups they run against.
    /// </summary>
    internal static class ElasticJobStepsReport
    {
        internal sealed class CommandLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                Convert.ToString(drv["command"]).OpenAsTextFile();
            }
        }

        public static SystemReport Instance => ElasticJobSteps.Instance;
    }
}
