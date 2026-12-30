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
    public static class ElasticJobHistory
    {
        public static CellHighlightingRuleSet RunStatusHighlight() => new("run_status_description")
        {
            Rules = new List<CellHighlightingRule>
            {
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Succeeded", Status = DBADashStatusEnum.OK },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Failed", Status = DBADashStatusEnum.Critical },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Retry", Status = DBADashStatusEnum.Warning },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "Canceled", Status = DBADashStatusEnum.Warning },
            }
        };

        public static ColumnMetadata Hidden(int displayIndex) => new() { Visible = false, DisplayIndex = displayIndex };

        public static Dictionary<string, ColumnMetadata> GetColumns(bool includeViewTargets)
        {
            var columns = new Dictionary<string, ColumnMetadata>();
            var i = 0;
            if (includeViewTargets)
            {
                columns["Targets"] = new() { DisplayIndex = i++, Alias = "Targets", Link = FrontEnd.Link("ElasticJobHistory.ViewTargetsLink"), Description = "View the executions of the job's steps against each target" };
            }
            columns["create_time"] = new() { DisplayIndex = i++, Alias = "Created" };
            columns["start_time"] = new() { DisplayIndex = i++, Alias = "Start" };
            columns["end_time"] = new() { DisplayIndex = i++, Alias = "End" };
            columns["step_id"] = new() { DisplayIndex = i++, Alias = "Step ID" };
            columns["step_name"] = new() { DisplayIndex = i++, Alias = "Step Name" };
            columns["target_type"] = new() { DisplayIndex = i++, Alias = "Target Type" };
            columns["target_group_name"] = new() { DisplayIndex = i++, Alias = "Target Group" };
            columns["target_server_name"] = new() { DisplayIndex = i++, Alias = "Server" };
            columns["target_elastic_pool_name"] = new() { DisplayIndex = i++, Alias = "Elastic Pool" };
            columns["target_database_name"] = new() { DisplayIndex = i++, Alias = "Database" };
            columns["run_status_description"] = new() { DisplayIndex = i++, Alias = "Status", Highlighting = RunStatusHighlight() };
            columns["lifecycle"] = new() { DisplayIndex = i++, Alias = "Lifecycle" };
            columns["DurationSec"] = new() { DisplayIndex = i++, Alias = "Duration (sec)", FormatString = "N0" };
            columns["Duration"] = new() { DisplayIndex = i++, Alias = "Duration" };
            columns["current_attempts"] = new() { DisplayIndex = i++, Alias = "Attempts" };
            columns["next_attempt_start_time"] = new() { DisplayIndex = i++, Alias = "Next Attempt", Visible = false };
            columns["last_message"] = new() { DisplayIndex = i++, Alias = "Message", Link = FrontEnd.Link("ElasticJobHistory.MessageLink") };
            columns["job_version"] = new() { DisplayIndex = i++, Alias = "Job Version", Visible = false };
            columns["is_active"] = new() { DisplayIndex = i++, Alias = "Active", Visible = false };
            columns["InstanceID"] = Hidden(i++);
            columns["job_id"] = Hidden(i++);
            columns["job_execution_id"] = new() { DisplayIndex = i++, Alias = "Job Execution ID", Visible = false };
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
                new() { ParamName = "@job_execution_id", ParamType = "UNIQUEIDENTIFIER" },
                new() { ParamName = "@FailedOnly", ParamType = "BIT" },
                // Shown as the Top picker.  Ignored when drilling down to an execution - all its rows are returned.
                new() { ParamName = "@Top", ParamType = "INT" },
            }
        };

        public static SystemReport Instance => new()
        {
            ReportName = "Elastic Job History",
            SchemaName = "dbo",
            ProcedureName = "ElasticJobHistory_Get",
            QualifiedProcedureName = "dbo.ElasticJobHistory_Get",
            CanEditReport = false,
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Elastic Job History",
                    Columns = GetColumns(includeViewTargets: true),
                }
            },
            Params = ReportParams,
            Pickers = ToolbarPickers,
        };

        /// <summary>
        /// "Executions" toggles @StepID between the job's executions only (the default - one row per execution) and NULL (every row,
        /// including the executions of each step against each target).  "Failed Only" toggles @FailedOnly.
        /// </summary>
        public static List<Picker> ToolbarPickers => new()
        {
            new()
            {
                ParameterName = "@StepID",
                Name = "Executions",
                DefaultValue = 0,
                DataType = typeof(int),
                PickerItems = new Dictionary<object, string>
                {
                    { 0, "Job Only" },
                    { DBNull.Value, "Job & Targets" },
                },
                MenuBar = true,
                Icon = ReportIcon.List
            },
            Picker.CreateBooleanPicker("@FailedOnly", "Failed Only", defaultValue: false, trueString: "Yes", falseString: "No", menuBar: true, icon: ReportIcon.Filter)
        };

        public static SystemReport TargetsInstance => new()
        {
            ReportName = "Elastic Job Execution",
            SchemaName = "dbo",
            ProcedureName = "ElasticJobHistory_Get",
            QualifiedProcedureName = "dbo.ElasticJobHistory_Get",
            CanEditReport = false,
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Elastic Job Execution",
                    Columns = GetColumns(includeViewTargets: false),
                }
            },
            Params = ReportParams,
            Pickers = new List<Picker>
            {
                Picker.CreateBooleanPicker("@FailedOnly", "Failed Only", defaultValue: false, trueString: "Yes", falseString: "No", menuBar: true, icon: ReportIcon.Filter)
            }
        };
    }
}
