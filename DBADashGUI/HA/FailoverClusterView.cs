using DBADash;
using DBADashGUI.CustomReports;
using System.Collections.Generic;

namespace DBADashGUI.HA
{
    /// <summary>
    /// Failover cluster instances (FCI) - the node each is running on, whether the other nodes are up, failovers and restarts, and the
    /// shared disks.  The tab is only shown where there are any (see <see cref="DBADashContext.HasFailoverCluster"/>).
    /// </summary>
    internal class FailoverClusterView : CustomReportView
    {
        public FailoverClusterView()
        {
            Report = ReportInstance;
            PreventReportOverwrite = true;
        }

        /// <summary>The history reports open in this tab, so go back to the main report when something else is selected in the tree</summary>
        protected override void OnContextChanged(bool isDrillDown)
        {
            if (isDrillDown) return;
            Report = ReportInstance;
            DrillDownGridFilters = null;
        }

        private static ColumnMetadata Hidden() => new() { Visible = false };

        private static CellHighlightingRuleSet Status(string statusColumn) => new(statusColumn) { IsStatusColumn = true };

        /// <summary>Opens the instance's whole history, whatever period the report is showing</summary>
        private static SystemDrillDownLinkColumnInfo HistoryLink(string changeType) => new()
        {
            ReportFactory = () => HistoryReport,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ParameterValues = new Dictionary<string, object> { ["@ChangeType"] = changeType },
            ColumnToParameterMap = new Dictionary<string, string> { ["@InstanceIDs"] = "InstanceID" }
        };

        /// <summary>Every recorded failover and restart of an instance</summary>
        private static SystemReport HistoryReport => new()
        {
            ReportName = "Failover History",
            Description = "Failovers and restarts of a failover cluster instance since it was first collected.",
            SchemaName = "dbo",
            ProcedureName = "FailoverClusterHistory_Get",
            QualifiedProcedureName = "dbo.FailoverClusterHistory_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.FailoverCluster.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Failover History",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["ChangeType"] = new() { Alias = "Type", Description = "Failover: SQL Server started on a different node.  Restart: it started again on the same node.", Highlighting = Status("ChangeStatus") },
                        ["ChangeStatus"] = Hidden(),
                        ["PreviousNode"] = new() { Alias = "From Node" },
                        ["NewNode"] = new() { Alias = "To Node" },
                        ["ChangedAfter"] = new() { Alias = "Last Seen Before", Description = "The last collection before the change" },
                        ["sqlserver_start_time_utc"] = new() { Alias = "SQL Start Time", Description = "When SQL Server started after the change" },
                        ["ChangedBefore"] = new() { Alias = "First Seen After", Description = "The first collection after the change" },
                        ["MaxDowntimeSeconds"] = new() { Alias = "Max Downtime (sec)", FormatString = "N0", Description = "From the last collection before the change to SQL Server starting, so the actual downtime is less than this.  Databases also need to recover before they can be used.\nIt's overstated if the DBA Dash service wasn't collecting at the time." },
                        ["UptimeSeconds"] = new() { Alias = "Uptime (sec)", FormatString = "N0", Visible = false },
                        ["Uptime"] = new() { Description = "How long SQL Server ran on the node after the change: until it was last seen before the next failover or restart, or to the latest collection if it's still running" },
                        ["IsCurrent"] = new() { Alias = "Current", Description = "SQL Server has been running since this failover or restart" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@ChangeType", ParamType = "VARCHAR" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@ChangeType",
                    Name = "Type",
                    PickerItems = new Dictionary<object, string>
                    {
                        ["All"] = "Failovers & Restarts",
                        ["Failover"] = "Failovers",
                        ["Restart"] = "Restarts"
                    },
                    DefaultValue = "All",
                    MenuBar = true,
                    DataType = typeof(string)
                }
            }
        };

