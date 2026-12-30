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
    public static class AgentJobsReport
    {
        public static CellHighlightingRuleSet StatusHighlight(string targetColumn) =>
            new(targetColumn, true) { IsStatusColumn = true };

        public static ColumnMetadata Hidden() => new() { Visible = false };

        public const string FailuresDescription = "Includes cancelled executions, unless Ignore Cancelled is set in the job's thresholds";

        public const string CancelledDescription = "Executions that were cancelled.  Included in the fail count, unless Ignore Cancelled is set in the job's thresholds";

        public const string IgnoreCancelledDescription = "Ignore Cancelled is set in the job's thresholds: cancelled executions aren't included in the failures on this page";

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("AgentJobsView"),
            ReportName = "Agent Jobs",
            SchemaName = "dbo",
            ProcedureName = "AgentJobsReport_Get",
            QualifiedProcedureName = "dbo.AgentJobsReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.Jobs.ToString(),
                CollectionType.JobHistory.ToString(),
                CollectionType.RunningJobs.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Agent Jobs",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        // Unbound link columns first (matching old layout)
                        ["History"] = new() { Alias = "History", Link = new SystemDrillDownLinkColumnInfo
                        {
                            ReportFactory = () => JobHistory.Instance,
                            DrillDownMode = DrillDownMode.ChildPanel,
                            ColumnToParameterMap = new Dictionary<string, string>
                            {
                                { "@InstanceID", "InstanceID" },
                                { "@JobID", "job_id" },
                            },
                            ChildPanelTitle = "{InstanceDisplayName} | {name}",
                        }, Description = "View job execution history" },
                        ["Acknowledge"] = new() { Alias = "Acknowledge", Link = FrontEnd.Link("AgentJobsReport.AcknowledgeLink"), Description = "Acknowledge or clear job errors" },
                        // Visible data columns
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["name"] = new() { Alias = "Job Name", Link = FrontEnd.Link("AgentJobsReport.JobNameLink"), Highlighting = StatusHighlight("JobStatus") },
                        ["enabled"] = new() { Alias = "Enabled" },
                        ["category"] = new() { Alias = "Category" },
                        ["description"] = new() { Alias = "Description" },
                        ["LastFailed"] = new() { Alias = "Last Failed", Description = FailuresDescription, Highlighting = StatusHighlight("LastFailStatus") },
                        ["IsLastFail"] = new() { Alias = "Is Last Fail?", Description = FailuresDescription, Highlighting = StatusHighlight("LastFailStatus") },
                        ["TimeSinceLastFailed"] = new() { Alias = "Time Since Last Fail", Description = FailuresDescription, Highlighting = StatusHighlight("TimeSinceLastFailureStatus") },
                        ["StepLastFailed"] = new() { Alias = "Step Last Failed", Description = FailuresDescription },
                        ["LastSucceeded"] = new() { Alias = "Last Succeeded" },
                        ["TimeSinceLastSucceeded"] = new() { Alias = "Time Since Last Succeeded", Highlighting = StatusHighlight("TimeSinceLastSucceededStatus") },
                        ["AckDate"] = new() { Alias = "Acknowledged Date" },
                        ["FailCount24Hrs"] = new() { Alias = "Fail Count (24Hrs)", Description = FailuresDescription, Highlighting = StatusHighlight("FailCount24HrsStatus") },
                        ["SucceededCount24Hrs"] = new() { Alias = "Succeed Count (24Hrs)" },
                        ["CancelledCount24Hrs"] = new() { Alias = "Cancelled Count (24Hrs)", Visible = false, Description = CancelledDescription },
                        ["FailCount7Days"] = new() { Alias = "Fail Count (7 Days)", Description = FailuresDescription, Highlighting = StatusHighlight("FailCount7DaysStatus") },
                        ["SucceededCount7Days"] = new() { Alias = "Succeed Count (7 Days)" },
                        ["CancelledCount7Days"] = new() { Alias = "Cancelled Count (7 Days)", Visible = false, Description = CancelledDescription },
                        ["JobStepFails24Hrs"] = new() { Alias = "Job Step Fails (24Hrs)", Description = FailuresDescription, Highlighting = StatusHighlight("JobStepFail24HrsStatus") },
                        ["JobStepFails7Days"] = new() { Alias = "Job Step Fails (7 Days)", Description = FailuresDescription, Highlighting = StatusHighlight("JobStepFail7DaysStatus") },
                        ["MaxDurationSec"] = new() { Alias = "Max Duration (sec)" },
                        ["MaxDuration"] = new() { Alias = "Max Duration" },
                        ["AvgDurationSec"] = new() { Alias = "Avg Duration (sec)" },
                        ["AvgDuration"] = new() { Alias = "Avg Duration" },
                        ["ConfiguredLevel"] = new() { Alias = "Configured Level" },
                        ["IgnoreCancelled"] = new() { Alias = "Ignore Cancelled", Visible = false, Description = IgnoreCancelledDescription },
                        ["IsExcluded"] = Hidden(),
                        ["Configure"] = new() { Alias = "Configure", Link = FrontEnd.Link("AgentJobsReport.JobConfigureLink"), Description = "Configure job thresholds",
                            Highlighting = new CellHighlightingRuleSet("ConfiguredLevel", true)
                            {
                                Rules = new List<CellHighlightingRule>
                                {
                                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Job", Font = "Segoe UI, 9pt, style=Bold" },
                                }
                            }
                        },
                        // Hidden status columns used for highlighting
                        ["InstanceID"] = Hidden(),
                        ["job_id"] = Hidden(),
                        ["JobStatus"] = Hidden(),
                        ["LastFailStatus"] = Hidden(),
                        ["TimeSinceLastFailureStatus"] = Hidden(),
                        ["TimeSinceLastSucceededStatus"] = Hidden(),
                        ["FailCount24HrsStatus"] = Hidden(),
                        ["FailCount7DaysStatus"] = Hidden(),
                        ["JobStepFail24HrsStatus"] = Hidden(),
                        ["JobStepFail7DaysStatus"] = Hidden(),
                        ["Instance"] = Hidden(),
                        // Hidden threshold/config columns
                        ["TimeSinceLastFailureWarning"] = Hidden(),
                        ["TimeSinceLastFailureCritical"] = Hidden(),
                        ["TimeSinceLastSucceededWarning"] = Hidden(),
                        ["TimeSinceLastSucceededCritical"] = Hidden(),
                        ["FailCount24HrsWarning"] = Hidden(),
                        ["FailCount24HrsCritical"] = Hidden(),
                        ["FailCount7DaysCritical"] = Hidden(),
                        ["FailCount7DaysWarning"] = Hidden(),
                        ["JobStepFails24HrsWarning"] = Hidden(),
                        ["JobStepFails24HrsCritical"] = Hidden(),
                        ["JobStepFails7DaysWarning"] = Hidden(),
                        ["JobStepFails7DaysCritical"] = Hidden(),
                        ["LastFailIsCritical"] = Hidden(),
                        ["LastFailIsWarning"] = Hidden(),
                        ["AckStatus"] = Hidden(),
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
                    new() { ParamName = "@IncludeACK", ParamType = "BIT" },
                    new() { ParamName = "@ShowHidden", ParamType = "BIT" },
                    new() { ParamName = "@JobID", ParamType = "UNIQUEIDENTIFIER" },
                }
            }
        };
    }
}
