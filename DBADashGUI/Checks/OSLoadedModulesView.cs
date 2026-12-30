using DBADash;
using DBADashGUI.CustomReports;
using System.Collections.Generic;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    /// <summary>
    /// OS Loaded Modules tab implemented as a system report.  The instance summary (dbo.OSLoadedModuleSummaryReport_Get)
    /// is the default/root view; clicking an instance drills in-place (swapping the same view, with the standard
    /// back button) to the per-instance module list (dbo.OSLoadedModulesReport_Get).  Modelled on
    /// <see cref="Backups.BackupsView"/>'s summary/detail-via-drilldown pattern.
    /// </summary>
    internal class OSLoadedModulesView : CustomReportView
    {
        private ToolStripButton tsConfigureStatus;

        public OSLoadedModulesView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            tsConfigureStatus = new ToolStripButton
            {
                Name = "tsConfigureStatus",
                ToolTipText = "Configure known module statuses",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.Image
            };
            tsConfigureStatus.Click += (_, _) =>
            {
                using var frm = new OSLoadedModuleStatus();
                frm.ShowDialog();
                if (frm.DialogResult == DialogResult.OK)
                {
                    RefreshData();
                }
            };

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsConfigureStatus);
        }

        #endregion Toolbar

        #region Report definition

        public static SystemReport Instance => OSLoadedModulesReport.Instance;

        /// <summary>
        /// Per-instance loaded module list, reached by drilling into an instance from the summary.
        /// </summary>
        private static SystemReport DetailReport => OSLoadedModulesReport.DetailReport;

        #endregion Report definition
    }
}
