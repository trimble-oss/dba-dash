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
        private const int ChecksTableIndex = 1;
        private const int ResultsTableIndex = 2;
        private const int FindingsTableIndex = 3;

        private ToolStripDropDownButton tsSecurityConfigure;
        private ToolStripMenuItem configureInstanceToolStripMenuItem;
        private ToolStripDropDownButton tsFramework;

        /// <summary>The framework the report is limited to (@Framework) - null for all checks.  Kept as the instances selected change.</summary>
        private string framework;

        /// <summary>Changing the checks needs ManageSecurityChecks, as the procedures that make the changes do.  Seeing them needs SecurityReports.</summary>
        private static bool CanManage => DBADashUser.IsAdmin || DBADashUser.Roles?.Contains("ManageSecurityChecks") == true;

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

        private const string FindingsReportName = "Security Findings";

        /// <summary>The report with only the findings shown - what a Findings count drills down to.  The other result sets are still in the result set list.</summary>
        private static SystemReport FindingsReport
        {
            get
            {
                var report = ReportInstance;
                report.ReportName = FindingsReportName;
                foreach (var (index, result) in report.CustomReportResults)
                {
                    result.ShowWithAllResults = index == FindingsTableIndex;
                }
                return report;
            }
        }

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
            if (Report?.ReportName != FindingsReportName) return;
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

        /// <summary>
        /// The check's findings, in place (Back returns to the report) or in a new window with Ctrl+click.  From the results grid, for the
        /// row's instance; from the checks grid, across the instances.  The check is a grid filter, so clearing it shows all the findings.
        /// </summary>
        private static SystemDrillDownLinkColumnInfo FindingsLink(bool forRowInstance) => new()
        {
            ReportFactory = () => FindingsReport,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ColumnToParameterMap = forRowInstance ? new Dictionary<string, string> { ["@InstanceIDs"] = "InstanceID" } : new Dictionary<string, string>(),
            GridFilterFactory = row => row.TryGetValue("CheckID", out var checkID, out _) ? new Dictionary<int, string> { [FindingsTableIndex] = $"CheckID = {(int)checkID}" } : null
        };

        #endregion Findings drill-down

        #region Custom links

        /// <summary>Configure the check - for the instance from the results grid, or at root level from the checks grid.</summary>
        private sealed class ConfigureLink : NavigableLinkColumnInfo
        {
            public override void Navigate(DBADashContext context, DataGridViewRow row, int selectedTableIndex, ContainerControl sender)
            {
                if (sender is not SecurityView view || row.Cells["Configure"].Value is not string) return;
                var checkId = (int)row.Cells["CheckID"].Value;
                var instanceId = selectedTableIndex == ResultsTableIndex ? (int)row.Cells["InstanceID"].Value : -1;
                view.Configure(instanceId, checkId);
            }
        }

        /// <summary>Exclude the finding - an exclusion for the item, for this instance or all instances.</summary>
        private sealed class ExcludeLink : NavigableLinkColumnInfo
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

        private static ColumnMetadata Hidden() => new() { Visible = false };

        private static CellHighlightingRuleSet Status(string statusColumn) => new(statusColumn) { IsStatusColumn = true };

        private const string ReferencesDescription = "Your references for the check that aren't in a framework.  Each framework's references - a compliance framework's control IDs... - " +
                                                     "are in a column of their own, headed with its name.  Add them in the security check configuration.";

        public static SystemReport ReportInstance => new()
        {
            ViewType = typeof(SecurityView),
            ReportName = "Security",
            Description = "Security health check - configuration, logins, permissions, auditing, encryption and network settings checked against good practice.",
            SchemaName = "dbo",
            ProcedureName = "SecurityCheckReport_Get",
            QualifiedProcedureName = "dbo.SecurityCheckReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            ReportVisibilityRole = "SecurityReports",
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.SecurityConfig.ToString(),
                CollectionType.ServerPrincipals.ToString(),
                CollectionType.ServerRoleMembers.ToString(),
                CollectionType.ServerPermissions.ToString(),
                CollectionType.DatabasePrincipals.ToString(),
                CollectionType.DatabaseRoleMembers.ToString(),
                CollectionType.DatabasePermissions.ToString(),
                CollectionType.SysConfig.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Instances",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["SecurityStatus"] = Hidden(),
                        ["Summary"] = new() { Description = "Failed checks, worst first.  Disabled checks and excluded findings aren't included.", Highlighting = Status("SecurityStatus") },
                        ["CriticalCount"] = new() { Alias = "Critical", FormatString = "N0", Description = "Failed checks with a critical severity" },
                        ["WarningCount"] = new() { Alias = "Warning", FormatString = "N0", Description = "Failed checks with a warning severity" },
                        ["PassedCount"] = new() { Alias = "Passed", FormatString = "N0", Description = "Checks that passed, including those where every finding is excluded" },
                        ["NotCheckedCount"] = new() { Alias = "N/A", FormatString = "N0", Description = "Checks that don't apply to the instance, couldn't be checked (Unknown) or have to be checked by hand (Manual)" },
                        ["DisabledCount"] = new() { Alias = "Disabled", FormatString = "N0", Description = "Checks that are disabled for the instance" },
                        ["SnapshotDate"] = new() { Alias = "Snapshot Date", Description = "Date the security configuration was collected (SecurityConfig collection)" },
                        ["EvaluatedDate"] = new() { Alias = "Evaluated", Description = "When the checks were last evaluated from the collected data" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder(),
                [ChecksTableIndex] = new CustomReportResult
                {
                    ResultName = "Checks",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["CheckID"] = new() { Alias = "ID" },
                        ["Category"] = new(),
                        ["CheckName"] = new() { Alias = "Check", Highlighting = Status("Status") },
                        ["Tier"] = new() { Description = "Baseline checks apply to every instance.  Enhanced checks are a higher bar and are disabled by default." },
                        ["Status"] = Hidden(),
                        ["FailedCount"] = new() { Alias = "Failed", FormatString = "N0", Description = "Instances where the check failed" },
                        ["PassedCount"] = new() { Alias = "Passed", FormatString = "N0", Description = "Instances where the check passed" },
                        ["NotCheckedCount"] = new() { Alias = "N/A", FormatString = "N0", Description = "Instances where the check doesn't apply, couldn't be checked or has to be checked by hand" },
                        ["DisabledCount"] = new() { Alias = "Disabled", FormatString = "N0", Description = "Instances where the check is disabled" },
                        ["FindingCount"] = new() { Alias = "Findings", FormatString = "N0", Link = FindingsLink(forRowInstance: false), Description = "What failed the check across the instances, not including excluded findings.  Click to view them (Ctrl+click for a new window)." },
                        ["ReferenceList"] = new() { Alias = "References", Description = ReferencesDescription },
                        ["Notes"] = new() { Description = "Notes from the check's configuration for all instances" },
                        ["Description"] = new(),
                        ["Remediation"] = new() { Alias = "How to Fix" },
                        ["ThresholdDescription"] = new() { Alias = "Threshold", Visible = false },
                        ["ItemDescription"] = new() { Alias = "Finding Item", Description = "What a finding's item is - what an exclusion pattern is matched against", Visible = false },
                        ["Configure"] = new() { Alias = "Configure", Link = new ConfigureLink(), Description = "Configure the check for all instances", Visible = CanManage }
                    }
                    /* In the procedure's order, without positions: a position for each column would move the framework columns, which have none, to the end */
                },
                [ResultsTableIndex] = new CustomReportResult
                {
                    ResultName = "Results",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["CheckID"] = new() { Alias = "ID" },
                        ["Category"] = new(),
                        ["CheckName"] = new() { Alias = "Check", Highlighting = Status("Status") },
                        ["Tier"] = new() { Visible = false },
                        ["Status"] = Hidden(),
                        ["Result"] = new() { Description = "Pass, Fail, N/A (doesn't apply to the instance), Unknown (couldn't be checked - see Details) or Manual (has to be checked by hand - see the check's description)", Highlighting = Status("Status") },
                        ["ResultDetails"] = new() { Alias = "Details", Description = "Why the check wasn't evaluated, or a note on its result - databases that couldn't be read..." },
                        ["FindingCount"] = new() { Alias = "Findings", FormatString = "N0", Link = FindingsLink(forRowInstance: true), Description = "What failed the check on the instance, including excluded findings.  Click to view them (Ctrl+click for a new window)." },
                        ["ExcludedCount"] = new() { Alias = "Excluded", FormatString = "N0", Description = "Findings that are excluded.  A check whose findings are all excluded passes." },
                        ["IsEnabled"] = new() { Alias = "Enabled" },
                        ["Severity"] = new() { Description = "Status of the check when it fails - critical where a finding is beyond the critical threshold" },
                        ["Threshold"] = new() { FormatString = "N0", Description = "What's beyond it is a finding, at the check's severity" },
                        ["CriticalThreshold"] = new() { Alias = "Critical Threshold", FormatString = "N0", Description = "Findings beyond it are critical, whatever the check's severity" },
                        ["ThresholdDescription"] = new() { Alias = "Threshold Description", Visible = false },
                        ["ConfiguredLevel"] = new() { Alias = "Config Level", Description = "Where the check's configuration comes from: Instance, Root or Default" },
                        ["ReferenceList"] = new() { Alias = "References", Description = ReferencesDescription },
                        ["Notes"] = new() { Description = "Notes from the check's configuration - the instance's, otherwise those for all instances" },
                        ["Remediation"] = new() { Alias = "How to Fix" },
                        ["Configure"] = new() { Alias = "Configure", Link = new ConfigureLink(), Description = "Configure the check for this instance", Visible = CanManage },
                        ["InstanceID"] = Hidden()
                    }
                    /* In the procedure's order, as Checks */
                },
                [FindingsTableIndex] = new CustomReportResult
                {
                    ResultName = "Findings",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["CheckID"] = new() { Alias = "ID" },
                        ["CheckName"] = new() { Alias = "Check" },
                        ["Status"] = Hidden(),
                        ["Item"] = new() { Description = "What failed the check - a login, database, setting...  Exclusions are matched against it.", Highlighting = Status("Status") },
                        ["DatabaseName"] = new() { Alias = "Database" },
                        ["Details"] = new(),
                        ["IsExcluded"] = new() { Alias = "Excluded" },
                        ["ExclusionReason"] = new() { Alias = "Exclusion Reason" },
                        ["ExclusionLevel"] = new() { Alias = "Exclusion Level", Description = "Whether the exclusion is for this instance or all instances (Root)", Visible = false },
                        ["ExclusionPattern"] = new() { Alias = "Exclusion Pattern", Visible = false },
                        ["Exclude"] = new() { Alias = "Exclude", Link = new ExcludeLink(), Description = "Exclude the finding - for this instance or all instances.  For an excluded finding, manage the instance's exclusions.", Visible = CanManage },
                        ["ExclusionID"] = Hidden(),
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@IncludeCritical", ParamType = "BIT" },
                    new() { ParamName = "@IncludeWarning", ParamType = "BIT" },
                    new() { ParamName = "@IncludeNA", ParamType = "BIT" },
                    new() { ParamName = "@IncludeOK", ParamType = "BIT" },
                    new() { ParamName = "@Framework", ParamType = "NVARCHAR" },
                }
            }
        };

        #endregion Report definition
    }
}
