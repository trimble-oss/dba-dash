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
    public static class BackupsReport
    {
        public const string BackupReportProcedureName = "BackupReport_Get";

        public static CellHighlightingRuleSet StatusHighlight(string statusColumn) =>
            new(statusColumn) { IsStatusColumn = true };

        public static CellHighlightingRuleSet CountHighlight(string column, DBADashStatusEnum statusWhenPositive) =>
            new(column)
            {
                Rules = new List<CellHighlightingRule>
                {
                    new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = "0", Status = statusWhenPositive },
                    new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.NA },
                }
            };

        public static CellHighlightingRuleSet ConfiguredHighlight(string column, string valueWhenConfigured) =>
            new(column)
            {
                Rules = new List<CellHighlightingRule>
                {
                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = valueWhenConfigured, RelativeFontStyle = ReportFontStyle.Bold },
                }
            };

        public static CellHighlightingRuleSet FlagHighlight(string column) =>
            new(column)
            {
                Rules = new List<CellHighlightingRule>
                {
                    new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "True", Status = DBADashStatusEnum.Warning },
                }
            };

        public const string PreviousDatabaseBackupsDescription = "Backups exist that were taken of a previous database with the same name (dropped and recreated, or another database's backup restored over it).  They are not counted when checking backup thresholds.";

        public const string PreviousDatabaseBackupDescription = "This backup was taken of a previous database with the same name (dropped and recreated, or another database's backup restored over it).  It is not counted when checking backup thresholds.";

        public static ColumnMetadata Hidden(int displayIndex) =>
            new() { Visible = false, DisplayIndex = displayIndex };

        public static ColumnMetadata Num(int displayIndex, string alias, string format = "N1") =>
            new() { DisplayIndex = displayIndex, Alias = alias, FormatString = format };

        public static SystemReport Instance => new()
        {
            ViewType = FrontEnd.View("BackupsView"),
            ReportName = "Backups",
            SchemaName = "dbo",
            ProcedureName = BackupReportProcedureName,
            QualifiedProcedureName = "dbo.BackupReport_Get",
            CanEditReport = false,
            ShowStatusFilter = true,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.Backups.ToString(),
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
                        ["InstanceDisplayName"] = new ColumnMetadata { DisplayIndex = 1, Alias = "Instance", Link = FrontEnd.Link("BackupsReport.BackupInstanceDrillDownLink"), Description = "Click to view databases for this instance" },
                        ["DatabaseCount"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Database Count" },
                        ["FullOK"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Full Backup OK", Highlighting = CountHighlight("FullOK", DBADashStatusEnum.OK) },
                        ["FullNA"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Full Backup N/A" },
                        ["FullWarning"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Full Backup Warning", Highlighting = CountHighlight("FullWarning", DBADashStatusEnum.Warning) },
                        ["FullCritical"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Full Backup Critical", Highlighting = CountHighlight("FullCritical", DBADashStatusEnum.Critical) },
                        ["DiffOK"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Diff Backup OK", Highlighting = CountHighlight("DiffOK", DBADashStatusEnum.OK) },
                        ["DiffNA"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Diff Backup N/A" },
                        ["DiffWarning"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Diff Backup Warning", Highlighting = CountHighlight("DiffWarning", DBADashStatusEnum.Warning) },
                        ["DiffCritical"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Diff Backup Critical", Highlighting = CountHighlight("DiffCritical", DBADashStatusEnum.Critical) },
                        ["LogOK"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Log Backup OK", Highlighting = CountHighlight("LogOK", DBADashStatusEnum.OK) },
                        ["LogNA"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Log Backup N/A" },
                        ["LogWarning"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Log Backup Warning", Highlighting = CountHighlight("LogWarning", DBADashStatusEnum.Warning) },
                        ["LogCritical"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Log Backup Critical", Highlighting = CountHighlight("LogCritical", DBADashStatusEnum.Critical) },
                        ["FullRecoveryCount"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Full Recovery Count" },
                        ["BulkLoggedCount"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Bulk Logged Count" },
                        ["SimpleCount"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Simple Count" },
                        ["IsPartnerBackup"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Is Partner Backup" },
                        ["PreviousDatabaseBackupsCount"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Previous Database Backups", Description = PreviousDatabaseBackupsDescription, Highlighting = CountHighlight("PreviousDatabaseBackupsCount", DBADashStatusEnum.Warning) },
                        ["SnapshotDate"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Snapshot Date" },
                        ["SnapshotAge"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Snapshot Age", Highlighting = StatusHighlight("SnapshotAgeStatus") },
                        ["OldestFull"] = new ColumnMetadata { DisplayIndex = 22, Alias = "Oldest Full", Description = "Date of oldest full backup, excluding databases without a threshold configured" },
                        ["OldestDiff"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Oldest Diff", Description = "Date of oldest diff backup, excluding databases without a threshold configured" },
                        ["OldestLog"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Oldest Log", Description = "Date of oldest log backup, excluding databases without a threshold configured" },
                        ["FullBackupSizeGB"] = Num(25, "Full Backup Size (GB)"),
                        ["FullBackupMBsec"] = Num(26, "Full Backup MB/sec"),
                        ["FullBackupSizeCompressedGB"] = Num(27, "Full Backup Size (Compressed) (GB)"),
                        ["FullCompressionSavingPct"] = Num(28, "Full Compression Saving %", "P1"),
                        ["FullBackupWriteMBsec"] = Num(29, "Full Backup Write MB/sec"),
                        ["DiffBackupSizeGB"] = Num(30, "Diff Backup Size (GB)"),
                        ["DiffBackupMBsec"] = Num(31, "Diff Backup MB/sec"),
                        ["DiffBackupSizeCompressedGB"] = Num(32, "Diff Backup Size (Compressed) (GB)"),
                        ["DiffCompressionSavingPct"] = Num(33, "Diff Compression Saving %", "P1"),
                        ["DiffBackupWriteMBsec"] = Num(34, "Diff Backup Write MB/sec"),
                        ["FullChecksum"] = new ColumnMetadata { DisplayIndex = 35, Alias = "Full Checksums" },
                        ["DiffChecksum"] = new ColumnMetadata { DisplayIndex = 36, Alias = "Diff Checksums" },
                        ["LogChecksum"] = new ColumnMetadata { DisplayIndex = 37, Alias = "Log Checksums" },
                        ["FullCompressed"] = new ColumnMetadata { DisplayIndex = 38, Alias = "Full Compressed" },
                        ["DiffCompressed"] = new ColumnMetadata { DisplayIndex = 39, Alias = "Diff Compressed" },
                        ["LogCompressed"] = new ColumnMetadata { DisplayIndex = 40, Alias = "Log Compressed" },
                        ["FullPasswordProtected"] = new ColumnMetadata { DisplayIndex = 41, Alias = "Full Password Protected" },
                        ["DiffPasswordProtected"] = new ColumnMetadata { DisplayIndex = 42, Alias = "Diff Password Protected" },
                        ["LogPasswordProtected"] = new ColumnMetadata { DisplayIndex = 43, Alias = "Log Password Protected" },
                        ["FullEncrypted"] = new ColumnMetadata { DisplayIndex = 44, Alias = "Full Encrypted" },
                        ["DiffEncrypted"] = new ColumnMetadata { DisplayIndex = 45, Alias = "Diff Encrypted" },
                        ["LogEncrypted"] = new ColumnMetadata { DisplayIndex = 46, Alias = "Log Encrypted" },
                        ["SnapshotBackups"] = new ColumnMetadata { DisplayIndex = 47, Alias = "Snapshot Backups" },
                        ["DBThresholdConfiguration"] = new ColumnMetadata { DisplayIndex = 48, Alias = "DB Level Threshold Config" },
                        ["FullCompressionAlgorithms"] = new ColumnMetadata { DisplayIndex = 49, Alias = "Full Compression Algorithms" },
                        ["DiffCompressionAlgorithms"] = new ColumnMetadata { DisplayIndex = 50, Alias = "Diff Compression Algorithms" },
                        ["LogCompressionAlgorithms"] = new ColumnMetadata { DisplayIndex = 51, Alias = "Log Compression Algorithms" },
                        ["Configure"] = new ColumnMetadata { DisplayIndex = 52, Alias = "Configure", Link = FrontEnd.Link("BackupsReport.BackupConfigureThresholdLink"), Description = "Configure instance-level thresholds", Highlighting = ConfiguredHighlight("InstanceThresholdConfiguration", "True") },
                        // Hidden technical columns.
                        ["Instance"] = Hidden(53),
                        ["SnapshotAgeStatus"] = Hidden(54),
                        ["InstanceThresholdConfiguration"] = Hidden(55),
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
                        ["name"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Database", Link = new SystemDrillDownLinkColumnInfo { ReportFactory = () => LastBackupReport, ColumnToParameterMap = new Dictionary<string, string> { ["@DatabaseID"] = "DatabaseID" }, DrillDownMode = DrillDownMode.ExistingWindow }, Description = "Click to view backup history for this database" },
                        ["create_date_utc"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Created" },
                        ["recovery_model_desc"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Recovery Model" },
                        ["LastFull"] = new ColumnMetadata { DisplayIndex = 6, Alias = "Last Full", Highlighting = StatusHighlight("FullBackupStatus") },
                        ["LastDiff"] = new ColumnMetadata { DisplayIndex = 7, Alias = "Last Diff", Highlighting = StatusHighlight("DiffBackupStatus") },
                        ["LastLog"] = new ColumnMetadata { DisplayIndex = 8, Alias = "Last Log", Highlighting = StatusHighlight("LogBackupStatus") },
                        ["LastFG"] = new ColumnMetadata { DisplayIndex = 9, Alias = "Last Filegroup", Highlighting = StatusHighlight("FGBackupStatus") },
                        ["LastFGDiff"] = new ColumnMetadata { DisplayIndex = 10, Alias = "Last Filegroup Diff", Highlighting = StatusHighlight("FGDiffBackupStatus") },
                        ["LastPartial"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Last Partial", Highlighting = StatusHighlight("PartialBackupStatus") },
                        ["LastPartialDiff"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Last Partial Diff", Highlighting = StatusHighlight("PartialDiffBackupStatus") },
                        ["SnapshotBackups"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Snapshot Backup" },
                        ["IsPartnerBackup"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Is Partner Backup" },
                        ["HasPreviousDatabaseBackups"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Previous Database Backups", Description = PreviousDatabaseBackupsDescription, Highlighting = FlagHighlight("HasPreviousDatabaseBackups") },
                        ["IsFullDamaged"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Is Full Damaged" },
                        ["IsDiffDamaged"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Is Diff Damaged" },
                        ["IsLogDamaged"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Is Log Damaged" },
                        ["SnapshotDate"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Snapshot Date" },
                        ["SnapshotAge"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Snapshot Age", Highlighting = StatusHighlight("SnapshotAgeStatus") },
                        ["ThresholdsConfiguredLevel"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Threshold Configured Level" },
                        ["FullBackupExcludedReason"] = new ColumnMetadata { DisplayIndex = 22, Alias = "Full Backup Excluded Reason" },
                        ["DiffBackupExcludedReason"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Diff Backup Excluded Reason" },
                        ["LogBackupExcludedReason"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Log Backup Excluded Reason" },
                        ["LogBackupWarningThreshold"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Log Backup Warning Threshold" },
                        ["LogBackupCriticalThreshold"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Log Backup Critical Threshold" },
                        ["FullBackupWarningThreshold"] = new ColumnMetadata { DisplayIndex = 27, Alias = "Full Backup Warning Threshold" },
                        ["FullBackupCriticalThreshold"] = new ColumnMetadata { DisplayIndex = 28, Alias = "Full Backup Critical Threshold" },
                        ["DiffBackupWarningThreshold"] = new ColumnMetadata { DisplayIndex = 29, Alias = "Diff Backup Warning Threshold" },
                        ["DiffBackupCriticalThreshold"] = new ColumnMetadata { DisplayIndex = 30, Alias = "Diff Backup Critical Threshold" },
                        ["ConsiderPartialBackups"] = new ColumnMetadata { DisplayIndex = 31, Alias = "Consider Partial Backups" },
                        ["ConsiderFGBackups"] = new ColumnMetadata { DisplayIndex = 32, Alias = "Consider FG Backups" },
                        ["ConsiderCopyOnlyBackups"] = new ColumnMetadata { DisplayIndex = 33, Alias = "Consider Copy Only Backups" },
                        ["ConsiderSnapshotBackups"] = new ColumnMetadata { DisplayIndex = 34, Alias = "Consider Snapshot Backups" },
                        ["ConsiderFullBackupWithDiffThreshold"] = new ColumnMetadata { DisplayIndex = 35, Alias = "Ignore DIFF Threshold if FULL meets criteria" },
                        ["LastFullDuration"] = new ColumnMetadata { DisplayIndex = 36, Alias = "Last Full Duration" },
                        ["FullBackupSizeGB"] = Num(37, "Full Backup Size (GB)"),
                        ["FullBackupMBsec"] = Num(38, "Full Backup MB/sec"),
                        ["FullBackupSizeCompressedGB"] = Num(39, "Full Backup Size (Compressed) (GB)"),
                        ["FullCompressionSavingPct"] = Num(40, "Full Compression Saving %", "P1"),
                        ["FullBackupWriteMBsec"] = Num(41, "Full Backup Write MB/sec"),
                        ["DiffBackupSizeGB"] = Num(42, "Diff Backup Size (GB)"),
                        ["DiffBackupMBsec"] = Num(43, "Diff Backup MB/sec"),
                        ["DiffBackupSizeCompressedGB"] = Num(44, "Diff Backup Size (Compressed) (GB)"),
                        ["DiffCompressionSavingPct"] = Num(45, "Diff Compression Saving %", "P1"),
                        ["DiffBackupWriteMBsec"] = Num(46, "Diff Backup Write MB/sec"),
                        ["IsFullChecksum"] = new ColumnMetadata { DisplayIndex = 47, Alias = "Full Checksum" },
                        ["IsDiffChecksum"] = new ColumnMetadata { DisplayIndex = 48, Alias = "Diff Checksum" },
                        ["IsLogChecksum"] = new ColumnMetadata { DisplayIndex = 49, Alias = "Log Checksum" },
                        ["IsFullCompressed"] = new ColumnMetadata { DisplayIndex = 50, Alias = "Full Compressed" },
                        ["IsDiffCompressed"] = new ColumnMetadata { DisplayIndex = 51, Alias = "Diff Compressed" },
                        ["IsLogCompressed"] = new ColumnMetadata { DisplayIndex = 52, Alias = "Log Compressed" },
                        ["IsFullPasswordProtected"] = new ColumnMetadata { DisplayIndex = 53, Alias = "Full Password Protected" },
                        ["IsDiffPasswordProtected"] = new ColumnMetadata { DisplayIndex = 54, Alias = "Diff Password Protected" },
                        ["IsLogPasswordProtected"] = new ColumnMetadata { DisplayIndex = 55, Alias = "Log Password Protected" },
                        ["IsFullEncrypted"] = new ColumnMetadata { DisplayIndex = 56, Alias = "Full Encrypted" },
                        ["IsDiffEncrypted"] = new ColumnMetadata { DisplayIndex = 57, Alias = "Diff Encrypted" },
                        ["IsLogEncrypted"] = new ColumnMetadata { DisplayIndex = 58, Alias = "Log Encrypted" },
                        ["FullCompressionAlgorithm"] = new ColumnMetadata { DisplayIndex = 59, Alias = "Full Compression Algorithm" },
                        ["DiffCompressionAlgorithm"] = new ColumnMetadata { DisplayIndex = 60, Alias = "Diff Compression Algorithm" },
                        ["LogCompressionAlgorithm"] = new ColumnMetadata { DisplayIndex = 61, Alias = "Log Compression Algorithm" },
                        ["Configure"] = new ColumnMetadata { DisplayIndex = 62, Alias = "Configure", Link = FrontEnd.Link("BackupsReport.BackupConfigureThresholdLink.Database"), Description = "Configure database-level thresholds", Highlighting = ConfiguredHighlight("ThresholdsConfiguredLevel", "Database") },
                        // Hidden technical columns - status enums driving cell highlighting and values not displayed.
                        ["Instance"] = Hidden(63),
                        ["recovery_model"] = Hidden(64),
                        ["FullBackupStatus"] = Hidden(65),
                        ["DiffBackupStatus"] = Hidden(66),
                        ["LogBackupStatus"] = Hidden(67),
                        ["BackupStatus"] = Hidden(68),
                        ["PartialBackupStatus"] = Hidden(69),
                        ["PartialDiffBackupStatus"] = Hidden(70),
                        ["FGBackupStatus"] = Hidden(71),
                        ["FGDiffBackupStatus"] = Hidden(72),
                        ["SnapshotAgeStatus"] = Hidden(73),
                        ["create_date"] = Hidden(74),
                        ["UTCOffset"] = Hidden(75),
                        ["LastFullDurationSec"] = Hidden(76),
                        ["LastDiffDuration"] = Hidden(77),
                        ["LastDiffDurationSec"] = Hidden(78),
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

        /// <summary>
        /// Per-database backup history, reached by drilling into a database from the detail grid.  Wraps the
        /// legacy dbo.LastBackup_Get proc.
        /// </summary>
        public static SystemReport LastBackupReport => new()
        {
            ViewType = FrontEnd.View("BackupsView"),
            ReportName = "Last Backup",
            SchemaName = "dbo",
            ProcedureName = "LastBackup_Get",
            QualifiedProcedureName = "dbo.LastBackup_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>(),
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Last Backup",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["name"] = new ColumnMetadata { DisplayIndex = 0, Alias = "Database" },
                        ["recovery_model"] = new ColumnMetadata { DisplayIndex = 1, Alias = "Recovery Model" },
                        ["backup_type_desc"] = new ColumnMetadata { DisplayIndex = 2, Alias = "Type" },
                        ["backup_start_date_utc"] = new ColumnMetadata { DisplayIndex = 3, Alias = "Start Date" },
                        ["backup_finish_date_utc"] = new ColumnMetadata { DisplayIndex = 4, Alias = "Finish Date" },
                        ["BackupDuration"] = new ColumnMetadata { DisplayIndex = 5, Alias = "Duration" },
                        ["BackupSizeGB"] = Num(6, "Backup Size (GB)"),
                        ["BackupMBsec"] = Num(7, "Backup MB/sec"),
                        ["BackupSizeCompressedGB"] = Num(8, "Backup Size (Compressed) (GB)"),
                        ["CompressionSavingPct"] = Num(9, "Compression Saving %", "P1"),
                        ["BackupWriteMBsec"] = Num(10, "Backup Write MB/sec"),
                        ["IsPartnerBackup"] = new ColumnMetadata { DisplayIndex = 11, Alias = "Is Partner Backup" },
                        ["Partner"] = new ColumnMetadata { DisplayIndex = 12, Alias = "Partner" },
                        ["IsPreviousDatabaseBackup"] = new ColumnMetadata { DisplayIndex = 13, Alias = "Previous Database Backup", Description = PreviousDatabaseBackupDescription, Highlighting = FlagHighlight("IsPreviousDatabaseBackup") },
                        ["is_damaged"] = new ColumnMetadata { DisplayIndex = 14, Alias = "Is Damaged" },
                        ["has_backup_checksums"] = new ColumnMetadata { DisplayIndex = 15, Alias = "Checksum" },
                        ["IsCompressed"] = new ColumnMetadata { DisplayIndex = 16, Alias = "Is Compressed" },
                        ["is_password_protected"] = new ColumnMetadata { DisplayIndex = 17, Alias = "Password Protected" },
                        ["IsEncrypted"] = new ColumnMetadata { DisplayIndex = 18, Alias = "Encrypted" },
                        ["is_snapshot"] = new ColumnMetadata { DisplayIndex = 19, Alias = "Snapshot Backup" },
                        ["has_bulk_logged_data"] = new ColumnMetadata { DisplayIndex = 20, Alias = "Has Bulk Logged Data" },
                        ["is_readonly"] = new ColumnMetadata { DisplayIndex = 21, Alias = "Readonly" },
                        ["is_force_offline"] = new ColumnMetadata { DisplayIndex = 22, Alias = "Force Offline" },
                        ["is_single_user"] = new ColumnMetadata { DisplayIndex = 23, Alias = "Single User" },
                        ["key_algorithm"] = new ColumnMetadata { DisplayIndex = 24, Alias = "Key Algorithm" },
                        ["encryptor_type"] = new ColumnMetadata { DisplayIndex = 25, Alias = "Encryptor Type" },
                        ["compression_algorithm"] = new ColumnMetadata { DisplayIndex = 26, Alias = "Compression Algorithm" },
                        // Hidden technical columns.
                        ["DatabaseID"] = Hidden(27),
                        ["type"] = Hidden(28),
                        ["BackupDurationSec"] = Hidden(29),
                        ["has_incomplete_metadata"] = Hidden(30),
                        ["is_copy_only"] = Hidden(31),
                    }
                }
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@DatabaseID", ParamType = "INT" },
                }
            }
        };
    }
}
