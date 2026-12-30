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
    public static class DatabaseOptionsReport
    {
        public const int MAX_VLF_WARNING_THRESHOLD = 1000;

        public const int MAX_VLF_CRITICAL_THRESHOLD = 10000;

        /// <summary>
        /// Creates a highlighting rule set that colors cells based on count: > 0 shows the specified status, 0 shows OK, null shows NA
        /// </summary>
        public static CellHighlightingRuleSet CountStatusRuleSet(string columnName, DBADashStatusEnum nonZeroStatus) => new(columnName)
        {
            Rules = new List<CellHighlightingRule>
            {
                new() { ConditionType = CellHighlightingRule.ConditionTypes.IsNull, Status = DBADashStatusEnum.NA },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = "0", Status = nonZeroStatus },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.OK },
            }
        };

        /// <summary>
        /// Creates a drill-down link to detail mode with an optional filter on the detail grid (result set 0).
        /// Maps both @InstanceIDs and @InstanceGroupName so Azure DB instances (NULL InstanceID) work.
        /// </summary>
        public static SystemDrillDownLinkColumnInfo DrillDownLink(string detailFilter = null) => new()
        {
            ReportFactory = () => DetailInstance,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ColumnToParameterMap = new Dictionary<string, string>
            {
                { "@InstanceIDs", "InstanceID" },
                { "@InstanceGroupName", "Instance" },
            },
            GridFilters = string.IsNullOrEmpty(detailFilter) ? null : new Dictionary<int, string> { { 0, detailFilter } },
        };

        /// <summary>
        /// Creates a drill-down link that builds the filter dynamically from row values.
        /// </summary>
        public static SystemDrillDownLinkColumnInfo DrillDownLinkDynamic(Func<IDrillDownSource, string> filterBuilder) => new()
        {
            ReportFactory = () => DetailInstance,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ColumnToParameterMap = new Dictionary<string, string>
            {
                { "@InstanceIDs", "InstanceID" },
                { "@InstanceGroupName", "Instance" },
            },
            GridFilterFactory = row =>
            {
                var filter = filterBuilder(row);
                return string.IsNullOrEmpty(filter) ? null : new Dictionary<int, string> { { 0, filter } };
            },
        };

        public static ColumnMetadata SummaryColumnWithHighlighting(string alias, string description, DBADashStatusEnum nonZeroStatus, string columnName, string detailFilter) => new()
        {
            Alias = alias,
            Description = description,
            Link = DrillDownLink(detailFilter),
            Highlighting = CountStatusRuleSet(columnName, nonZeroStatus),
        };

        /// <summary>
        /// Boolean rule: true = OK, false = notOkStatus
        /// </summary>
        public static CellHighlightingRuleSet BoolTrueIsOk(string columnName, DBADashStatusEnum notOkStatus) => new(columnName)
        {
            Rules = new List<CellHighlightingRule>
            {
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "True", Status = DBADashStatusEnum.OK },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = notOkStatus },
            }
        };

        /// <summary>
        /// Boolean rule: false = OK, true = notOkStatus
        /// </summary>
        public static CellHighlightingRuleSet BoolFalseIsOk(string columnName, DBADashStatusEnum notOkStatus) => new(columnName)
        {
            Rules = new List<CellHighlightingRule>
            {
                new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "False", Status = DBADashStatusEnum.OK },
                new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = notOkStatus },
            }
        };

        public static SystemReport SummaryInstance => new()
        {
            ViewType = FrontEnd.View("DBOptionsReport"),
            ReportName = "DB Options",
            SchemaName = "dbo",
            ProcedureName = "DBOptionsSummary_Get",
            SinglePageLayout = true,
            QualifiedProcedureName = "dbo.DBOptionsSummary_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { CollectionType.Databases.ToString() },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        ResultName = "Summary",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Instance", new ColumnMetadata { Alias = "Instance", Description = "Instance group name", Link = DrillDownLink() }},
                            { "InstanceID", new ColumnMetadata { Visible = false } },
                            { "Page Verify Not Optimal", SummaryColumnWithHighlighting("Page Verify\nNot Optimal", "Page verify should be set to CHECKSUM which can help detect corruption", DBADashStatusEnum.Critical, "Page Verify Not Optimal", "page_verify_option <> 2") },
                            { "Auto Close", SummaryColumnWithHighlighting("Auto\nClose", "Auto close should be set to OFF. Opening and closing the database after each connection can result in performance issues", DBADashStatusEnum.Critical, "Auto Close", "is_auto_close_on = 1") },
                            { "Auto Shrink", SummaryColumnWithHighlighting("Auto\nShrink", "Auto shrink should be set to OFF. Constant growing and shrinking of database files will result in performance issues", DBADashStatusEnum.Critical, "Auto Shrink", "is_auto_shrink_on = 1") },
                            { "Auto Create Stats Disabled", SummaryColumnWithHighlighting("Auto Create\nStats Disabled", "Auto create statistics should be enabled", DBADashStatusEnum.Warning, "Auto Create Stats Disabled", "is_auto_create_stats_on = 0") },
                            { "Auto Update Stats Disabled", SummaryColumnWithHighlighting("Auto Update\nStats Disabled", "Auto update statistics should be enabled", DBADashStatusEnum.Warning, "Auto Update Stats Disabled", "is_auto_update_stats_on = 0") },
                            { "Old Compat Level", new ColumnMetadata
                                {
                                    Alias = "Old Compat\nLevel",
                                    Description = "Use the latest compatibility level to benefit from new performance improvements",
                                    Link = DrillDownLinkDynamic(row => row.TryGetValue("Max Supported Compatibility Level", out var level, out _) ? $"compatibility_level < {Convert.ToInt32(level)}" : null),
                                    Highlighting = CountStatusRuleSet("Old Compat Level", DBADashStatusEnum.Warning),
                                }
                            },
                            { "Trustworthy", SummaryColumnWithHighlighting("Trust\nworthy", "Trustworthy should be set to OFF. This setting has security risks", DBADashStatusEnum.Warning, "Trustworthy", "is_trustworthy_on = 1 AND DatabaseName <> 'msdb'") },
                            { "Online", new ColumnMetadata { Description = "Database is online ready for queries", Link = DrillDownLink("state = 0") } },
                            { "Offline", SummaryColumnWithHighlighting("Offline", "Database has been taken offline and is unavailable", DBADashStatusEnum.Warning, "Offline", "state IN(6, 10)") },
                            { "Restoring", new ColumnMetadata { Description = "Database is restoring", Link = DrillDownLink("state = 1") } },
                            { "Recovering", SummaryColumnWithHighlighting("Recovering", "Database is waiting for recovery process to complete", DBADashStatusEnum.Warning, "Recovering", "state = 2") },
                            { "Recovery Pending", SummaryColumnWithHighlighting("Recovery\nPending", "SQL Server encountered a resource related error during recovery", DBADashStatusEnum.Critical, "Recovery Pending", "state = 3") },
                            { "Suspect", SummaryColumnWithHighlighting("Suspect", "Database couldn't be recovered and might be damaged", DBADashStatusEnum.Critical, "Suspect", "state = 4") },
                            { "Emergency", SummaryColumnWithHighlighting("Emergency", "User has changed the database state to EMERGENCY", DBADashStatusEnum.Critical, "Emergency", "state = 5") },
                            { "Standby", new ColumnMetadata { Description = "Database is restoring and has been brought online with STANDBY", Link = DrillDownLink("is_in_standby = 1") } },
                            { "Max VLF Count", new ColumnMetadata
                                {
                                    Alias = "Max VLF\nCount",
                                    Description = "Too many virtual log files (VLF) can slow down log backups and database recovery",
                                    Link = DrillDownLinkDynamic(row => row.TryGetValue("Max VLF Count", out var vlfs, out _) ? $"VLFCount >= {Math.Min(MAX_VLF_WARNING_THRESHOLD + 1, Convert.ToInt32(vlfs))}" : null),
                                    Highlighting = new CellHighlightingRuleSet("Max VLF Count")
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.IsNull, Status = DBADashStatusEnum.NA },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = "10000", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = "1000", Status = DBADashStatusEnum.Warning },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.OK },
                                        }
                                    }
                                }
                            },
                            { "Not Using Indirect Checkpoints", SummaryColumnWithHighlighting("Not Using\nIndirect\nCheckpoints", "Indirect checkpoints can improve database recovery time and reduce checkpoint related I/O spiking", DBADashStatusEnum.Warning, "Not Using Indirect Checkpoints", "target_recovery_time_in_seconds=0 and database_id>4") },
                            { "None-Default Target Recovery Time", SummaryColumnWithHighlighting("Non-Default\nTarget\nRecovery Time", "Defaults: 0=Automatic checkpoints, 60=Indirect checkpoints (default from SQL 2016)", DBADashStatusEnum.Warning, "None-Default Target Recovery Time", "target_recovery_time_in_seconds NOT IN(0,60)") },
                            { "Max Supported Compatibility Level", new ColumnMetadata { Visible = false } },
                            { "RCSI Count", new ColumnMetadata { Alias = "RCSI\nCount", Description = "Count of user databases using read committed snapshot isolation level", Link = DrillDownLink("is_read_committed_snapshot_on=1 AND database_id > 4") } },
                            { "User Database Count", new ColumnMetadata { Alias = "User DB\nCount", Description = "Count of databases excluding system databases", Link = DrillDownLink("database_id > 4") } },
                            { "ADR", new ColumnMetadata { Description = "Count of databases with ADR (Accelerated Database Recovery) enabled", Link = DrillDownLink("is_accelerated_database_recovery_on=1") } },
                            { "Optimized Locking", new ColumnMetadata { Alias = "Optimized\nLocking", Description = "Count of databases with optimized locking enabled (SQL 2025)", Link = DrillDownLink("is_optimized_locking_on=1") } },
                            { "TDE", new ColumnMetadata { Description = "Count of user databases with Transparent data encryption (TDE) enabled", Link = DrillDownLink("is_encrypted = 1 AND database_id > 4") } },
                            { "Read Only", new ColumnMetadata { Alias = "Read\nOnly", Description = "Count of databases marked read only", Link = DrillDownLink("is_read_only = 1") } },
                            { "CDC", new ColumnMetadata { Description = "Count of databases where change data capture (CDC) is enabled", Link = DrillDownLink("is_cdc_enabled = 1") } },
                        }
                    }
                },
                {
                    1, new CustomReportResult
                    {
                        ResultName = "Options History",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Instance", new ColumnMetadata { Alias = "Instance", Description = "Instance name" } },
                            { "InstanceGroupName", new ColumnMetadata { Alias = "Instance\nGroup", Description = "Instance group name" } },
                            { "DB", new ColumnMetadata { Alias = "Database", Description = "Database name" } },
                            { "Setting", new ColumnMetadata { Alias = "Setting", Description = "Setting that was changed" } },
                            { "OldValue", new ColumnMetadata { Alias = "Old Value", Description = "Previous value of the setting" } },
                            { "NewValue", new ColumnMetadata { Alias = "New Value", Description = "New value of the setting" } },
                            { "ChangeDate", new ColumnMetadata { Alias = "Change Date", Description = "Date and time the change occurred" } },
                        }
                    }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@ExcludeStateChanges",
                    Name = "Exclude State Changes",
                    PickerItems = new Dictionary<object, string>
                    {
                        { true, "Yes" },
                        { false, "No" },
                    },
                    DefaultValue = true,
                    MenuBar = false,
                    DataType = typeof(bool)
                },
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceIDs",
                        ParamType = "IDS",
                    },
                    new()
                    {
                        ParamName = "@DatabaseID",
                        ParamType = "INT",
                    },
                    new()
                    {
                        ParamName = "@ExcludeStateChanges",
                        ParamType = "BIT",
                    },
                }
            },
        };

        public static SystemReport DetailInstance => new()
        {
            ViewType = FrontEnd.View("DBOptionsReport"),
            ReportName = "DB Options Detail",
            SchemaName = "dbo",
            ProcedureName = "DBOptionsDetail_Get",
            QualifiedProcedureName = "dbo.DBOptionsDetail_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string> { CollectionType.Databases.ToString() },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        ResultName = "Detail",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Instance", new ColumnMetadata { Alias = "Instance", Description = "Instance group name" } },
                            { "DatabaseID", new ColumnMetadata { Visible = false } },
                            { "InstanceID", new ColumnMetadata { Visible = false } },
                            { "DatabaseName", new ColumnMetadata { Alias = "Database\nName", Description = "Database name" } },
                            { "database_id", new ColumnMetadata { Alias = "DB\nID", Description = "Database ID" } },
                            { "compatibility_level", new ColumnMetadata { Alias = "Compat\nLevel", Description = "Database compatibility level" } },
                            { "MaxSupportedCompatibilityLevel", new ColumnMetadata { Visible = false } },
                            { "state", new ColumnMetadata
                                {
                                    Alias = "State",
                                    Description = "Database state code",
                                    Highlighting = new CellHighlightingRuleSet("state")
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "0", Status = DBADashStatusEnum.OK },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "2", Status = DBADashStatusEnum.Warning },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "3", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "4", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "5", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.NA },
                                        }
                                    }
                                }
                            },
                            { "state_desc", new ColumnMetadata
                                {
                                    Alias = "State\nDesc",
                                    Description = "Database state description",
                                    Highlighting = new CellHighlightingRuleSet("state", evaluateConditionAgainstDataSource: true)
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "0", Status = DBADashStatusEnum.OK },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "2", Status = DBADashStatusEnum.Warning },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "3", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "4", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "5", Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.NA },
                                        }
                                    }
                                }
                            },
                            { "recovery_model_desc", new ColumnMetadata { Alias = "Recovery\nModel", Description = "Database recovery model" } },
                            { "page_verify_option", new ColumnMetadata
                                {
                                    Alias = "Page\nVerify\nOption",
                                    Description = "Page verify option code",
                                    Highlighting = new CellHighlightingRuleSet("page_verify_option_desc", evaluateConditionAgainstDataSource: true)
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "CHECKSUM", Status = DBADashStatusEnum.OK },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.Critical },
                                        }
                                    }
                                }
                            },
                            { "page_verify_option_desc", new ColumnMetadata
                                {
                                    Alias = "Page\nVerify",
                                    Description = "Page verify should be set to CHECKSUM which can help detect corruption",
                                    Highlighting = new CellHighlightingRuleSet("page_verify_option_desc")
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "CHECKSUM", Status = DBADashStatusEnum.OK },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.Critical },
                                        }
                                    }
                                }
                            },
                            { "is_auto_close_on", new ColumnMetadata
                                {
                                    Alias = "Auto\nClose",
                                    Description = "Auto close should be set to OFF",
                                    Highlighting = BoolFalseIsOk("is_auto_close_on", DBADashStatusEnum.Critical),
                                }
                            },
                            { "is_auto_shrink_on", new ColumnMetadata
                                {
                                    Alias = "Auto\nShrink",
                                    Description = "Auto shrink should be set to OFF",
                                    Highlighting = BoolFalseIsOk("is_auto_shrink_on", DBADashStatusEnum.Critical),
                                }
                            },
                            { "is_auto_create_stats_on", new ColumnMetadata
                                {
                                    Alias = "Auto\nCreate\nStats",
                                    Description = "Auto create statistics should be enabled",
                                    Highlighting = BoolTrueIsOk("is_auto_create_stats_on", DBADashStatusEnum.Warning),
                                }
                            },
                            { "is_auto_update_stats_on", new ColumnMetadata
                                {
                                    Alias = "Auto\nUpdate\nStats",
                                    Description = "Auto update statistics should be enabled",
                                    Highlighting = BoolTrueIsOk("is_auto_update_stats_on", DBADashStatusEnum.Warning),
                                }
                            },
                            { "is_trustworthy_on", new ColumnMetadata { Alias = "Trust\nworthy", Description = "Trustworthy should be set to OFF" } },
                            { "target_recovery_time_in_seconds", new ColumnMetadata
                                {
                                    Alias = "Target\nRecovery\nTime (s)",
                                    Description = "Defaults: 0=Automatic checkpoints, 60=Indirect checkpoints",
                                    Highlighting = new CellHighlightingRuleSet("target_recovery_time_in_seconds")
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.IsNull, Status = DBADashStatusEnum.NA },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.Equals, Value1 = "60", Status = DBADashStatusEnum.OK },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.Warning },
                                        }
                                    }
                                }
                            },
                            { "VLFCount", new ColumnMetadata
                                {
                                    Alias = "VLF\nCount",
                                    Description = "Too many virtual log files can slow down log backups and database recovery",
                                    FormatString = "N0",
                                    Highlighting = new CellHighlightingRuleSet("VLFCount")
                                    {
                                        Rules = new List<CellHighlightingRule>
                                        {
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.IsNull, Status = DBADashStatusEnum.NA },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = MAX_VLF_CRITICAL_THRESHOLD.ToString(), Status = DBADashStatusEnum.Critical },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan, Value1 = MAX_VLF_WARNING_THRESHOLD.ToString(), Status = DBADashStatusEnum.Warning },
                                            new() { ConditionType = CellHighlightingRule.ConditionTypes.All, Status = DBADashStatusEnum.OK },
                                        }
                                    }
                                }
                            },
                            { "is_read_committed_snapshot_on", new ColumnMetadata { Alias = "RCSI", Description = "Read Committed Snapshot Isolation" } },
                            { "is_accelerated_database_recovery_on", new ColumnMetadata { Alias = "ADR", Description = "Accelerated Database Recovery enabled" } },
                            { "is_optimized_locking_on", new ColumnMetadata { Alias = "Optimized\nLocking", Description = "Optimized locking enabled (SQL 2025)" } },
                            { "is_encrypted", new ColumnMetadata { Alias = "TDE", Description = "Transparent data encryption enabled" } },
                            { "is_read_only", new ColumnMetadata { Alias = "Read\nOnly", Description = "Database is read only" } },
                            { "is_cdc_enabled", new ColumnMetadata { Alias = "CDC", Description = "Change data capture enabled" } },
                            { "is_in_standby", new ColumnMetadata { Alias = "Standby", Description = "Database is in standby mode" } },
                            { "LastGoodCheckDbTime", new ColumnMetadata
                                {
                                    Alias = "Last Good\nCheckDB",
                                    Description = "Last good CHECKDB time",
                                    Highlighting = new CellHighlightingRuleSet("LastGoodCheckDBStatus", evaluateConditionAgainstDataSource: true)
                                    {
                                        IsStatusColumn = true,
                                    }
                                }
                            },
                            { "LastGoodCheckDBStatus", new ColumnMetadata
                                {
                                    Visible = false,
                                    Highlighting = new CellHighlightingRuleSet("LastGoodCheckDBStatus")
                                    {
                                        IsStatusColumn = true,
                                    }
                                }
                            },
                            { "collation_name", new ColumnMetadata { Alias = "Collation", Description = "Database collation" } },
                            { "is_query_store_on", new ColumnMetadata { Alias = "Query\nStore", Description = "Query store enabled" } },
                            { "is_broker_enabled", new ColumnMetadata { Alias = "Broker\nEnabled", Description = "Service broker enabled" } },
                            { "log_reuse_wait_desc", new ColumnMetadata { Alias = "Log Reuse\nWait", Description = "Log reuse wait description" } },
                        }
                    }
                },
                {
                    1, new CustomReportResult
                    {
                        ResultName = "Options History",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Instance", new ColumnMetadata { Alias = "Instance", Description = "Instance name" } },
                            { "InstanceGroupName", new ColumnMetadata { Alias = "Instance\nGroup", Description = "Instance group name" } },
                            { "DB", new ColumnMetadata { Alias = "Database", Description = "Database name" } },
                            { "Setting", new ColumnMetadata { Alias = "Setting", Description = "Setting that was changed" } },
                            { "OldValue", new ColumnMetadata { Alias = "Old Value", Description = "Previous value of the setting" } },
                            { "NewValue", new ColumnMetadata { Alias = "New Value", Description = "New value of the setting" } },
                            { "ChangeDate", new ColumnMetadata { Alias = "Change Date", Description = "Date and time the change occurred" } },
                        }
                    }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@ExcludeStateChanges",
                    Name = "Exclude State Changes",
                    PickerItems = new Dictionary<object, string>
                    {
                        { true, "Yes" },
                        { false, "No" },
                    },
                    DefaultValue = true,
                    MenuBar = true,
                    DataType = typeof(bool)
                },
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceIDs",
                        ParamType = "IDS",
                    },
                    new()
                    {
                        ParamName = "@DatabaseID",
                        ParamType = "INT",
                    },
                    new()
                    {
                        ParamName = "@InstanceGroupName",
                        ParamType = "NVARCHAR",
                    },
                    new()
                    {
                        ParamName = "@ExcludeStateChanges",
                        ParamType = "BIT",
                    },
                }
            },
        };
    }
}
