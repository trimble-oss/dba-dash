using DBADash;
using DBADashGUI.CustomReports;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.Backups
{
    /// <summary>
    /// Backups tab implemented as a system report.  Inherits from <see cref="CustomReportView"/> to reuse the
    /// standard report toolbar (copy/excel/refresh/column chooser), trigger collections, status/snapshot
    /// highlighting, drill-down navigation and back button, while adding the Backups specific status filter and
    /// threshold configuration.  Modelled on <see cref="LogShipping.LogShippingView"/>.
    ///
    /// The summary + database detail are served by a single proc (dbo.BackupReport_Get) returning two result
    /// sets.  Drilling into a single database swaps to a separate report wrapping dbo.LastBackup_Get to show the
    /// individual backup history for that database.
    /// </summary>
    internal class BackupsView : CustomReportView
    {
        private ToolStripDropDownButton tsConfigureBackups;
        private ToolStripMenuItem mnuThresholdInstance;

        public BackupsView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            tsConfigureBackups = new ToolStripDropDownButton("Configure")
            {
                Name = "tsConfigureBackups",
                ToolTipText = "Configure backup thresholds",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText
            };

            var mnuThresholdRoot = new ToolStripMenuItem("Thresholds (Root)");
            mnuThresholdRoot.Click += (_, _) => ConfigureThresholds(-1, -1);
            mnuThresholdInstance = new ToolStripMenuItem("Thresholds (Instance)");
            mnuThresholdInstance.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigureThresholds(id, -1);
            };
            tsConfigureBackups.DropDownItems.AddRange(new ToolStripItem[] { mnuThresholdRoot, mnuThresholdInstance });

            // Insert just after the Parameters button.  The status filter is added by the base class (the report
            // sets ShowStatusFilter) and sits immediately before this Configure button.
            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigureBackups);
        }

        private void UpdateToolbarState()
        {
            // The configure control only applies to the backup summary + detail report.  When we drill into the
            // per-database backup history (a different proc) it is hidden.  The status filter is shown/hidden by the
            // base class based on the report's ShowStatusFilter flag.
            tsConfigureBackups.Visible = Report?.ProcedureName == BackupsReport.BackupReportProcedureName;
            mnuThresholdInstance.Enabled = TryGetSingleInstanceId(out _);
        }

        #endregion Toolbar

        #region Parameters

        /// <summary>
        /// Sets the @InstanceID drill-down parameter.  Replaces the parameter object (rather than mutating it) so
        /// the shallow-copied navigation state retains the original value for back-navigation.
        /// </summary>
        private void SetInstanceIDParam(int instanceId)
        {
            var idx = customParams.FindIndex(p =>
                p.Param.ParameterName.Equals("@InstanceID", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            var existing = customParams[idx];
            customParams[idx] = new CustomSqlParameter
            {
                Param = new SqlParameter
                {
                    ParameterName = existing.Param.ParameterName,
                    SqlDbType = existing.Param.SqlDbType,
                    Value = instanceId
                },
                UseDefaultValue = false
            };
        }

        /// <summary>
        /// Determines the single instance currently in scope, taking drill-down state into account.
        /// </summary>
        private bool TryGetSingleInstanceId(out int instanceId)
        {
            instanceId = -1;
            var drill = customParams?.FirstOrDefault(p =>
                p.Param.ParameterName.Equals("@InstanceID", StringComparison.OrdinalIgnoreCase) && !p.UseDefaultValue);
            if (drill?.Param.Value is int drilledId && drilledId > 0)
            {
                instanceId = drilledId;
                return true;
            }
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

        #endregion Parameters

        #region Configuration dialogs

        public void ConfigureThresholds(int instanceId, int databaseId)
        {
            using var frm = new BackupThresholdsConfig { InstanceID = instanceId, DatabaseID = databaseId };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                RefreshData();
            }
        }

        #endregion Configuration dialogs

        #region Grid post-processing

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            UpdateToolbarState();
        }

        #endregion Grid post-processing

        #region Custom links

        /// <summary>
        /// Drill down from the instance summary to a single instance, narrowing both result sets in place.
        /// </summary>
        internal sealed class BackupInstanceDrillDownLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not BackupsView view) return;
                if (row.Cells["InstanceID"].Value.DBNullToNull() is not int instanceId || instanceId <= 0) return;

                view.PushNavigationState();
                view.DrillDownGridFilters = null;
                view.SetInstanceIDParam(instanceId);
                // Focusing a single instance shows all of its databases.
                if (view.StatusFilter is { } filter)
                {
                    filter.Critical = true;
                    filter.Warning = true;
                    filter.NA = true;
                    filter.OK = true;
                }
                view.RefreshData();
            }
        }

        /// <summary>
        /// Opens the threshold configuration dialog for the clicked row.  When <see cref="DatabaseLevel"/> is set
        /// the database threshold is configured, otherwise the instance-level threshold.
        /// </summary>
        internal sealed class BackupConfigureThresholdLink : NavigableLinkColumnInfo
        {
            public bool DatabaseLevel { get; init; }

            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not BackupsView view) return;
                var instanceId = row.Cells["InstanceID"].Value.DBNullToNull() as int? ?? -1;
                var databaseId = DatabaseLevel
                    ? row.Cells["DatabaseID"].Value.DBNullToNull() as int? ?? -1
                    : -1;
                view.ConfigureThresholds(instanceId, databaseId);
            }
        }

        #endregion Custom links

        #region Report definition

        // Status coloring: the displayed cell is colored from the (hidden) status column value.
        // Count coloring: the count cell shows the given status color when greater than zero, otherwise N/A.
        // Configure link bolding: bold when a threshold is explicitly configured at that level (matching the
        // styling in the legacy BackupsControl).
        // Flag coloring: warning when the flag is set.
        public static SystemReport Instance => BackupsReport.Instance;

        /// <summary>
        /// Per-database backup history, reached by drilling into a database from the detail grid.  Wraps the
        /// legacy dbo.LastBackup_Get proc.
        /// </summary>
        private static SystemReport LastBackupReport => BackupsReport.LastBackupReport;

        #endregion Report definition
    }
}
