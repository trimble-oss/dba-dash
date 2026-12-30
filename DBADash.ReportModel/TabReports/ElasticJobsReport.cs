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
    public static class ElasticJobsReport
    {
        public static CellHighlightingRuleSet StatusHighlight(string targetColumn) =>
            new(targetColumn, true) { IsStatusColumn = true };

        public static ColumnMetadata Hidden() => new() { Visible = false };

        public static Dictionary<string, string> JobParameters => new()
        {
            { "@InstanceID", "InstanceID" },
            { "@JobID", "job_id" },
        };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("ElasticJobsView"),
            ReportName = "Elastic Jobs",
            Description = "Elastic jobs of an elastic job agent, with their status.  Thresholds are shared with SQL Agent jobs.",
            SchemaName = "dbo",
            ProcedureName = "ElasticJobsReport_Get",
            QualifiedProcedureName = "dbo.ElasticJobsReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.ElasticJobs.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Elastic Jobs",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["History"] = new()
                        {
                            Alias = "History",
                            Link = new SystemDrillDownLinkColumnInfo
                            {
                                ReportFactory = () => ElasticJobHistory.Instance,
                                DrillDownMode = DrillDownMode.ChildPanel,
                                ColumnToParameterMap = JobParameters,
                                ChildPanelTitle = "{InstanceDisplayName} | {name}",
                            },
                            Description = "View job execution history"
                        },
                        ["Steps"] = new()
                        {
                            Alias = "Steps",
                            Link = new SystemDrillDownLinkColumnInfo
                            {
                                ReportFactory = () => ElasticJobSteps.Instance,
                                DrillDownMode = DrillDownMode.ChildPanel,
                                ColumnToParameterMap = JobParameters,
                                ChildPanelTitle = "{InstanceDisplayName} | {name} | Steps",
                            },
                            Description = "View the job's steps and the members of the target groups they run against"
                        },
                        ["Acknowledge"] = new() { Alias = "Acknowledge", Link = FrontEnd.Link("ElasticJobsReport.AcknowledgeLink"), Description = "Acknowledge or clear job errors" },
                        ["InstanceDisplayName"] = new() { Alias = "Job Database" },
                        ["name"] = new() { Alias = "Job Name", Highlighting = StatusHighlight("JobStatus") },
                        ["enabled"] = new() { Alias = "Enabled" },
                        ["description"] = new() { Alias = "Description" },
                        ["Schedule"] = new() { Description = "How often the job runs, from its schedule start time" },
                        ["schedule_start_time"] = new() { Alias = "Schedule Start", Visible = false },
                        ["schedule_end_time"] = new() { Alias = "Schedule End", Visible = false },
                        ["IsRunning"] = new() { Alias = "Running", Description = "The job's most recent execution is still active" },
                        ["LastLifecycle"] = new() { Alias = "Last Outcome", Description = "Lifecycle of the job's most recent execution" },
                        ["LastExecutionStart"] = new() { Alias = "Last Execution" },
                        ["LastMessage"] = new() { Alias = "Last Message", Link = FrontEnd.Link("ElasticJobsReport.MessageLink") },
                        ["LastFailed"] = new() { Alias = "Last Failed", Description = AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("LastFailStatus") },
                        ["IsLastFail"] = new() { Alias = "Is Last Fail?", Description = AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("LastFailStatus") },
                        ["TimeSinceLastFailed"] = new() { Alias = "Time Since Last Fail", Description = AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("TimeSinceLastFailureStatus") },
                        ["StepLastFailed"] = new() { Alias = "Step Last Failed", Description = "Last time a step failed against one of its targets.  " + AgentJobsReport.FailuresDescription },
                        ["LastSucceeded"] = new() { Alias = "Last Succeeded" },
                        ["TimeSinceLastSucceeded"] = new() { Alias = "Time Since Last Succeeded", Highlighting = StatusHighlight("TimeSinceLastSucceededStatus") },
                        ["AckDate"] = new() { Alias = "Acknowledged Date" },
                        ["FailCount24Hrs"] = new() { Alias = "Fail Count (24Hrs)", Description = AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("FailCount24HrsStatus") },
                        ["SucceededCount24Hrs"] = new() { Alias = "Succeed Count (24Hrs)" },
                        ["CancelledCount24Hrs"] = new() { Alias = "Cancelled Count (24Hrs)", Visible = false, Description = AgentJobsReport.CancelledDescription },
                        ["FailCount7Days"] = new() { Alias = "Fail Count (7 Days)", Description = AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("FailCount7DaysStatus") },
                        ["SucceededCount7Days"] = new() { Alias = "Succeed Count (7 Days)" },
                        ["CancelledCount7Days"] = new() { Alias = "Cancelled Count (7 Days)", Visible = false, Description = AgentJobsReport.CancelledDescription },
                        ["JobStepFails24Hrs"] = new() { Alias = "Target Fails (24Hrs)", Description = "Executions of the job's steps against their targets that failed.  " + AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("JobStepFail24HrsStatus") },
                        ["JobStepFails7Days"] = new() { Alias = "Target Fails (7 Days)", Description = "Executions of the job's steps against their targets that failed.  " + AgentJobsReport.FailuresDescription, Highlighting = StatusHighlight("JobStepFail7DaysStatus") },
                        ["SkippedCount7Days"] = new() { Alias = "Target Skips (7 Days)", Description = "Executions of the job's steps that were skipped because the previous execution was still running against the target" },
                        ["RetryCount7Days"] = new() { Alias = "Retries (7 Days)", Description = "Retries of the job's steps against their targets" },
                        ["MaxDurationSec"] = new() { Alias = "Max Duration (sec)", Visible = false },
                        ["MaxDuration"] = new() { Alias = "Max Duration" },
                        ["AvgDurationSec"] = new() { Alias = "Avg Duration (sec)", Visible = false },
                        ["AvgDuration"] = new() { Alias = "Avg Duration" },
                        ["SnapshotAge"] = new() { Alias = "Snapshot Age", Highlighting = StatusHighlight("SnapshotStatus"), Description = "Time since the job database was last collected" },
                        ["SnapshotDate"] = new() { Alias = "Snapshot Date", Highlighting = StatusHighlight("SnapshotStatus"), Description = "When the job database was last collected - how up to date the jobs and their status are" },
                        ["IgnoreCancelled"] = new() { Alias = "Ignore Cancelled", Visible = false, Description = AgentJobsReport.IgnoreCancelledDescription },
                        ["ConfiguredLevel"] = new() { Alias = "Configured Level" },
                        ["Configure"] = new()
                        {
                            Alias = "Configure",
                            Link = FrontEnd.Link("ElasticJobsReport.JobConfigureLink"),
                            Description = "Configure job thresholds",
                            Highlighting = new CellHighlightingRuleSet("ConfiguredLevel", true)
                            {
                                Rules = new List<CellHighlightingRule>
                                {
                                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Job", Font = "Segoe UI, 9pt, style=Bold" },
                                }
                            }
                        },
                        ["IsExcluded"] = Hidden(),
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
                        ["SnapshotStatus"] = Hidden(),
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
                }
            }
        };
    }
}
