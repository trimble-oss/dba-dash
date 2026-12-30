using DBADash;
using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    /// <summary>
    /// Service Broker monitoring - instances, databases (including conversations), queues and the transmission queue with their status, plus
    /// charts of queue depth, activity and open conversations over the selected date range.  On a database node the activity chart shows
    /// activations for the database as the message counters are instance wide.
    ///
    /// <para>The collection is off by default, so at instance level the tab is only shown where it's enabled or has data
    /// (see <see cref="DBADashContext.HasServiceBroker"/>).  Thresholds are configured at root, instance, database or queue level.</para>
    /// </summary>
    internal class ServiceBrokerView : CustomReportView
    {
        private ToolStripDropDownButton tsConfigure;
        private ToolStripMenuItem configureInstanceThresholdsToolStripMenuItem;
        private ToolStripMenuItem configureDatabaseThresholdsToolStripMenuItem;

        public ServiceBrokerView()
        {
            Report = ReportInstance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            tsConfigure = new ToolStripDropDownButton("Configure")
            {
                Name = "tsConfigure",
                ToolTipText = "Configure Service Broker thresholds",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.Image
            };

            var configureRootThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Root Thresholds");
            configureRootThresholdsToolStripMenuItem.Click += (_, _) => ConfigureThresholds(-1, -1);

            configureInstanceThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Instance Thresholds");
            configureInstanceThresholdsToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id))
                    ConfigureThresholds(id, -1);
            };

            configureDatabaseThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Database Thresholds");
            configureDatabaseThresholdsToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id) && context.DatabaseID > 0)
                    ConfigureThresholds(id, context.DatabaseID);
            };

            tsConfigure.DropDownItems.AddRange(new ToolStripItem[]
            {
                configureRootThresholdsToolStripMenuItem,
                configureInstanceThresholdsToolStripMenuItem,
                configureDatabaseThresholdsToolStripMenuItem
            });

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigure);
        }

        private void UpdateToolbarState()
        {
            configureInstanceThresholdsToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _);
            configureDatabaseThresholdsToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _) && context?.DatabaseID > 0;
        }

        private bool TryGetSingleInstanceId(out int instanceId)
        {
            instanceId = -1;
            if (context == null) return false;
            if (context.InstanceID > 0)
            {
                instanceId = context.InstanceID;
                return true;
            }
            if (context.InstanceIDs.Count == 1)
            {
                instanceId = context.InstanceIDs.First();
                return true;
            }
            return false;
        }

        #endregion Toolbar

        #region Configuration

        public void ConfigureThresholds(int instanceID, int databaseID, string schemaName = "", string queueName = "")
        {
            using var frm = new ServiceBrokerThresholdConfig { InstanceID = instanceID, DatabaseID = databaseID, SchemaName = schemaName, QueueName = queueName };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                RefreshData();
            }
        }

        #endregion Configuration

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            UpdateToolbarState();
        }

        #region Custom links

        /// <summary>Edit thresholds for the queue or database the row is for.</summary>
        internal sealed class EditThresholdLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not ServiceBrokerView view) return;
                var instanceId = (int)row.Cells["InstanceID"].Value;
                var databaseId = (int)row.Cells["DatabaseID"].Value;
                if (selectedTableIndex == ServiceBrokerReport.QueuesTableIndex)
                {
                    // Queue names are only unique within a schema
                    view.ConfigureThresholds(instanceId, databaseId, (string)row.Cells["schema_name"].Value, (string)row.Cells["queue_name"].Value);
                }
                else
                {
                    view.ConfigureThresholds(instanceId, databaseId);
                }
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport ReportInstance => ServiceBrokerReport.ReportInstance;

        #endregion Report definition
    }
}
