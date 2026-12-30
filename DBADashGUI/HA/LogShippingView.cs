using DBADash;
using DBADashGUI.CustomReports;
using DBADashGUI.HA;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.LogShipping
{
    /// <summary>
    /// Log Shipping tab implemented as a system report.  Inherits from <see cref="CustomReportView"/> to reuse
    /// the standard report toolbar (copy/excel/refresh/column chooser), trigger collections, status/snapshot
    /// highlighting, drill-down navigation and back button, while adding the Log Shipping specific status filter
    /// and threshold/metric configuration.  Modelled on <see cref="DBFiles.SpaceTracking"/>.
    /// </summary>
    internal class LogShippingView : CustomReportView
    {
        private ToolStripMenuItem mnuMetricsRoot;
        private ToolStripMenuItem mnuMetricsInstance;
        private ToolStripMenuItem mnuThresholdInstance;
        private ToolStripSeparator mnuConfigureSeparator;
        private ToolStripMenuItem mnuPairs;
        private ToolStripMenuItem mnuExclusionsRoot;
        private ToolStripMenuItem mnuExclusionsInstance;
        private ToolStripSeparator mnuExclusionsSeparator;
        private ToolStripSeparator mnuPairsSeparator;
        private ToolStripButton tsSetPrimary;

        public LogShippingView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            var tsConfigureLS = new ToolStripDropDownButton("Configure")
            {
                Name = "tsConfigureLogShipping",
                ToolTipText = "Configure Log Shipping thresholds and metric collection",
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

            mnuMetricsRoot = new ToolStripMenuItem("Metric Collection (Root)");
            mnuMetricsRoot.Click += (_, _) => ConfigureMetrics(-1);
            mnuMetricsInstance = new ToolStripMenuItem("Metric Collection (Instance)");
            mnuMetricsInstance.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigureMetrics(id);
            };

            mnuPairs = new ToolStripMenuItem("Log Shipping Pairs (Missing Databases)")
            {
                ToolTipText = "Configure primary/secondary instance pairs to alert on databases that are not log shipped"
            };
            mnuPairs.Click += (_, _) => ConfigurePairs();

            mnuExclusionsRoot = new ToolStripMenuItem("Exclusions (Root)")
            {
                ToolTipText = "Exclude databases from log shipping monitoring for all instances"
            };
            mnuExclusionsRoot.Click += (_, _) => ConfigureExclusions(-1);
            mnuExclusionsInstance = new ToolStripMenuItem("Exclusions (Instance)")
            {
                ToolTipText = "Exclude databases from log shipping monitoring for the selected (secondary) instance"
            };
            mnuExclusionsInstance.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigureExclusions(id);
            };
            mnuExclusionsSeparator = new ToolStripSeparator();

            mnuConfigureSeparator = new ToolStripSeparator();
            mnuPairsSeparator = new ToolStripSeparator();
            tsConfigureLS.DropDownItems.AddRange(new ToolStripItem[]
            {
                mnuThresholdRoot, mnuThresholdInstance, mnuExclusionsSeparator, mnuExclusionsRoot, mnuExclusionsInstance,
                mnuConfigureSeparator, mnuMetricsRoot, mnuMetricsInstance, mnuPairsSeparator, mnuPairs
            });

            // Insert just after the Parameters button.  The status filter is added by the base class (the report
            // sets ShowStatusFilter) and sits immediately before this Configure button.
            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigureLS);

            tsSetPrimary = new ToolStripButton("Set Primary")
            {
                Name = "tsSetPrimary",
                ToolTipText = "Configure the log shipping primary for this instance to alert on databases that are not log shipped",
                Image = Properties.Resources.AddConnection_16x,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Visible = false
            };
            tsSetPrimary.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id)) ConfigurePairs(id);
            };
            ToolStrip.Items.Insert(insertAt + 1, tsSetPrimary);
        }

        private void UpdateToolbarState()
        {
            var hasSingle = TryGetSingleInstanceId(out var instanceId);
            // Metric collection, exclusion & log shipping pair config is available to admins and the App role only (not AppReadOnly).
            var canConfigMetrics = DBADashUser.IsAdmin || DBADashUser.Roles.Contains("App");
            mnuMetricsRoot.Visible = canConfigMetrics;
            mnuMetricsInstance.Visible = canConfigMetrics;
            mnuConfigureSeparator.Visible = canConfigMetrics;
            mnuPairs.Visible = canConfigMetrics;
            mnuPairsSeparator.Visible = canConfigMetrics;
            mnuExclusionsRoot.Visible = canConfigMetrics;
            mnuExclusionsInstance.Visible = canConfigMetrics;
            mnuExclusionsSeparator.Visible = canConfigMetrics;
            mnuExclusionsInstance.Enabled = hasSingle;
            mnuMetricsInstance.Enabled = hasSingle;
            mnuThresholdInstance.Enabled = hasSingle;
            tsSetPrimary.Visible = canConfigMetrics && hasSingle && IsPrimaryNotConfigured(instanceId);
        }

        /// <summary>
        /// True if the instance has log shipped databases (a row in the summary) but no primary configured in the log
        /// shipping pairs.
        /// </summary>
        private bool IsPrimaryNotConfigured(int instanceId)
        {
            if (reportDS == null || reportDS.Tables.Count == 0) return false;
            var row = reportDS.Tables[0].Rows.Cast<DataRow>()
                .FirstOrDefault(r => r.Field<int>("InstanceID") == instanceId);
            return row != null && row["PrimaryInstances"] == DBNull.Value;
        }

        #endregion Toolbar

        #region Parameters

        /// <summary>
        /// Sets the @InstanceID drill-down parameter.  Replaces the parameter object (rather than mutating it)
        /// so the shallow-copied navigation state retains the original value for back-navigation.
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
            using var frm = new LogShippingThresholdsConfig { InstanceID = instanceId, DatabaseID = databaseId };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                RefreshData();
            }
        }

        private void ConfigurePairs(int? secondaryInstanceId = null)
        {
            using var frm = new LogShippingPairsConfig { SecondaryInstanceID = secondaryInstanceId };
            frm.ShowDialog();
            if (frm.HasChanges)
            {
                RefreshData();
            }
        }

        private void ConfigureExclusions(int instanceId)
        {
            var levelName = instanceId == -1
                ? null
                : CommonData.Instances?.Rows.Cast<DataRow>()
                    .FirstOrDefault(r => r.Field<int>("InstanceID") == instanceId)?
                    .Field<string>("InstanceDisplayName");
            using var frm = new LogShippingExclusionsConfig { InstanceID = instanceId, LevelName = levelName };
            if (frm.ShowDialog() == DialogResult.OK)
            {
                RefreshData();
            }
        }

        private static void ConfigureMetrics(int instanceId)
        {
            using var metricsConfig = new RepositoryMetricsConfig
            {
                InstanceID = instanceId,
                MetricType = RepositoryMetricsConfig.RepositoryMetricTypes.LogShipping
            };
            metricsConfig.ShowDialog();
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
        internal sealed class LogShippingInstanceDrillDownLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not LogShippingView view) return;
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
        internal sealed class LogShippingConfigureThresholdLink : NavigableLinkColumnInfo
        {
            public bool DatabaseLevel { get; init; }

            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not LogShippingView view) return;
                var instanceId = row.Cells["InstanceID"].Value.DBNullToNull() as int? ?? -1;
                var databaseId = -1;
                if (DatabaseLevel)
                {
                    // Databases missing from the secondary have no DatabaseID (and no link text).  Don't fall back to
                    // configuring the instance level thresholds from a database row.
                    if (row.Cells["DatabaseID"].Value.DBNullToNull() is not int id) return;
                    databaseId = id;
                }
                view.ConfigureThresholds(instanceId, databaseId);
            }
        }

        #endregion Custom links

        #region Report definition

        // Status coloring: the displayed cell is colored from the (hidden) status column value.
        // Configure link bolding: bold when a threshold is explicitly configured at that level (matching the
        // styling in the legacy LogShippingControl).
        public static SystemReport Instance => LogShippingReport.Instance;

        #endregion Report definition
    }
}
