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
    public static class AvailabilityGroupsReport
    {
        public static SystemReport AGSummaryReport => new()
        {
            SchemaName = "dbo",
            ProcedureName = "AvailabilityGroupSummary_Get",
            QualifiedProcedureName = "dbo.AvailabilityGroupSummary_Get",
            ReportName = "Availability Group Summary",
            // The only user parameters are the events date range, which the toolbar date picker sets
            HideParametersButton = true,
            TriggerCollectionTypes = new List<string>() { CollectionType.AvailabilityGroups.ToString(), CollectionType.AvailabilityReplicas.ToString(), CollectionType.DatabasesHADR.ToString(), CollectionType.AGHealthEvents.ToString() },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceIDs",
                        ParamType = "IDS"
                    },
                    EventsFromDateParam,
                    EventsToDateParam
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0,
                    new CustomReportResult
                    {
                        ResultName = "Availability Group Summary",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "InstanceID", new ColumnMetadata { Visible = false } },
                            { "Instance", new ColumnMetadata {
                                Link = new DrillDownLinkColumnInfo()
                            }},
                            { "Primary Replicas", new ColumnMetadata {
                                Alias = "Primary\nReplicas"
                            }},
                            { "Secondary Replicas", new ColumnMetadata {
                                Alias = "Secondary\nReplicas"
                            }},
                            { "Readable Secondaries", new ColumnMetadata {
                                Alias = "Readable\nSecondaries"
                            }},
                            { "Async Commit", new ColumnMetadata {
                                Alias = "Async\nCommit"
                            }},
                            { "Sync Commit", new ColumnMetadata {
                                Alias = "Sync\nCommit"
                            }},
                            { "Not Synchronizing", new ColumnMetadata {
                                Alias = "Not\nSynchronizing",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "1",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Not Synchronizing"
                                }
                            }},
                            { "Synchronizing", new ColumnMetadata() },
                            { "Synchronized", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    IsStatusColumn = true,
                                    TargetColumn = "Synchronized Status"
                                }
                            }},
                            { "Reverting", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "0",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Reverting"
                                }
                            }},
                            { "Initializing", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "0",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Initializing"
                                }
                            }},
                            { "Remote Not Synchronizing", new ColumnMetadata {
                                Alias = "Remote\nNot\nSynchronizing",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "0",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Remote Not Synchronizing"
                                }
                            }},
                            { "Remote Synchronizing", new ColumnMetadata {
                                Alias = "Remote\nSynchronizing"
                            }},
                            { "Remote Synchronized", new ColumnMetadata {
                                Alias = "Remote\nSynchronized"
                            }},
                            { "Remote Reverting", new ColumnMetadata {
                                Alias = "Remote\nReverting",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "0",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Remote Reverting"
                                }
                            }},
                            { "Remote Initializing", new ColumnMetadata {
                                Alias = "Remote\nInitializing",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            Value1 = "0",
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThan
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "0"
                                        }
                                    },
                                    TargetColumn = "Remote Initializing"
                                }
                            }},
                            { "Sync Health", new ColumnMetadata {
                                Alias = "Sync\nHealth",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Warning,
                                            Value1 = "PARTIALLY_HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            ConditionType = CellHighlightingRule.ConditionTypes.All
                                        }
                                    },
                                    TargetColumn = "Sync Health"
                                }
                            }},
                            { "Snapshot Date", new ColumnMetadata {
                                Alias = "Snapshot\nDate",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    IsStatusColumn = true,
                                    TargetColumn = "Snapshot Status"
                                }
                            }},
                            { "Snapshot Status", new ColumnMetadata {
                                Visible = false,
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    IsStatusColumn = true,
                                    TargetColumn = "Snapshot Status"
                                }
                            }},
                            { "Snapshot Age", new ColumnMetadata {
                                Alias = "Snapshot\nAge",
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    IsStatusColumn = true,
                                    TargetColumn = "Snapshot Status"
                                }
                            }},
                            { "Synchronized Status", new ColumnMetadata {
                                Alias = "Synchronized\nStatus",
                                Visible = false,
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    IsStatusColumn = true,
                                    TargetColumn = "Synchronized Status"
                                }
                            }},
                            { "Max Secondary Lag (sec)", new ColumnMetadata {
                                Alias = "Max\nSecondary\nLag\n(sec)",
                                Visible = false
                            }},
                            { "Max Estimated Data Loss (sec)", new ColumnMetadata {
                                Alias = "Max\nEstimated\nData\nLoss\n(sec)",
                                Visible = false
                            }},
                            { "Max Estimated Recovery Time (sec)", new ColumnMetadata {
                                Alias = "Max\nEstimated\nRecovery\nTime (sec)",
                                Visible = false
                            }},
                            { "Max Secondary Lag", new ColumnMetadata {
                                Alias = "Max\nSecondary\nLag"
                            }},
                            { "Max Estimated Data Loss", new ColumnMetadata {
                                Alias = "Max\nEstimated\nData\nLoss"
                            }},
                            { "Max Estimated Recovery Time", new ColumnMetadata {
                                Alias = "Max\nEstimated\nRecovery\nTime"
                            }},
                            { "Total Redo Queue Size (KB)", new ColumnMetadata {
                                Alias = "Total\nRedo\nQueue\nSize\n(KB)",
                                Visible = false
                            }},
                            { "Avg Redo Queue Size (KB)", new ColumnMetadata {
                                Alias = "Avg\nRedo\nQueue\nSize\n(KB)"
                            }},
                            { "Total Log Send Queue Size (KB)", new ColumnMetadata {
                                Alias = "Total\nLog\nSend\nQueue\nSize\n(KB)",
                                Visible = false
                            }},
                            { "Avg Log Send Queue Size (KB)", new ColumnMetadata {
                                Alias = "Avg\nLog\nSend\nQueue\nSize\n(KB)"
                            }}
                        }
                    }
                },
                { 1, RoleChangesResult() }
            }
        };

        public static SystemReport AGDetailReport => new()
        {
            SchemaName = "dbo",
            ProcedureName = "AvailabilityGroup_Get",
            QualifiedProcedureName = "dbo.AvailabilityGroup_Get",
            ReportName = "Availability Group Detail",
            // The only user parameters are the events date range, which the toolbar date picker sets
            HideParametersButton = true,
            TriggerCollectionTypes = new List<string>() { CollectionType.AvailabilityGroups.ToString(), CollectionType.AvailabilityReplicas.ToString(), CollectionType.DatabasesHADR.ToString(), CollectionType.AGHealthEvents.ToString() },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceID",
                        ParamType = "INT"
                    },
                    EventsFromDateParam,
                    EventsToDateParam
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0,
                    new CustomReportResult
                    {
                        ResultName = "Availability Group Detail",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "Database", new ColumnMetadata() },
                            { "Availability Group", new ColumnMetadata() },
                            { "Replica Server", new ColumnMetadata() },
                            { "Sync State", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Warning,
                                            Value1 = "PARTIALLY_HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            ConditionType = CellHighlightingRule.ConditionTypes.All
                                        }
                                    },
                                    TargetColumn = "Sync Health"
                                }
                            }},
                            { "Sync Health", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            Status = DBADashStatusEnum.OK,
                                            Value1 = "HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Warning,
                                            Value1 = "PARTIALLY_HEALTHY"
                                        },
                                        new()
                                        {
                                            Status = DBADashStatusEnum.Critical,
                                            ConditionType = CellHighlightingRule.ConditionTypes.All
                                        }
                                    },
                                    TargetColumn = "Sync Health"
                                }
                            }},
                            { "Suspend Reason", new ColumnMetadata() },
                            { "Database State", new ColumnMetadata() },
                            { "Is Local", new ColumnMetadata() },
                            { "Availability Mode", new ColumnMetadata() },
                            { "Failover Mode", new ColumnMetadata() },
                            { "Is Primary", new ColumnMetadata() },
                            { "Primary Connections", new ColumnMetadata() },
                            { "Secondary Connections", new ColumnMetadata() },
                            { "Snapshot Status", new ColumnMetadata {
                                Visible = false,
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    TargetColumn = "Snapshot Status",
                                    IsStatusColumn = true
                                }
                            }},
                            { "Snapshot Age", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    TargetColumn = "Snapshot Status",
                                    IsStatusColumn = true
                                }
                            }},
                            { "Estimated Data Loss (sec)", new ColumnMetadata {
                                Visible = false,
                                FormatString = "N0"
                            }},
                            { "Estimated Recovery Time (sec)", new ColumnMetadata {
                                Visible = false
                            }},
                            { "Secondary Lag (sec)", new ColumnMetadata {
                                Visible = false,
                                FormatString = "N0"
                            }},
                            { "Estimated Data Loss", new ColumnMetadata {
                                FormatString = "N0"
                            }},
                            { "Estimated Recovery Time", new ColumnMetadata {
                                FormatString = "N0"
                            }},
                            { "Secondary Lag", new ColumnMetadata {
                                FormatString = "N0"
                            }},
                            { "Log Send Queue Size (KB)", new ColumnMetadata {
                                FormatString = "N0"
                            }},
                            { "Log Send Rate (KB/s)", new ColumnMetadata {
                                Visible = false,
                                FormatString = "N0"
                            }},
                            { "Log Redo Queue Size (KB)", new ColumnMetadata {
                                FormatString = "N0"
                            }},
                            { "Log Redo Rate (KB/s)", new ColumnMetadata {
                                Visible = false,
                                FormatString = "N0"
                            }},
                            { "Last Sent Time", new ColumnMetadata {
                                Visible = false,
                                FormatString = "G"
                            }},
                            { "Last Received Time", new ColumnMetadata {
                                Visible = false,
                                FormatString = "G"
                            }},
                            { "Last Hardened Time", new ColumnMetadata {
                                Visible = false,
                                FormatString = "G"
                            }},
                            { "Last Redone Time", new ColumnMetadata {
                                Visible = false,
                                FormatString = "G"
                            }},
                            { "Last Commit Time", new ColumnMetadata {
                                Visible = false,
                                FormatString = "G"
                            }},
                            { "Snapshot Date", new ColumnMetadata {
                                Highlighting = new CellHighlightingRuleSet
                                {
                                    TargetColumn = "Snapshot Status",
                                    IsStatusColumn = true
                                }
                            }}
                        }
                    }
                },
                { 1, RoleChangesResult() },
                { 2, HealthEventsResult() }
            }
        };

        /// <summary>
        /// Role changes captured from AlwaysOn_health (exact times) or detected by comparing AvailabilityReplicas snapshots.  The change
        /// happened somewhere between Changed After and Changed Before.
        /// </summary>
        public static CustomReportResult RoleChangesResult() => new()
        {
            ResultName = "Role Changes",
            Columns = new Dictionary<string, ColumnMetadata>
            {
                { "InstanceID", new ColumnMetadata { Visible = false } },
                { "Instance", new ColumnMetadata {
                    Link = new DrillDownLinkColumnInfo()
                }},
                { "Availability Group", new ColumnMetadata() },
                { "Replica Server", new ColumnMetadata() },
                { "Change", new ColumnMetadata {
                    Highlighting = new CellHighlightingRuleSet
                    {
                        Rules = new List<CellHighlightingRule>
                        {
                            new()
                            {
                                Status = DBADashStatusEnum.Warning,
                                Value1 = "Became Primary"
                            },
                            new()
                            {
                                Status = DBADashStatusEnum.Information,
                                ConditionType = CellHighlightingRule.ConditionTypes.All
                            }
                        },
                        TargetColumn = "Change"
                    }
                }},
                { "Previous Role", new ColumnMetadata() },
                { "New Role", new ColumnMetadata() },
                { "Changed After", new ColumnMetadata {
                    FormatString = "G",
                    Description = "XE: when the replica left its previous role.  Snapshot: the snapshot before the role change was detected"
                }},
                { "Changed Before", new ColumnMetadata {
                    FormatString = "G",
                    Description = "XE: when the replica reached its new role.  Snapshot: the snapshot where the role change was detected"
                }},
                { "Duration", new ColumnMetadata {
                    Description = "XE: how long the role change took.  Snapshot: time between snapshots - the role change happened within this window"
                }},
                { "Failover Type", new ColumnMetadata {
                    Description = "Manual, Forced or Automatic - from the AlwaysOn_health events around the role change"
                }},
                { "Reason", new ColumnMetadata {
                    Description = "From the AlwaysOn_health events around the role change: the failover statement, a health check error, a replica stopping, the HADR manager going offline, lease expiry or an HADR error"
                }},
                { "Source", new ColumnMetadata {
                    Description = "XE: captured from the AlwaysOn_health extended events session.  Snapshot: detected by comparing AvailabilityReplicas snapshots"
                }}
            }
        };

        /// <summary>AlwaysOn_health events collected from the instance.</summary>
        public static CustomReportResult HealthEventsResult() => new()
        {
            ResultName = "AlwaysOn Health Events",
            Columns = new Dictionary<string, ColumnMetadata>
            {
                { "Event Time", new ColumnMetadata { FormatString = "yyyy-MM-dd HH:mm:ss.fff" } },
                { "Event", new ColumnMetadata() },
                { "Availability Group", new ColumnMetadata() },
                { "Replica", new ColumnMetadata() },
                { "Database", new ColumnMetadata() },
                { "Component", new ColumnMetadata {
                    Description = "sp_server_diagnostics component that reported an error"
                }},
                { "Previous State", new ColumnMetadata() },
                { "Current State", new ColumnMetadata() },
                { "DDL Action", new ColumnMetadata() },
                { "DDL Phase", new ColumnMetadata() },
                { "Error Number", new ColumnMetadata() },
                { "Details", new ColumnMetadata() }
            }
        };

        /// <summary>UTC date range for role changes and AlwaysOn_health events - set from <see cref="eventsDateRange"/>.</summary>
        public static Param EventsFromDateParam => new()
        {
            ParamName = "@EventsFromDate",
            ParamType = "DATETIME2"
        };

        public static Param EventsToDateParam => new()
        {
            ParamName = "@EventsToDate",
            ParamType = "DATETIME2"
        };
    }
}
