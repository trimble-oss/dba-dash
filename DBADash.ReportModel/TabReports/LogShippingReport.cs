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
    public static class LogShippingReport
    {
        public static CellHighlightingRuleSet StatusHighlight() =>
            new("Status") { IsStatusColumn = true };

        public static CellHighlightingRuleSet SnapshotHighlight() =>
            new("SnapshotAgeStatus") { IsStatusColumn = true };

        public static CellHighlightingRuleSet ConfiguredHighlight(string column, string valueWhenConfigured) =>
            new(column)
            {
                Rules = new List<CellHighlightingRule>
                {
                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = valueWhenConfigured, RelativeFontStyle = ReportFontStyle.Bold },
                }
            };

        public static ColumnMetadata Hidden(int displayIndex) =>
            new() { Visible = false, DisplayIndex = displayIndex };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("LogShippingView"),
            ReportName = "Log Shipping",
            SchemaName = "dbo",
            ProcedureName = "LogShippingReport_Get",
            QualifiedProcedureName = "dbo.LogShippingReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.LogRestores.ToString(),
                CollectionType.Databases.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Summary",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = Hidden(0),
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 1, Alias = "Instance", Link = FrontEnd.Link("LogShippingReport.LogShippingInstanceDrillDownLink"), Description = "Click to view databases for this instance" },
                        ["PrimaryInstances"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Primary Instance", Description = "Primary instance from the configured log shipping pairs.  Blank if not configured (Configure > Log Shipping Pairs)" },
                        ["StatusDescription"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Status", Highlighting = StatusHighlight() },
                        ["Status"] = Hidden(4),
                        ["LogShippedDBCount"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Log Shipped DBs" },
                        ["OKCount"] = new ColumnMetadata { DisplayIndex = 6, Alias = "OK", Description = "Log shipped databases within the thresholds, including new databases" },
                        ["WarningCount"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Warning" },
                        ["CriticalCount"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Critical" },
                        ["MissingCount"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Missing", Description = "Databases on the primary that are not log shipped to this instance.  Requires log shipping pairs to be configured." },
                        ["NotOnPrimaryCount"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Not on Primary", Description = "Databases on this instance that are not on the configured primary (e.g. dropped or renamed on the primary).  Status is evaluated using the thresholds unless overridden in the threshold configuration.  Requires log shipping pairs to be configured." },
                        ["NewDatabaseCount"] = new ColumnMetadata { DisplayIndex = 11, Alias = "New DBs", Description = "Databases within the new database exclude period, including any that are already OK.  They are not highlighted as warning or critical until the period ends.  Configured in the thresholds." },
                        ["AwaitingRestoreCount"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Awaiting Log Restore", Description = "New databases with no log restore since they were created (N/A status).  The full restore might still be running." },
                        ["CatchingUpCount"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Catching Up", Description = "New databases that are restoring logs but are still outside the thresholds (N/A status)" },
                        ["MaxTotalTimeBehindDuration"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Max Total Time Behind" },
                        ["MinTotalTimeBehindDuration"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Min Total Time Behind" },
                        ["AvgTotalTimeBehindDuration"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Avg Total Time Behind" },
                        ["MaxLatencyOfLastDuration"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Max Latency of Last" },
                        ["MinLatencyOfLastDuration"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Min Latency of Last" },
                        ["AvgLatencyOfLastDuration"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Avg Latency of Last" },
                        ["MaxTimeSinceLastDuration"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Max Time Since Last" },
                        ["MinTimeSinceLastDuration"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Min Time Since Last" },
                        ["AvgTimeSinceLastDuration"] = new ColumnMetadata { DisplayIndex = 22, Alias = "Avg Time Since Last" },
                        ["SnapshotAgeDuration"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Snapshot Age", Highlighting = SnapshotHighlight() },
                        ["MinDateOfLastBackupRestored"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Backup Date of Oldest File" },
                        ["MaxDateOfLastBackupRestored"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Backup Date of Newest File" },
                        ["MinLastRestoreCompleted"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Restore Date of Oldest File" },
                        ["MaxLastRestoreCompleted"] = new ColumnMetadata { DisplayIndex = 27, Alias = "Restore Date of Newest File" },
                        ["Configure"] = new ColumnMetadata { DisplayIndex = 28, Alias = "Configure", Link = FrontEnd.Link("LogShippingReport.LogShippingConfigureThresholdLink"), Description = "Configure instance-level thresholds", Highlighting = ConfiguredHighlight("InstanceLevelThreshold", "True") },
                        // Numeric (minutes) columns - hidden by default, available via the column chooser.
                        ["MaxTotalTimeBehind"] = Hidden(29),
                        ["MinTotalTimeBehind"] = Hidden(30),
                        ["AvgTotalTimeBehind"] = Hidden(31),
                        ["MaxLatencyOfLast"] = Hidden(32),
                        ["MinLatencyOfLast"] = Hidden(33),
                        ["AvgLatencyOfLast"] = Hidden(34),
                        ["MaxTimeSinceLast"] = Hidden(35),
                        ["MinTimeSinceLast"] = Hidden(36),
                        ["AvgTimeSinceLast"] = Hidden(37),
                        ["SnapshotAge"] = Hidden(38),
                        ["SnapshotAgeStatus"] = Hidden(39),
                        ["InstanceLevelThreshold"] = Hidden(40),
                        ["DatabaseLevelThresholds"] = Hidden(41),
                    }
                },
                [1] = new CustomReportResult
                {
                    ResultName = "Detail",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceID"] = Hidden(0),
                        ["DatabaseID"] = Hidden(1),
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Instance" },
                        ["name"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Database" },
                        ["PrimaryInstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Primary Instance", Description = "Primary instance from the configured log shipping pairs" },
                        ["StatusDescription"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Status", Highlighting = StatusHighlight() },
                        ["ExcludedBy"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Excluded By", Description = "Exclusion pattern that matched the database (Configure > Exclusions)" },
                        ["Status"] = Hidden(7),
                        ["restore_date"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Restore Date" },
                        ["backup_start_date"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Backup Start Date" },
                        ["TotalTimeBehindDuration"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Total Time Behind" },
                        ["LatencyOfLastDuration"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Latency of Last" },
                        ["TimeSinceLastDuration"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Time Since Last" },
                        ["SnapshotAgeDuration"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Snapshot Age", Highlighting = SnapshotHighlight() },
                        ["SnapshotDate"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Snapshot Date" },
                        ["last_file"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Last File" },
                        ["create_date"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Create Date", Description = "When the database was created.  Missing and Conflict rows show the primary's database; other rows show the database on this instance." },
                        ["DatabaseAgeDuration"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Database Age" },
                        ["ThresholdConfiguredLevel"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Threshold Level" },
                        ["Configure"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Configure", Link = FrontEnd.Link("LogShippingReport.LogShippingConfigureThresholdLink.Database"), Description = "Configure database-level thresholds", Highlighting = ConfiguredHighlight("ThresholdConfiguredLevel", "Database") },
                        // Numeric (minutes) columns - hidden by default, available via the column chooser.
                        ["TotalTimeBehind"] = Hidden(18),
                        ["LatencyOfLast"] = Hidden(19),
                        ["TimeSinceLast"] = Hidden(20),
                        ["SnapshotAge"] = Hidden(21),
                        ["SnapshotAgeStatus"] = Hidden(22),
                        ["IsMissing"] = Hidden(23),
                        ["PrimaryInstanceID"] = Hidden(24),
                        ["state_desc"] = new ColumnMetadata { Visible = false, DisplayIndex = 25, Alias = "State" },
                        ["IsExcluded"] = Hidden(26),
                        ["IsNotOnPrimary"] = Hidden(27),
                    }
                }
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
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
