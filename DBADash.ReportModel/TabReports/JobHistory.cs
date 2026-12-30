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
    public static class JobHistory
    {
        public static CellHighlightingRuleSet RunStatusHighlight() => new("run_status_description")
        {
            Rules = new List<CellHighlightingRule>
            {
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Succeeded", Status = DBADashStatusEnum.OK },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Failed", Status = DBADashStatusEnum.Critical },
            }
        };

        public static ColumnMetadata Hidden(int displayIndex) =>
            new() { Visible = false, DisplayIndex = displayIndex };

        public static Dictionary<string, ColumnMetadata> GetColumns(bool includeViewSteps)
        {
            var columns = new Dictionary<string, ColumnMetadata>();
            var i = 0;
            if (includeViewSteps)
            {
                columns["View Steps"] = new() { DisplayIndex = i++, Alias = "View Steps", Link = FrontEnd.Link("JobHistory.ViewStepsLink"), Description = "View steps for this job execution" };
            }
            columns["RunDateTime"] = new() { DisplayIndex = i++, Alias = "Start" };
            columns["RunEndDateTime"] = new() { DisplayIndex = i++, Alias = "Finish" };
            columns["step_id"] = new() { DisplayIndex = i++, Alias = "Step ID" };
            columns["step_name"] = new() { DisplayIndex = i++, Alias = "Step Name" };
            columns["sql_message_id"] = new() { DisplayIndex = i++, Alias = "Message ID" };
            columns["sql_severity"] = new() { DisplayIndex = i++, Alias = "Severity" };
            columns["run_status_description"] = new() { DisplayIndex = i++, Alias = "Status", Highlighting = RunStatusHighlight() };
            columns["RunDurationSec"] = new() { DisplayIndex = i++, Alias = "Duration (sec)", Link = FrontEnd.Link("JobHistory.RunDurationLink") };
            columns["RunDuration"] = new() { DisplayIndex = i++, Alias = "Run Duration", Link = FrontEnd.Link("JobHistory.RunDurationLink") };
            columns["retries_attempted"] = new() { DisplayIndex = i++, Alias = "Retries" };
            columns["message"] = new() { DisplayIndex = i++, Alias = "Message", Link = FrontEnd.Link("JobHistory.MessageLink") };
            columns["InstanceID"] = Hidden(i++);
            columns["job_id"] = Hidden(i++);
            columns["instance_id"] = Hidden(i++);
            columns["run_status"] = Hidden(i++);
            columns["name"] = Hidden(i++);
            return columns;
        }

        public static readonly Params ReportParams = new()
        {
            ParamList = new List<Param>
            {
                new() { ParamName = "@InstanceID", ParamType = "INT" },
                new() { ParamName = "@JobID", ParamType = "UNIQUEIDENTIFIER" },
                new() { ParamName = "@StepID", ParamType = "INT" },
                new() { ParamName = "@instance_id", ParamType = "INT" },
                new() { ParamName = "@FailedOnly", ParamType = "BIT" },
            }
        };

        public static SystemReport Instance => new()
        {
            ReportName = "Job History",
            SchemaName = "dbo",
            ProcedureName = "JobHistory_Get",
            QualifiedProcedureName = "dbo.JobHistory_Get",
            CanEditReport = false,
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Job History",
                    Columns = GetColumns(includeViewSteps: true),
                }
            },
            Params = ReportParams,
            Pickers = ToolbarPickers,
        };

        /// <summary>
        /// Toolbar pickers for the Job History report.  "Steps" toggles @StepID between the job outcome record only
        /// (the default - one row per execution) and NULL (every step record).  Passing NULL makes the already
        /// completed steps of a job that is still running visible, since SQL Server Agent doesn't write the outcome
        /// record until the whole job finishes (issue #2003).  "Failed Only" toggles @FailedOnly, which excludes
        /// succeeded runs (run_status <> 1), so it surfaces failures along with retries and cancellations.
        /// </summary>
        public static List<Picker> ToolbarPickers => new()
        {
            new()
            {
                ParameterName = "@StepID",
                Name = "Steps",
                DefaultValue = 0,
                DataType = typeof(int),
                PickerItems = new Dictionary<object, string>
                {
                    { 0, "Outcome Only" },
                    { DBNull.Value, "All Steps" },
                },
                MenuBar = true,
                Icon = ReportIcon.List
            },
            Picker.CreateBooleanPicker("@FailedOnly", "Failed Only", defaultValue: false, trueString: "Yes", falseString: "No", menuBar: true, icon: ReportIcon.Filter)
        };

        public static SystemReport StepsInstance => new()
        {
            ReportName = "Job Steps",
            SchemaName = "dbo",
            ProcedureName = "JobHistory_Get",
            QualifiedProcedureName = "dbo.JobHistory_Get",
            CanEditReport = false,
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Job Steps",
                    Columns = GetColumns(includeViewSteps: false),
                }
            },
            Params = ReportParams,
        };
    }
}
