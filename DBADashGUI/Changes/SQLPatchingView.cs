using DBADash;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashGUI.Theme;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.Changes
{
    internal class SQLPatchingView : CustomReportView
    {
        private ToolStripMenuItem thresholdsToolStripMenuItem;
        private ToolStripMenuItem sPBehindWarningToolStripMenuItem;
        private ToolStripMenuItem sPBehindCriticalToolStripMenuItem;
        private ToolStripMenuItem cUBehindWarningToolStripMenuItem;
        private ToolStripMenuItem cUBehindCriticalToolStripMenuItem;
        private ToolStripMenuItem daysUntilSupportEndsWarningToolStripMenuItem;
        private ToolStripMenuItem daysUntilSupportEndsCriticalToolStripMenuItem;
        private ToolStripMenuItem daysUntilMainstreamSupportEndsWarningToolStripMenuItem;
        private ToolStripMenuItem daysUntilMainstreamSupportEndsCriticalToolStripMenuItem;
        private ToolStripMenuItem buildReferenceAgeWarningThresholdToolStripMenuItem;
        private ToolStripMenuItem buildReferenceAgeCriticalThresholdToolStripMenuItem;
        private ToolStripMenuItem buildReferenceUpdateExclusionPeriodToolStripMenuItem;
        private ToolStripButton tsUpdateBuildReference;

        public SQLPatchingView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            var tsConfig = new ToolStripDropDownButton("Configure")
            {
                Name = "tsConfigureSQLPatching",
                ToolTipText = "Configure SQL Patching thresholds",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.Image
            };

            thresholdsToolStripMenuItem = new ToolStripMenuItem("Thresholds");

            sPBehindWarningToolStripMenuItem = new ToolStripMenuItem { Tag = "GUISPBehindWarningThreshold" };
            sPBehindCriticalToolStripMenuItem = new ToolStripMenuItem { Tag = "GUISPBehindCriticalThreshold" };
            cUBehindWarningToolStripMenuItem = new ToolStripMenuItem { Tag = "GUICUBehindWarningThreshold" };
            cUBehindCriticalToolStripMenuItem = new ToolStripMenuItem { Tag = "GUICUBehindCriticalThreshold" };
            daysUntilSupportEndsWarningToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIDaysUntilSupportEndsWarningThreshold" };
            daysUntilSupportEndsCriticalToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIDaysUntilSupportEndsCriticalThreshold" };
            daysUntilMainstreamSupportEndsWarningToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIDaysUntilMainstreamSupportEndsWarningThreshold" };
            daysUntilMainstreamSupportEndsCriticalToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIDaysUntilMainstreamSupportEndsCriticalThreshold" };
            buildReferenceAgeWarningThresholdToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIBuildReferenceAgeWarningThreshold" };
            buildReferenceAgeCriticalThresholdToolStripMenuItem = new ToolStripMenuItem { Tag = "GUIBuildReferenceAgeCriticalThreshold" };
            buildReferenceUpdateExclusionPeriodToolStripMenuItem = new ToolStripMenuItem
            {
                Tag = "GUIBuildReferenceUpdateExclusionPeriod",
                ToolTipText = "Don't show a build reference is out of date warning if we have checked for updates in X days"
            };

            var resetToDefault = new ToolStripMenuItem("Reset to Default");
            resetToDefault.Click += ResetToDefaultToolStripMenuItem_Click;

            foreach (var item in new[]
            {
                sPBehindWarningToolStripMenuItem, sPBehindCriticalToolStripMenuItem,
                cUBehindWarningToolStripMenuItem, cUBehindCriticalToolStripMenuItem,
                daysUntilSupportEndsWarningToolStripMenuItem, daysUntilSupportEndsCriticalToolStripMenuItem,
                daysUntilMainstreamSupportEndsWarningToolStripMenuItem, daysUntilMainstreamSupportEndsCriticalToolStripMenuItem,
                buildReferenceAgeWarningThresholdToolStripMenuItem, buildReferenceAgeCriticalThresholdToolStripMenuItem,
                buildReferenceUpdateExclusionPeriodToolStripMenuItem
            })
            {
                item.Click += SetThreshold_Click;
            }

            thresholdsToolStripMenuItem.DropDownItems.AddRange(new ToolStripItem[]
            {
                sPBehindWarningToolStripMenuItem, sPBehindCriticalToolStripMenuItem,
                cUBehindWarningToolStripMenuItem, cUBehindCriticalToolStripMenuItem,
                daysUntilSupportEndsWarningToolStripMenuItem, daysUntilSupportEndsCriticalToolStripMenuItem,
                daysUntilMainstreamSupportEndsWarningToolStripMenuItem, daysUntilMainstreamSupportEndsCriticalToolStripMenuItem,
                buildReferenceAgeWarningThresholdToolStripMenuItem, buildReferenceAgeCriticalThresholdToolStripMenuItem,
                buildReferenceUpdateExclusionPeriodToolStripMenuItem,
                new ToolStripSeparator(),
                resetToDefault
            });

            tsConfig.DropDownItems.Add(thresholdsToolStripMenuItem);

            var tsViewBuildReference = new ToolStripButton("Build Reference")
            {
                Name = "tsViewBuildReference",
                Image = Properties.Resources.Table_16x,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText
            };
            tsViewBuildReference.Click += (_, _) =>
            {
                BuildReferenceViewer buildViewer = new();
                buildViewer.ShowSingleInstance();
            };

            tsUpdateBuildReference = new ToolStripButton("Update Build Reference")
            {
                Name = "tsUpdateBuildReference",
                Image = Properties.Resources.CloudDownload_16x,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText
            };
            tsUpdateBuildReference.Click += TsUpdateBuildReference_Click;

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfig);
            ToolStrip.Items.Insert(insertAt + 1, tsViewBuildReference);
            ToolStrip.Items.Insert(insertAt + 2, tsUpdateBuildReference);

            SetThresholdsMenuText();
        }

        private void SetThresholdsMenuText()
        {
            sPBehindCriticalToolStripMenuItem.Text = $"SP Behind Critical ({Config.SPBehindCriticalThreshold})";
            sPBehindWarningToolStripMenuItem.Text = $"SP Behind Warning ({Config.SPBehindWarningThreshold})";
            cUBehindCriticalToolStripMenuItem.Text = $"CU Behind Critical ({Config.CUBehindCriticalThreshold})";
            cUBehindWarningToolStripMenuItem.Text = $"CU Behind Warning ({Config.CUBehindWarningThreshold})";
            daysUntilMainstreamSupportEndsCriticalToolStripMenuItem.Text = $"Days Until Mainstream Support Ends Critical ({Config.DaysUntilMainstreamSupportEndsCriticalThreshold})";
            daysUntilMainstreamSupportEndsWarningToolStripMenuItem.Text = $"Days Until Mainstream Support Ends Warning ({Config.DaysUntilMainstreamSupportEndsWarningThreshold})";
            daysUntilSupportEndsCriticalToolStripMenuItem.Text = $"Days Until Support Ends Critical ({Config.DaysUntilSupportEndsCriticalThreshold})";
            daysUntilSupportEndsWarningToolStripMenuItem.Text = $"Days Until Support Ends Warning ({Config.DaysUntilSupportEndsWarningThreshold})";
            buildReferenceAgeCriticalThresholdToolStripMenuItem.Text = $"Build Reference Age Critical Threshold ({Config.BuildReferenceAgeCriticalThreshold})";
            buildReferenceAgeWarningThresholdToolStripMenuItem.Text = $"Build Reference Age Warning Threshold ({Config.BuildReferenceAgeWarningThreshold})";
            buildReferenceUpdateExclusionPeriodToolStripMenuItem.Text = $"Build Reference Update Exclusion Period ({Config.BuildReferenceUpdateExclusionPeriod})";
        }

        #endregion Toolbar

        #region Toolbar event handlers

        private void SetThreshold_Click(object sender, EventArgs e)
        {
            var item = (ToolStripMenuItem)sender;
            var setting = item.Tag!.ToString();
            var value = Convert.ToString(RepositorySettings.GetIntSetting(setting, Common.ConnectionString));
            PromptUpdateThreshold(setting, value, item.Text);
        }

        private void PromptUpdateThreshold(string setting, string currentValue, string title)
        {
            try
            {
                if (CommonShared.ShowInputDialog(ref currentValue, title) != DialogResult.OK) return;
                if (string.IsNullOrEmpty(currentValue))
                {
                    RepositorySettings.UpdateSetting(setting, null, Common.ConnectionString);
                }
                else if (int.TryParse(currentValue, out var intValue))
                {
                    RepositorySettings.UpdateSetting(setting, intValue, Common.ConnectionString);
                }
                else
                {
                    MessageBox.Show("Invalid value", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Config.RefreshConfig();
                RefreshData();
                SetThresholdsMenuText();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private void ResetToDefaultToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show("Reset thresholds to default values?", "Reset", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var itm in thresholdsToolStripMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (itm.Tag == null) continue;
                RepositorySettings.UpdateSetting(itm.Tag.ToString(), null, Common.ConnectionString);
            }
            Config.RefreshConfig();
            RefreshData();
            SetThresholdsMenuText();
        }

        private async void TsUpdateBuildReference_Click(object sender, EventArgs e)
        {
            try
            {
                await DBADash.BuildReference.UpdateAsync(Common.ConnectionString);
                RefreshData();
                MessageBox.Show("Build reference updated", "Updated", MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error updating build reference");
            }
        }

        #endregion Toolbar event handlers

        #region Grid post-processing

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            foreach (var grid in Grids)
            {
                if (grid.ResultSetID == 0)
                {
                    grid.RowsAdded -= Grid_RowsAdded;
                    grid.RowsAdded += Grid_RowsAdded;
                    ApplyVersionInfoStyling(grid, 0, grid.RowCount);
                    UpdateBuildReferenceStatus(grid);
                }
            }
        }

        // Status here is computed from live, admin-configurable Config.*Threshold settings rather than a
        // precomputed DB status column, so it doesn't fit the declarative CellHighlightingRuleSet model (whose
        // rule values are fixed at definition time). This is hooked to RowsAdded (rather than a one-shot pass)
        // so formatting survives grid sorting, since sorting a bound DataGridView resets and re-adds all rows.
        private void Grid_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            if (sender is DBADashDataGridView grid)
            {
                ApplyVersionInfoStyling(grid, e.RowIndex, e.RowCount);
            }
        }

        private static void ApplyVersionInfoStyling(DBADashDataGridView grid, int startIndex, int rowCount)
        {
            var thresholds = new PatchingThresholds
            {
                SPBehindWarning = Config.SPBehindWarningThreshold,
                SPBehindCritical = Config.SPBehindCriticalThreshold,
                CUBehindWarning = Config.CUBehindWarningThreshold,
                CUBehindCritical = Config.CUBehindCriticalThreshold,
                SupportEndsWarning = Config.DaysUntilSupportEndsWarningThreshold,
                SupportEndsCritical = Config.DaysUntilSupportEndsCriticalThreshold,
                MainstreamSupportEndsWarning = Config.DaysUntilMainstreamSupportEndsWarningThreshold,
                MainstreamSupportEndsCritical = Config.DaysUntilMainstreamSupportEndsCriticalThreshold
            };
            for (var idx = startIndex; idx < startIndex + rowCount && idx < grid.Rows.Count; idx++)
            {
                if (grid.Rows[idx].DataBoundItem is DataRowView drv) grid.Rows[idx].ApplyCells(SystemReportCells.GetPatching(drv.Row, thresholds));
            }
        }

        private void UpdateBuildReferenceStatus(DBADashDataGridView grid)
        {
            if (grid.Rows.Count <= 0) return;
            if (grid.Rows[0].DataBoundItem is not DataRowView drv) return;
            if (!drv.Row.Table.Columns.Contains("BuildReferenceVersion")) return;

            if (drv["BuildReferenceVersion"].DBNullToNull() is not DateTime versionDate
                || drv["BuildReferenceUpdated"].DBNullToNull() is not DateTime updatedDate)
            {
                tsUpdateBuildReference.Text = "Update Build Reference";
                tsUpdateBuildReference.ForeColor = DashColors.TrimbleBlue;
                return;
            }

            tsUpdateBuildReference.Text = "Update Build Reference (" + versionDate.ToShortDateString() + ")";
            tsUpdateBuildReference.ToolTipText = "Build Reference provided by dbatools (https://dbatools.io/). Click to update.\nBuild Reference Version: " + versionDate.ToShortDateString() + "\nLast Update Check: " + updatedDate.ToShortDateString();
            var buildReferenceAge = DateTime.UtcNow.Subtract(versionDate).TotalDays;
            var buildReferenceDaysSinceUpdate = DateTime.UtcNow.Subtract(updatedDate).TotalDays;

            if (buildReferenceAge > Config.BuildReferenceAgeCriticalThreshold)
            {
                tsUpdateBuildReference.ForeColor = buildReferenceDaysSinceUpdate <= Config.BuildReferenceUpdateExclusionPeriod ? DashColors.TrimbleBlue : DashColors.Fail;
            }
            else if (buildReferenceAge > Config.BuildReferenceAgeWarningThreshold)
            {
                tsUpdateBuildReference.ForeColor = buildReferenceDaysSinceUpdate <= Config.BuildReferenceUpdateExclusionPeriod ? DashColors.TrimbleBlue : DashColors.Warning;
            }
            else
            {
                tsUpdateBuildReference.ForeColor = DashColors.Success;
            }
        }

        #endregion Grid post-processing

        #region Custom links

        internal sealed class KBListLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.Cells["KBList"].Value is not string kbs) return;
                foreach (var kb in kbs.Split(","))
                {
                    CommonShared.OpenURL("https://support.microsoft.com/help/" + kb.Trim());
                }
            }
        }

        internal sealed class ProductUpdateReferenceLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.Cells["ProductUpdateReference"].Value is not string kb) return;
                CommonShared.OpenURL("https://support.microsoft.com/help/" + kb.Replace("KB", "").Trim());
            }
        }

        internal sealed class LifecycleUrlLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (row.DataBoundItem is not DataRowView drv) return;
                var url = drv["LifecycleUrl"] as string;
                if (string.IsNullOrEmpty(url)) return;
                CommonShared.OpenURL(url);
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport Instance => SQLPatchingReport.Instance;

        #endregion Report definition
    }
}
