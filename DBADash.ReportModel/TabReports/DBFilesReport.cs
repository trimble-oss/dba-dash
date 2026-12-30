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
    public static class DBFilesReport
    {
        public static ColumnMetadata Hidden() => new() { Visible = false };

        public static SystemReport ReportInstance => new()
        {
            ViewType = FrontEnd.View("DBFilesView"),
            ReportName = "DB Files",
            SchemaName = "dbo",
            ProcedureName = "DBFilesReport_Get",
            QualifiedProcedureName = "dbo.DBFilesReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.DBFiles.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "DB Files",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["name"] = new() { Alias = "Database" },
                        ["file_name"] = new() { Alias = "File Name" },
                        ["type_desc"] = new() { Alias = "Type" },
                        ["physical_name"] = new() { Alias = "Physical Name" },
                        ["FileSizeMB"] = new() { Alias = "File Size (MB)", FormatString = "N1" },
                        ["FileUsedMB"] = new() { Alias = "File Used (MB)", FormatString = "N1" },
                        ["FileFreeMB"] = new() { Alias = "File Free (MB)", FormatString = "N1" },
                        ["FilePctFree"] = new() { Alias = "File Free %", FormatString = "P1" },
                        ["GrowthMB"] = new() { Alias = "Growth (MB)", FormatString = "#,##0.#" },
                        ["GrowthPct"] = new() { Alias = "Growth %" },
                        ["MaxSizeMB"] = new() { Alias = "Max Size (MB)", FormatString = "#,##0.#" },
                        ["Filegroup_name"] = new() { Alias = "Filegroup" },
                        ["FilegroupSizeMB"] = new() { Alias = "Filegroup Size (MB)", FormatString = "N1" },
                        ["FilegroupUsedMB"] = new() { Alias = "Filegroup Used (MB)", FormatString = "N1" },
                        ["FilegroupFreeMB"] = new() { Alias = "Filegroup Free (MB)", FormatString = "N1" },
                        ["FilegroupPctFree"] = new() { Alias = "Filegroup Free %", FormatString = "P1" },
                        ["FilegroupMaxSizeMB"] = new() { Alias = "Filegroup Max Size (MB)", FormatString = "N0" },
                        ["FilegroupPctOfMaxSize"] = new() { Alias = "Filegroup % Of Max Size", FormatString = "P1", Highlighting = new CellHighlightingRuleSet("PctMaxSizeStatus") { IsStatusColumn = true } },
                        ["FilegroupUsedPctOfMaxSize"] = new() { Alias = "Filegroup Used % Max Size", FormatString = "P1" },
                        ["FilegroupNumberOfFiles"] = new() { Alias = "Filegroup Number of Files" },
                        ["FilegroupAutogrowFileCount"] = new() { Alias = "Filegroup Autogrow File Count", Highlighting = new CellHighlightingRuleSet("FilegroupAutogrowStatus") { IsStatusColumn = true } },
                        ["ExcludedReason"] = new() { Alias = "Excluded Reason" },
                        ["MaxSizeExcludedReason"] = new() { Alias = "Max Size Excluded Reason" },
                        ["is_read_only"] = new() { Alias = "Read Only" },
                        ["is_db_read_only"] = new() { Alias = "DB ReadOnly" },
                        ["is_in_standby"] = new() { Alias = "Standby" },
                        ["state_desc"] = new() { Alias = "State" },
                        ["ConfiguredLevel"] = new() { Alias = "Configured Level" },
                        ["FileSnapshotAge"] = new() { Alias = "File Snapshot Age", Highlighting = new CellHighlightingRuleSet("FileSnapshotAgeStatus") { IsStatusColumn = true } },
                        ["History"] = new() { Alias = "History", Link = FrontEnd.Link("DBFilesReport.FileHistoryLink"), Description = "View file space history" },
                        ["Configure"] = new() { Alias = "Configure", Link = FrontEnd.Link("DBFilesReport.FileConfigureLink"), Description = "Configure file thresholds" },
                        // Hidden columns
                        ["FileID"] = Hidden(),
                        ["InstanceID"] = Hidden(),
                        ["DatabaseID"] = Hidden(),
                        ["data_space_id"] = Hidden(),
                        ["Instance"] = Hidden(),
                        ["InstanceGroupName"] = Hidden(),
                        ["ConnectionID"] = Hidden(),
                        ["FreeSpaceStatus"] = Hidden(),
                        ["FreeSpaceWarningThreshold"] = Hidden(),
                        ["FreeSpaceCriticalThreshold"] = Hidden(),
                        ["FreeSpaceCheckType"] = Hidden(),
                        ["FileSnapshotDate"] = Hidden(),
                        ["FileSnapshotAgeStatus"] = Hidden(),
                        ["PctMaxSizeStatus"] = Hidden(),
                        ["FilegroupAutogrowStatus"] = Hidden(),
                        ["type"] = Hidden(),
                        ["state"] = Hidden(),
                        ["max_size"] = Hidden(),
                        ["growth"] = Hidden(),
                        ["is_percent_growth"] = Hidden(),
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
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                    new() { ParamName = "@FilegroupLevel", ParamType = "BIT" },
                    new() { ParamName = "@Types", ParamType = "VARCHAR" },
                    new() { ParamName = "@DriveName", ParamType = "NVARCHAR" },
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@FilegroupLevel",
                    Name = "Level",
                    DefaultValue = true,
                    DataType = typeof(bool),
                    PickerItems = new Dictionary<object, string>
                    {
                        { true, "Filegroup" },
                        { false, "File" },
                    },
                    MenuBar = true
                },
                new()
                {
                    ParameterName = "@Types",
                    Name = "Type",
                    MultiSelect = true,
                    PickerItems = new Dictionary<object, string>
                    {
                        { "0", "ROWS" },
                        { "1", "LOG" },
                        { "2", "FILESTREAM" },
                        { "4", "FULLTEXT" },
                    },
                    MenuBar = true
                }
            }
        };
    }
}
