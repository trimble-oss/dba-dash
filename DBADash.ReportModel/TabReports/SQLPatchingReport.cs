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
    public static class SQLPatchingReport
    {
        public static ColumnMetadata Hidden(int displayIndex) =>
            new() { Visible = false, DisplayIndex = displayIndex };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("SQLPatchingView"),
            ReportName = "SQL Patching",
            SchemaName = "dbo",
            ProcedureName = "SQLPatchingReport_Get",
            QualifiedProcedureName = "dbo.SQLPatchingReport_Get",
            CanEditReport = false,
            AppliesTo = CustomReport.InstanceApplicability.RegularOnly, // SQL Patching is not relevant to Azure SQL DB

            TriggerCollectionTypes = new List<string>
            {
                CollectionType.ServerProperties.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Version Info",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = Hidden(0),
                        ["ConnectionID"] = Hidden(1),
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Instance" },
                        ["SQLVersion"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Version" },
                        ["PatchDate"] = new ColumnMetadata { DisplayIndex = 4, Alias = "SQL Patch Date", Description = "Date when DBA Dash detected a version change" },
                        ["ProductVersion"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Product Version" },
                        ["ProductMajorVersion"] = Hidden(6),
                        ["ProductMinorVersion"] = Hidden(7),
                        ["ProductBuild"] = Hidden(8),
                        ["ProductRevision"] = Hidden(9),
                        ["Edition"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Edition" },
                        ["EngineEdition"] = Hidden(11),
                        ["EditionID"] = Hidden(12),
                        ["ProductLevel"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Product Level" },
                        ["ProductUpdateLevel"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Product Update Level" },
                        ["ProductUpdateReference"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Product Update Reference", Link = FrontEnd.Link("SQLPatchingReport.ProductUpdateReferenceLink") },
                        ["ProductBuildType"] = Hidden(16),
                        ["ResourceVersion"] = Hidden(17),
                        ["ResourceLastUpdateDateTime"] = Hidden(18),
                        ["LicenseType"] = Hidden(19),
                        ["NumLicenses"] = Hidden(20),
                        ["WindowsCaption"] = Hidden(21),
                        ["WindowsRelease"] = Hidden(22),
                        ["WindowsSKU"] = Hidden(23),
                        ["SupportedUntil"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Supported Until (Extended)", Description = "Date extended support expires for this version/build of SQL Server", Link = FrontEnd.Link("SQLPatchingReport.LifecycleUrlLink") },
                        ["DaysUntilSupportExpires"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Days Until Support Expires", Description = "Days until extended support expires for this version/build of SQL Server" },
                        ["MainstreamEndDate"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Supported Until (Mainstream)", Description = "Date mainstream support expires for this version of SQL Server", Link = FrontEnd.Link("SQLPatchingReport.LifecycleUrlLink") },
                        ["DaysUntilMainstreamSupportExpires"] = new ColumnMetadata { DisplayIndex = 27, Alias = "Days Until Mainstream Support Expires", Description = "Days until mainstream support expires for this version of SQL Server" },
                        ["KBList"] = new ColumnMetadata { DisplayIndex = 28, Alias = "KB List", Link = FrontEnd.Link("SQLPatchingReport.KBListLink") },
                        ["IsUpdateAvailable"] = new ColumnMetadata { DisplayIndex = 29, Alias = "Update Available?", Description = "Value is true when a later build is available." },
                        ["SPBehind"] = new ColumnMetadata { DisplayIndex = 30, Alias = "SP Behind", Description = "Service packs behind latest build" },
                        ["CUBehind"] = new ColumnMetadata { DisplayIndex = 31, Alias = "CU Behind", Description = "Cumulative updates behind latest build within this service pack" },
                        ["LatestVersion"] = new ColumnMetadata { DisplayIndex = 32, Alias = "Latest Version", Description = "Latest build available for this version of SQL" },
                        ["LatestVersionPatchLevel"] = new ColumnMetadata { DisplayIndex = 33, Alias = "Latest Version Patch Level", Description = "Latest build available for this version of SQL" },
                        ["IsWindowsUpdate"] = new ColumnMetadata { DisplayIndex = 34, Alias = "Is Windows Update", Description = "SQL Server is patched through Windows update" },
                        ["BuildReferenceVersion"] = Hidden(35),
                        ["BuildReferenceUpdated"] = Hidden(36),
                        ["LifecycleUrl"] = Hidden(37),
                    }
                },
                [1] = new CustomReportResult
                {
                    ResultName = "Patch History",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 0, Alias = "Instance" },
                        ["ChangedDate"] = new ColumnMetadata { DisplayIndex = 1, Alias = "Changed Date" },
                        ["OldVersion"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Old Version" },
                        ["NewVersion"] = new ColumnMetadata { DisplayIndex = 3, Alias = "New Version" },
                        ["OldProductLevel"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Old Product Level" },
                        ["NewProductLevel"] = new ColumnMetadata { DisplayIndex = 5, Alias = "New Product Level" },
                        ["OldProductUpdateLevel"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Old Product Update Level" },
                        ["NewProductUpdateLevel"] = new ColumnMetadata { DisplayIndex = 7, Alias = "New Product Update Level" },
                        ["OldEdition"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Old Edition" },
                        ["NewEdition"] = new ColumnMetadata { DisplayIndex = 9, Alias = "New Edition" },
                        ["Instance"] = Hidden(10),
                    }
                }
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
    }
}
