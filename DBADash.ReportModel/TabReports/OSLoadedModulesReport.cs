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
    public static class OSLoadedModulesReport
    {
        public static CellHighlightingRuleSet StatusHighlight(string statusColumn) =>
            new(statusColumn) { IsStatusColumn = true };

        public static ColumnMetadata Hidden() => new() { Visible = false };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("OSLoadedModulesView"),
            ReportName = "OS Loaded Modules",
            SchemaName = "dbo",
            ProcedureName = "OSLoadedModuleSummaryReport_Get",
            QualifiedProcedureName = "dbo.OSLoadedModuleSummaryReport_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.OSLoadedModules.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "OS Loaded Modules",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new()
                        {
                            Alias = "Instance",
                            Link = new SystemDrillDownLinkColumnInfo
                            {
                                ReportFactory = () => DetailReport,
                                ColumnToParameterMap = new Dictionary<string, string> { ["@InstanceID"] = "InstanceID" },
                                DrillDownMode = DrillDownMode.ExistingWindow
                            },
                            Description = "Click to view loaded modules for this instance"
                        },
                        ["StatusDescription"] = new() { Alias = "Status", Highlighting = StatusHighlight("Status") },
                        ["Notes"] = new() { Alias = "Notes" },
                        // Hidden columns
                        ["InstanceID"] = Hidden(),
                        ["EngineEdition"] = Hidden(),
                        ["Status"] = Hidden(),
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@ShowHidden", ParamType = "BIT" },
                }
            }
        };

        /// <summary>
        /// Per-instance loaded module list, reached by drilling into an instance from the summary.
        /// </summary>
        public static SystemReport DetailReport => new()
        {
            ViewType = FrontEnd.View("OSLoadedModulesView"),
            ReportName = "OS Loaded Modules",
            SchemaName = "dbo",
            ProcedureName = "OSLoadedModulesReport_Get",
            QualifiedProcedureName = "dbo.OSLoadedModulesReport_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.OSLoadedModules.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "OS Loaded Modules",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["StatusDescription"] = new() { Alias = "Status", Highlighting = StatusHighlight("Status") },
                        ["Notes"] = new() { Alias = "Notes" },
                        ["base_address"] = new() { Alias = "Base Address" },
                        ["file_version"] = new() { Alias = "File Version" },
                        ["product_version"] = new() { Alias = "Product Version" },
                        ["debug"] = new() { Alias = "Debug" },
                        ["patched"] = new() { Alias = "Patched" },
                        ["prerelease"] = new() { Alias = "Pre Release" },
                        ["private_build"] = new() { Alias = "Private Build" },
                        ["special_build"] = new() { Alias = "Special Build" },
                        ["language"] = new() { Alias = "Language" },
                        ["company"] = new() { Alias = "Company" },
                        ["description"] = new() { Alias = "Description" },
                        ["name"] = new() { Alias = "Name" },
                        // Hidden columns
                        ["InstanceID"] = Hidden(),
                        ["Status"] = Hidden(),
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                }
            }
        };
    }
}
