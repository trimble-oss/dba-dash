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
    public static class DBSpaceReport
    {
        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("SpaceTracking"),
            ReportName = "DB Space",
            SchemaName = "dbo",
            ProcedureName = "DBSpace_Get",
            QualifiedProcedureName = "dbo.DBSpace_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { CollectionType.DBFiles.ToString() },
            ChartLocation = CustomReport.ChartLocations.Right,
            ChartSplitPercentage = 0.7,
            Charts = new List<CustomReportChart>
            {
                new()
                {
                    TableIndex = 0,
                    Config = new PieChartConfiguration
                    {
                        CategoryColumn = "Grp",
                        ValueColumn = "AllocatedGB",
                        MinSlicePercent = 2,
                        OtherLabel = "{Other}",
                        DataLabelMode = PieLabelMode.ValueAndPercent,
                        DataLabelsValueFormat = "N1",
                        DataLabelsValueSuffix = " GB"
                    }
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        ResultName = "DB Space",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Grp", new ColumnMetadata { Alias = "Name", Link = FrontEnd.Link("DBSpaceReport.SpaceTrackingDrillDownLink"), Description = "Click to drill down" } },
                            { "AllocatedGB", new ColumnMetadata { Alias = "Allocated (GB)", FormatString = "N1", Description = "Allocated space in GB" } },
                            { "UsedGB", new ColumnMetadata { Alias = "Used (GB)", FormatString = "N1", Description = "Used space in GB" } },
                            { "AllocatedMB", new ColumnMetadata { Alias = "Allocated (MB)", FormatString = "N1", Visible = false, Description = "Allocated space in MB" } },
                            { "UsedMB", new ColumnMetadata { Alias = "Used (MB)", FormatString = "N1", Visible = false, Description = "Used space in MB" } },
                            { "AllocatedTB", new ColumnMetadata { Alias = "Allocated (TB)", FormatString = "N3", Visible = false, Description = "Allocated space in TB" } },
                            { "UsedTB", new ColumnMetadata { Alias = "Used (TB)", FormatString = "N3", Visible = false, Description = "Used space in TB" } },
                            { "Pct", new ColumnMetadata { Alias = "Pct", FormatString = "P2", Visible = false, Description = "Percentage of total allocated space" } },
                            { "DatabaseID", new ColumnMetadata { Visible = false } },
                            {
                                "Tables", new ColumnMetadata
                                {
                                    Description = "The database's largest tables - from the TableSize collection, or the IndexDefinitions collection where TableSize doesn't have the database.  Click to view.",
                                    Link = new SystemDrillDownLinkColumnInfo
                                    {
                                        ReportFactory = () => TableSizeReport.Instance,
                                        ColumnToParameterMap = new Dictionary<string, string> { { "@DatabaseID", "DatabaseID" } }
                                    }
                                }
                            },
                        }
                    }
                }
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                    new() { ParamName = "@InstanceGroupName", ParamType = "NVARCHAR" },
                    new() { ParamName = "@DBName", ParamType = "NVARCHAR" },
                    new() { ParamName = "@ShowHidden", ParamType = "BIT" },
                }
            }
        };
    }
}
