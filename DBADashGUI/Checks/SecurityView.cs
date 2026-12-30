using DBADash;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    /// <summary>
    /// Security health check - each check's result for the selected instances, what failed it (findings) and how to fix it.
    ///
    /// <para>Checks are enabled or disabled, given a severity and a threshold at root or instance level (Configure).  A finding that's
    /// accepted (an approved sysadmin, a database that needs TRUSTWORTHY...) is excluded from its Exclude link, and a check whose findings
    /// are all excluded passes.</para>
    ///
    /// <para>Framework limits the report to the checks mapped to a standard or policy - the checks with references in it, added in the check
    /// configuration or by a script such as the CIS Benchmark example in the docs.  Each framework's references are a column
    /// of their own, headed with its name (<see cref="SecurityReportReferences"/>).</para>
    /// </summary>
    internal class SecurityView : CustomReportView
    {
        private ToolStripDropDownButton tsSecurityConfigure;
        private ToolStripMenuItem configureInstanceToolStripMenuItem;
        private ToolStripDropDownButton tsFramework;

        /// <summary>The framework the report is limited to (@Framework) - null for all checks.  Kept as the instances selected change.</summary>
        private string framework;

        /// <summary>Changing the checks needs ManageSecurityChecks, as the procedures that make the changes do.  Seeing them needs SecurityReports.</summary>
        internal static bool CanManage => DBADashUser.IsAdmin || DBADashUser.Roles?.Contains("ManageSecurityChecks") == true;

        /// <summary>Whether the Configure and Exclude columns were shown when the report was built.  The view is created before the user is known.</summary>
        private bool reportCanManage;

        public SecurityView()
        {
            SetReport(ReportInstance);
            PreventReportOverwrite = true;
            AddToolbarButtons();
        }

        private void SetReport(SystemReport report)
        {
            Report = report;
            reportCanManage = CanManage;
        }

        #region Toolbar

        private void AddToolbarButtons()
        {
            tsSecurityConfigure = new ToolStripDropDownButton("Configure")
            {
                Name = "tsSecurityConfigure",
                ToolTipText = "Enable or disable checks, set their severity & thresholds, and manage exclusions",
                Image = Properties.Resources.SettingsOutline_16x,
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                Visible = CanManage
            };

            var configureRootToolStripMenuItem = new ToolStripMenuItem("Configure Root (All Instances)");
            configureRootToolStripMenuItem.Click += (_, _) => Configure(-1);

            configureInstanceToolStripMenuItem = new ToolStripMenuItem("Configure Instance");
            configureInstanceToolStripMenuItem.Click += (_, _) =>
            {
                if (TryGetSingleInstanceId(out var id))
                    Configure(id);
            };

            tsSecurityConfigure.DropDownItems.AddRange(new ToolStripItem[] { configureRootToolStripMenuItem, configureInstanceToolStripMenuItem });

            tsFramework = new ToolStripDropDownButton(FrameworkText(null))
            {
                Name = "tsSecurityFramework",
                ToolTipText = "Show only the checks mapped to a framework - a standard or policy you've added references to the checks for (a CIS benchmark...)",
                DisplayStyle = ToolStripItemDisplayStyle.Text
            };
            tsFramework.DropDownItems.Add(new ToolStripMenuItem("All checks")); // Loaded as it opens - an item so it has a drop-down to open
            tsFramework.DropDownOpening += (_, _) => LoadFrameworks();

            var insertAt = ToolStrip.Items.IndexOfKey("tsParams");
            insertAt = insertAt >= 0 ? insertAt + 1 : ToolStrip.Items.Count;
            ToolStrip.Items.Insert(insertAt, tsSecurityConfigure);
            ToolStrip.Items.Insert(insertAt + 1, tsFramework);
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

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            configureInstanceToolStripMenuItem.Enabled = TryGetSingleInstanceId(out _);
            SyncFrameworkFromParameters();
        }

        #endregion Toolbar

        #region Framework

        private static string FrameworkText(string value) => value == null ? "Framework: All" : $"Framework: {value}";

        /// <summary>The frameworks in use, read each time the list opens so references added since are included.</summary>
        private void LoadFrameworks()
        {
            var frameworks = new List<string>();
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckReferences_Get", cn) { CommandType = CommandType.StoredProcedure };
                var ds = new DataSet();
                new SqlDataAdapter(cmd).Fill(ds);
                frameworks.AddRange(ds.Tables[1].Rows.Cast<DataRow>().Select(r => (string)r["Framework"]));
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }

            tsFramework.DropDownItems.Clear();
            AddFrameworkItem("All checks", null);
            tsFramework.DropDownItems.Add(new ToolStripSeparator());
            if (frameworks.Count == 0)
            {
                tsFramework.DropDownItems.Add(new ToolStripMenuItem("No frameworks yet - add references to the checks in their configuration") { Enabled = false });
            }
            foreach (var name in frameworks)
            {
                AddFrameworkItem(name, name);
            }
        }

        private void AddFrameworkItem(string text, string value)
        {
            var item = new ToolStripMenuItem(text) { Checked = value == framework };
            item.Click += (_, _) => SetFramework(value);
            tsFramework.DropDownItems.Add(item);
        }

        private void SetFramework(string value)
        {
            if (value == framework) return;
            framework = value;
            tsFramework.Text = FrameworkText(value);
            RefreshData();
        }

        protected override void OnBeforeRefresh()
        {
            base.OnBeforeRefresh();
            SetParameterValue("@Framework", framework);
        }

        /// <summary>
        /// The framework of the results shown.  A New Window gets the data and parameters of the view it was opened from, not its framework, so
        /// it's taken from @Framework - otherwise the window would say "All" and its next refresh would drop the framework.
        /// </summary>
        private void SyncFrameworkFromParameters()
        {
            var value = customParams?.FirstOrDefault(p => p.Param.ParameterName.Equals("@Framework", StringComparison.OrdinalIgnoreCase))?.Param.Value as string;
            if (value == framework) return;
            framework = value;
            tsFramework.Text = FrameworkText(value);
        }

        /// <summary>A column per framework in place of the combined references - as scheduled reports show them</summary>
        protected override async Task<DataSet> GetReportDataAsync(CancellationToken cancellationToken)
        {
            var ds = await base.GetReportDataAsync(cancellationToken);
            SecurityReportReferences.SplitByFramework(ds);
            return ds;
        }

        #endregion Framework

        #region Configuration

        public void Configure(int instanceID, int? checkID = null, int selectedTab = 0)
        {
            using var frm = new SecurityCheckConfigForm { InstanceID = instanceID, FocusCheckID = checkID, SelectedTab = selectedTab };
            frm.ShowDialog(this);
            if (frm.HasChanges)
            {
                RefreshData();
            }
        }

        public void Exclude(int instanceID, int checkID, string item)
        {
            using var frm = new SecurityCheckExclusionDialog { InstanceID = instanceID, CheckID = checkID, ItemPattern = SecurityCheckExclusionDialog.EscapeLike(item) };
            if (frm.ShowDialog(this) == DialogResult.OK)
            {
                RefreshData();
            }
        }

        #endregion Configuration

        #region Findings drill-down

        /// <summary>The report with only the findings shown - what a Findings count drills down to.  The other result sets are still in the result set list.</summary>
        private static SystemReport FindingsReport => SecurityCheckReport.FindingsReport;

        /// <summary>
        /// Back to the full report on tree navigation, after a drill-down into the findings.  The drill-down shows the check's findings
        /// whatever their status, excluded ones included.  Back restores the status filter it had.
        /// </summary>
        protected override void OnContextChanged(bool isDrillDown)
        {
            base.OnContextChanged(isDrillDown);
            tsSecurityConfigure.Visible = CanManage;
            if (!isDrillDown && reportCanManage != CanManage)
            {
                SetReport(ReportInstance);
                DrillDownGridFilters = null;
                return;
            }
            if (Report?.ReportName != SecurityCheckReport.FindingsReportName) return;
            if (isDrillDown)
            {
                if (StatusFilter is { } filter)
                {
                    filter.Critical = true;
                    filter.Warning = true;
                    filter.NA = true;
                    filter.OK = true;
                }
                return;
            }
            SetReport(ReportInstance);
            DrillDownGridFilters = null;
        }

        #endregion Findings drill-down

        #region Custom links

        /// <summary>Configure the check - for the instance from the results grid, or at root level from the checks grid.</summary>
        internal sealed class ConfigureLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not SecurityView view || row.Cells["Configure"].Value is not string) return;
                var checkId = (int)row.Cells["CheckID"].Value;
                var instanceId = selectedTableIndex == SecurityCheckReport.ResultsTableIndex ? (int)row.Cells["InstanceID"].Value : -1;
                view.Configure(instanceId, checkId);
            }
        }

        /// <summary>Exclude the finding - an exclusion for the item, for this instance or all instances.</summary>
        internal sealed class ExcludeLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not SecurityView view || row.Cells["Exclude"].Value is not string) return;
                if (row.Cells["IsExcluded"].Value is true)
                {
                    view.Configure((int)row.Cells["InstanceID"].Value, (int)row.Cells["CheckID"].Value, selectedTab: 1);
                    return;
                }
                view.Exclude((int)row.Cells["InstanceID"].Value, (int)row.Cells["CheckID"].Value, (string)row.Cells["Item"].Value);
            }
        }

        #endregion Custom links

        #region Report definition

        public static SystemReport ReportInstance => SecurityCheckReport.ReportInstance;

        #endregion Report definition
    }
}
