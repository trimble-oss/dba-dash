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
    public static class LastGoodCheckDBReport
    {
        public static ColumnMetadata Hidden() => new() { Visible = false };

        public static SystemReport ReportInstance => new()
        {
            ViewType = FrontEnd.View("LastGoodCheckDBView"),
            ReportName = "Last Good CheckDB",
            SchemaName = "dbo",
            ProcedureName = "LastGoodCheckDBReport_Get",
            QualifiedProcedureName = "dbo.LastGoodCheckDBReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.LastGoodCheckDB.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Last Good CheckDB",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["name"] = new() { Alias = "Database" },
                        ["LastGoodCheckDbTimeUTC"] = new() { Alias = "Last Good Check DB", Highlighting = new CellHighlightingRuleSet("Status") { IsStatusColumn = true } },
                        ["DaysSinceLastGoodCheckDB"] = new() { Alias = "Days Since Last Good CheckDB", Highlighting = new CellHighlightingRuleSet("Status") { IsStatusColumn = true } },
                        ["create_date_utc"] = new() { Alias = "Create Date" },
                        ["LastGoodCheckDBExcludedReason"] = new() { Alias = "Excluded Reason" },
                        ["Configure"] = new() { Alias = "Configure", Link = FrontEnd.Link("LastGoodCheckDBReport.ConfigureLink"), Description = "Configure Last Good CheckDB thresholds" },
                        // Hidden columns
                        ["InstanceID"] = Hidden(),
                        ["DatabaseID"] = Hidden(),
                        ["Instance"] = Hidden(),
                        ["state"] = Hidden(),
                        ["state_desc"] = Hidden(),
                        ["is_in_standby"] = Hidden(),
                        ["HrsSinceLastGoodCheckDB"] = Hidden(),
                        ["Status"] = Hidden(),
                        ["StatusDescription"] = Hidden(),
                        ["ConfiguredLevel"] = Hidden(),
                        ["WarningThresholdHrs"] = Hidden(),
                        ["CriticalThresholdHrs"] = Hidden(),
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
                    new() { ParamName = "@ShowHidden", ParamType = "BIT" },
                }
            }
        };
    }
}
