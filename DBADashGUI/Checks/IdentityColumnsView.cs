using DBADash;
using DBADashGUI.CustomReports;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    internal class IdentityColumnsView : CustomReportView
    {
        private ToolStripDropDownButton tsConfigure;
        private ToolStripMenuItem configureInstanceThresholdsToolStripMenuItem;
        private ToolStripMenuItem configureDatabaseThresholdsToolStripMenuItem;
        private ToolStripSeparator exclusionsSeparator;
        private ToolStripMenuItem exclusionsRootToolStripMenuItem;
        private ToolStripMenuItem exclusionsInstanceToolStripMenuItem;
        private ToolStripMenuItem exclusionsDatabaseToolStripMenuItem;

        public IdentityColumnsView()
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
                ToolTipText = "Configure Identity Columns thresholds and exclusions",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.Image
            };

            var configureRootThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Root Thresholds");
            configureRootThresholdsToolStripMenuItem.Click += (_, _) => ConfigureThresholds(-1, -1, "");

            configureInstanceThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Instance Thresholds");
            configureInstanceThresholdsToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id))
                    ConfigureThresholds(id, -1, "");
            };

            configureDatabaseThresholdsToolStripMenuItem = new ToolStripMenuItem("Configure Database Thresholds");
            configureDatabaseThresholdsToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id) && context.DatabaseID > 0)
                    ConfigureThresholds(id, context.DatabaseID, "");
            };

            exclusionsRootToolStripMenuItem = new ToolStripMenuItem("Exclusions (Root)")
            {
                ToolTipText = "Exclude tables from identity column monitoring for all instances"
            };
            exclusionsRootToolStripMenuItem.Click += (_, _) => ConfigureExclusions(-1, -1);

            exclusionsInstanceToolStripMenuItem = new ToolStripMenuItem("Exclusions (Instance)")
            {
                ToolTipText = "Exclude tables from identity column monitoring for the selected instance"
            };
            exclusionsInstanceToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id))
                    ConfigureExclusions(id, -1);
            };

            exclusionsDatabaseToolStripMenuItem = new ToolStripMenuItem("Exclusions (Database)")
            {
                ToolTipText = "Exclude tables from identity column monitoring for the selected database"
            };
            exclusionsDatabaseToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id) && context.DatabaseID > 0)
                    ConfigureExclusions(id, context.DatabaseID);
            };

            exclusionsSeparator = new ToolStripSeparator();

            tsConfigure.DropDownItems.AddRange(new ToolStripItem[]
            {
                configureRootThresholdsToolStripMenuItem,
                configureInstanceThresholdsToolStripMenuItem,
                configureDatabaseThresholdsToolStripMenuItem,
                exclusionsSeparator,
                exclusionsRootToolStripMenuItem,
                exclusionsInstanceToolStripMenuItem,
                exclusionsDatabaseToolStripMenuItem
            });

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigure);
        }

        private void UpdateToolbarState()
        {
            configureInstanceThresholdsToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _);
            configureDatabaseThresholdsToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _) && context?.DatabaseID > 0;
            // Exclusion config is available to admins and the App role only (not AppReadOnly).
            var canConfigExclusions = DBADashUser.IsAdmin || DBADashUser.Roles.Contains("App");
            exclusionsSeparator.Visible = canConfigExclusions;
            exclusionsRootToolStripMenuItem.Visible = canConfigExclusions;
            exclusionsInstanceToolStripMenuItem.Visible = canConfigExclusions;
            exclusionsDatabaseToolStripMenuItem.Visible = canConfigExclusions;
            exclusionsInstanceToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _);
            exclusionsDatabaseToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _) && context?.DatabaseID > 0;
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

        public void ConfigureThresholds(int instanceID, int databaseID, string objectName)
        {
            using var frm = new IdentityColumnsThresholdConfig { InstanceID = instanceID, DatabaseID = databaseID, ObjectName = objectName };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                RefreshData();
            }
        }

        private void ConfigureExclusions(int instanceId, int databaseId)
        {
            var instanceName = instanceId == -1
                ? null
                : CommonData.Instances?.Rows.Cast<DataRow>()
                    .FirstOrDefault(r => r.Field<int>("InstanceID") == instanceId)?
                    .Field<string>("InstanceDisplayName") ?? instanceId.ToString();
            var levelName = databaseId == -1 ? instanceName : instanceName + " \\ " + context.DatabaseName;
            using var frm = new IdentityColumnExclusionsConfig { InstanceID = instanceId, DatabaseID = databaseId, LevelName = levelName };
            if (frm.ShowDialog() == DialogResult.OK)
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

        internal sealed class EditThresholdLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not IdentityColumnsView view) return;
                var instanceId = (int)row.Cells["InstanceID"].Value;
                var databaseId = (int)row.Cells["DatabaseID"].Value;
                var objectName = (string)row.Cells["object_name"].Value;
                view.ConfigureThresholds(instanceId, databaseId, objectName);
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport ReportInstance => IdentityColumnsReport.ReportInstance;

        #endregion Report definition
    }
}
