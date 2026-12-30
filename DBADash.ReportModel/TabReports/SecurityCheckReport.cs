using DBADash;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.SchemaCompare;
using LiveChartsCore.Measure;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using DBADashSharedGUI;
using static DBADashGUI.DBADashStatus;
using static DBADashGUI.CustomReports.CellHighlightingRule;

namespace DBADashGUI.CustomReports
{
    public static class SecurityCheckReport
    {
        /// <summary>If the person using the report can change the checks, which shows the columns for it.  Set by a front end that has the dialogs.</summary>
        public static Func<bool> CanManage { get; set; } = () => false;

        public const int ChecksTableIndex = 1;

        public const int ResultsTableIndex = 2;

        public const int FindingsTableIndex = 3;

        public const string FindingsReportName = "Security Findings";

        /// <summary>The report with only the findings shown - what a Findings count drills down to.  The other result sets are still in the result set list.</summary>
        public static SystemReport FindingsReport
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
        /// The check's findings, in place (Back returns to the report) or in a new window with Ctrl+click.  From the results grid, for the
        /// row's instance; from the checks grid, across the instances.  The check is a grid filter, so clearing it shows all the findings.
        /// </summary>
        public static SystemDrillDownLinkColumnInfo FindingsLink(bool forRowInstance) => new()
        {
            ReportFactory = () => FindingsReport,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ColumnToParameterMap = forRowInstance ? new Dictionary<string, string> { ["@InstanceIDs"] = "InstanceID" } : new Dictionary<string, string>(),
            GridFilterFactory = row => row.TryGetValue("CheckID", out var checkID, out _) ? new Dictionary<int, string> { [FindingsTableIndex] = $"CheckID = {(int)checkID}" } : null
        };

        public static ColumnMetadata Hidden() => new() { Visible = false };

        public static CellHighlightingRuleSet Status(string statusColumn) => new(statusColumn) { IsStatusColumn = true };

        public const string ReferencesDescription = "Your references for the check that aren't in a framework.  Each framework's references - a compliance framework's control IDs... - " +
                                                     "are in a column of their own, headed with its name.  Add them in the security check configuration.";

        public static SystemReport ReportInstance => new()
        {
            ViewType = FrontEnd.View("SecurityView"),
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
                        ["Configure"] = new() { Alias = "Configure", Link = FrontEnd.Link("SecurityCheckReport.ConfigureLink"), Description = "Configure the check for all instances", Visible = CanManage() }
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
                        ["Configure"] = new() { Alias = "Configure", Link = FrontEnd.Link("SecurityCheckReport.ConfigureLink"), Description = "Configure the check for this instance", Visible = CanManage() },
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
                        ["Exclude"] = new() { Alias = "Exclude", Link = FrontEnd.Link("SecurityCheckReport.ExcludeLink"), Description = "Exclude the finding - for this instance or all instances.  For an excluded finding, manage the instance's exclusions.", Visible = CanManage() },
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
    }
}