        /// <summary>Every status change of a node, opened from its Status Changed date</summary>
        private static SystemReport NodeHistoryReport => new()
        {
            ReportName = "Failover Cluster Node History",
            Description = "Status changes of a failover cluster node, and when it was added to or removed from the cluster.",
            SchemaName = "dbo",
            ProcedureName = "FailoverClusterNodeHistory_Get",
            QualifiedProcedureName = "dbo.FailoverClusterNodeHistory_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.FailoverCluster.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Node History",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["NodeName"] = new() { Alias = "Node" },
                        ["ChangeType"] = new() { Alias = "Change", Description = "Status: the status changed.  Added or Removed: the node was added to or removed from the instance." },
                        ["PreviousStatusDescription"] = new() { Alias = "From", Highlighting = Status("PreviousNodeStatus") },
                        ["PreviousNodeStatus"] = Hidden(),
                        ["NewStatusDescription"] = new() { Alias = "To", Highlighting = Status("NewNodeStatus") },
                        ["NewNodeStatus"] = Hidden(),
                        ["ChangedBefore"] = new() { Alias = "Changed", Description = "The first collection after the change" },
                        ["ChangedAfter"] = new() { Alias = "Last Seen Before", Description = "The last collection before the change, so it happened between this and the Changed date" },
                        ["DurationSeconds"] = new() { Alias = "Duration (sec)", FormatString = "N0", Visible = false },
                        ["Duration"] = new() { Description = "How long the node had the new status: to its next change, or to the latest collection if it still has it" },
                        ["IsCurrent"] = new() { Alias = "Current", Description = "The node still has this status" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@NodeName", ParamType = "NVARCHAR" }
                }
            }
        };

        public static SystemReport ReportInstance => new()
        {
            ViewType = typeof(FailoverClusterView),
            ReportName = "Failover Cluster",
            Description = "Failover cluster instances: the current node, node status, failover history and shared disks.",
            SchemaName = "dbo",
            ProcedureName = "FailoverClusterReport_Get",
            QualifiedProcedureName = "dbo.FailoverClusterReport_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.FailoverCluster.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Instances",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["OwnerNode"] = new() { Alias = "Current Node", Description = "The node SQL Server is running on" },
                        ["Status"] = Hidden(),
                        ["StatusDescription"] = new()
                        {
                            Alias = "Status",
                            Description = "Whether the instance could fail over now.\nCritical: no other node is up, and at least one is down.\nWarning: a node is down, paused or joining, or the cluster only has one node.",
                            Highlighting = Status("Status")
                        },
                        ["NodeCount"] = new() { Alias = "Nodes", FormatString = "N0" },
                        ["AvailableNodeCount"] = new() { Alias = "Nodes Available", FormatString = "N0", Description = "Other nodes that are up, which the instance could fail over to", Highlighting = Status("Status") },
                        ["sqlserver_start_time_utc"] = new() { Alias = "SQL Start Time" },
                        ["LastFailover"] = new() { Alias = "Last Failover", NullValue = "None", Description = "When SQL Server started after the last failover.  None if there hasn't been one since the instance was first collected.  Click for all failovers.", Link = HistoryLink("Failover") },
                        ["LastFailoverFrom"] = new() { Alias = "Last Failover From", Description = "The node the instance was running on before the last failover" },
                        ["FailoverCount"] = new() { Alias = "Failovers", FormatString = "N0", Description = "Failovers in the history period selected.  Click for all failovers.", Link = HistoryLink("Failover") },
                        ["RestartCount"] = new() { Alias = "Restarts", FormatString = "N0", Description = "Restarts on the same node in the history period selected.  Click for all restarts.", Link = HistoryLink("Restart") },
                        ["FailureConditionLevel"] = new()
                        {
                            Alias = "Failure Condition Level",
                            Description = "What makes the cluster restart or fail over the instance.  Each level includes those below it.  Highlighted if it isn't the default.\n0: Never\n1: SQL Server service is down\n2: SQL Server isn't responding (health check timeout)\n3: Critical SQL Server errors (default)\n4: Moderate SQL Server errors\n5: Any qualified failure condition",
                            Highlighting = Status("FailureConditionLevelStatus")
                        },
                        ["FailureConditionLevelStatus"] = Hidden(),
                        ["HealthCheckTimeout"] = new()
                        {
                            Alias = "Health Check Timeout (ms)",
                            FormatString = "N0",
                            Description = "How long the cluster waits for SQL Server to report its health before treating it as not responding.  Default is 60,000.  Highlighted if it isn't the default.",
                            Highlighting = Status("HealthCheckTimeoutStatus")
                        },
                        ["HealthCheckTimeoutStatus"] = Hidden(),
                        ["VerboseLogging"] = new() { Alias = "Verbose Logging", Visible = false },
                        ["SqlDumperDumpFlags"] = new() { Alias = "SQLDumper Flags", Visible = false },
                        ["SqlDumperDumpPath"] = new() { Alias = "SQLDumper Path", Visible = false },
                        ["SqlDumperDumpTimeOut"] = new() { Alias = "SQLDumper Timeout (ms)", Visible = false },
                        ["SnapshotDate"] = new() { Alias = "Snapshot Date", Highlighting = Status("SnapshotStatus") },
                        ["SnapshotStatus"] = Hidden(),
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder(),
                [1] = new CustomReportResult
                {
                    ResultName = "Nodes",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["NodeName"] = new() { Alias = "Node" },
                        ["IsOwner"] = new() { Alias = "Current Node", Description = "The instance is running on this node" },
                        ["status_description"] = new() { Alias = "Status", Description = "State of the node in the Windows cluster.  A paused node is in the cluster, but the instance can't fail over to it.", Highlighting = Status("NodeStatus") },
                        ["NodeStatus"] = Hidden(),
                        ["StatusChangedDate"] = new()
                        {
                            Alias = "Status Changed",
                            NullValue = "No change",
                            Description = "When the node was first seen with this status, accurate to the collection schedule.  Click for the node's full history.",
                            Link = new SystemDrillDownLinkColumnInfo
                            {
                                ReportFactory = () => NodeHistoryReport,
                                DrillDownMode = DrillDownMode.ExistingWindow,
                                ColumnToParameterMap = new Dictionary<string, string>
                                {
                                    ["@InstanceIDs"] = "InstanceID",
                                    ["@NodeName"] = "NodeName"
                                }
                            }
                        },
                        ["SnapshotDate"] = new() { Alias = "Snapshot Date" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder(),
                [2] = new CustomReportResult
                {
                    ResultName = "Failovers & Restarts",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["ChangeType"] = new() { Alias = "Type", Description = "Failover: SQL Server started on a different node.  Restart: it started again on the same node.", Highlighting = Status("ChangeStatus") },
                        ["ChangeStatus"] = Hidden(),
                        ["PreviousNode"] = new() { Alias = "From Node" },
                        ["NewNode"] = new() { Alias = "To Node" },
                        ["ChangedAfter"] = new() { Alias = "Last Seen Before", Description = "The last collection before the change" },
                        ["sqlserver_start_time_utc"] = new() { Alias = "SQL Start Time", Description = "When SQL Server started after the change" },
                        ["ChangedBefore"] = new() { Alias = "First Seen After", Description = "The first collection after the change" },
                        ["MaxDowntimeSeconds"] = new() { Alias = "Max Downtime (sec)", FormatString = "N0", Description = "From the last collection before the change to SQL Server starting, so the actual downtime is less than this.  Databases also need to recover before they can be used.\nIt's overstated if the DBA Dash service wasn't collecting at the time." },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder(),
                [3] = new CustomReportResult
                {
                    ResultName = "Shared Disks",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["path_name"] = new() { Alias = "Path" },
                        ["cluster_owner_node"] = new() { Alias = "Owner Node", Description = "Node that owns the disk.  Blank before SQL Server 2014.  For a cluster shared volume this is the coordinator node, which can be different to the node the instance is running on." },
                        ["is_cluster_shared_volume"] = new() { Alias = "Cluster Shared Volume" },
                        ["Label"] = new() { Alias = "Label", Description = "Volume label.  Label, size and free space are from the Drives collection.  Blank if it doesn't have the volume: without WMI, only volumes with database files are collected." },
                        ["TotalGB"] = new() { Alias = "Size (GB)", FormatString = "N1" },
                        ["FreeGB"] = new() { Alias = "Free (GB)", FormatString = "N1" },
                        ["PctFreeSpace"] = new() { Alias = "Free %", FormatString = "P1", Description = "Highlighted using the drive space thresholds, as on the Drives tab", Highlighting = Status("DriveStatus") },
                        ["DriveStatus"] = Hidden(),
                        ["DriveSnapshotDate"] = new() { Alias = "Drive Snapshot Date", Description = "When the size and free space were collected", Highlighting = Status("DriveSnapshotStatus") },
                        ["DriveSnapshotStatus"] = Hidden(),
                        ["SnapshotDate"] = new() { Alias = "Snapshot Date" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@HistoryDays", ParamType = "INT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@HistoryDays",
                    Name = "History",
                    PickerItems = new Dictionary<object, string>
                    {
                        [7] = "7 Days",
                        [30] = "30 Days",
                        [90] = "90 Days",
                        [365] = "1 Year",
                        [36500] = "All"
                    },
                    DefaultValue = 90,
                    MenuBar = true,
                    DataType = typeof(int)
                }
            }
        };
    }
}
