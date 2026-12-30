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
    public static class DrivesReport
    {
        public static ColumnMetadata Hidden(int displayIndex) =>
            new() { Visible = false, DisplayIndex = displayIndex };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("DrivesView"),
            ReportName = "Drives",
            SchemaName = "dbo",
            ProcedureName = "DrivesReport_Get",
            QualifiedProcedureName = "dbo.DrivesReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.Drives.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Drives",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 0, Alias = "Instance" },
                        ["Name"] = new ColumnMetadata { DisplayIndex = 1, Alias = "Name" },
                        ["Label"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Label" },
                        ["TotalGB"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Total GB", FormatString = "0.0" },
                        ["FreeGB"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Free GB", FormatString = "0.0" },
                        ["PctFreeSpace"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Free %", FormatString = "P1" },
                        ["DriveCheckConfiguredLevel"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Configured Level" },
                        ["DriveWarningThreshold"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Warning" },
                        ["DriveCriticalThreshold"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Critical" },
                        ["SnapshotDate"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Snapshot Date", FormatString = "yyyy-MM-dd HH:mm" },
                        ["SnapshotAgeMins"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Snapshot Age (Mins)", FormatString = "N0", Highlighting = new CellHighlightingRuleSet("SnapshotStatus") { IsStatusColumn = true } },
                        ["ChangeUsedGB24Hrs"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Used 24Hrs Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeUsedGB7Days"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Used 7 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeUsedGB30Days"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Used 30 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeUsedGB90Days"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Used 90 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeDriveSize24Hrs"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Drive Size 24Hrs Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeDriveSize7Days"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Drive Size 7 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeDriveSize30Days"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Drive Size 30 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        ["ChangeDriveSize90Days"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Drive Size 90 Days Change (GB+-)", FormatString = "+#,##0.0GB;-#,##0.0GB;-" },
                        // Hidden technical columns
                        ["DriveID"] = Hidden(19),
                        ["InstanceID"] = Hidden(20),
                        ["Instance"] = new ColumnMetadata { Visible = false, DisplayIndex = 21, Alias = "Instance (Connection)" },
                        ["Status"] = Hidden(22),
                        ["SnapshotStatus"] = Hidden(23),
                        ["DriveCheckType"] = Hidden(24),
                        ["IsInheritedThreshold"] = Hidden(25),
                        // Unbound link columns
                        ["Files"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Files", Link = FrontEnd.Link("DrivesReport.DriveFilesLink"), Description = "View database files on this drive" },
                        ["History"] = new ColumnMetadata { DisplayIndex = 27, Alias = "History", Link = FrontEnd.Link("DrivesReport.DriveHistoryLink"), Description = "View drive space history" },
                        ["Configure"] = new ColumnMetadata
                        {
                            DisplayIndex = 28,
                            Alias = "Configure",
                            Link = FrontEnd.Link("DrivesReport.DriveConfigureLink"),
                            Description = "Configure drive thresholds",
                            Highlighting = new CellHighlightingRuleSet("IsInheritedThreshold")
                            {
                                Rules = new List<CellHighlightingRule>
                                {
                                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "False", RelativeFontStyle = ReportFontStyle.Bold },
                                }
                            }
                        },
                    }
                }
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
                    new() { ParamName = "@DriveName", ParamType = "NVARCHAR" },
                    new() { ParamName = "@IncludeMetrics", ParamType = "BIT" },
                }
            }
        };
    }
}
