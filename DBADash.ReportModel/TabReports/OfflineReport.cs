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
    public static class OfflineReport
    {
        public const int OutagesResultSet = 1;

        public static SystemReport Instance => new()
        {
            ReportName = "Offline Instances",
            SchemaName = "dbo",
            ProcedureName = "OfflineInstancesReport_Get",
            QualifiedProcedureName = "dbo.OfflineInstancesReport_Get",
            CanEditReport = false,
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceIDs",
                        ParamType = "IDS"
                    },
                    new() { ParamName = "@FromDate", ParamType = "DATETIME2" },
                    new() { ParamName = "@ToDate", ParamType = "DATETIME2" },
                },
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        ResultName = "Offline Now",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "InstanceID", new ColumnMetadata {
                                Alias = "Instance ID",
                                Visible = false
                            }},
                            { "InstanceDisplayName", new ColumnMetadata {
                                Alias = "Instance"
                            }},
                            { "FirstFail", new ColumnMetadata {
                                Alias = "First Fail"
                            }},
                            { "LastFail", new ColumnMetadata {
                                Alias = "Last Fail"
                            }},
                            { "TimeSinceLastFail", new ColumnMetadata {
                                Alias = "Time Since Last Fail"
                            }},
                            { "LastCollection", new ColumnMetadata {
                                Alias = "Last Collection"
                            }},
                            { "Duration", new ColumnMetadata {
                                Alias = "Duration"
                            }},
                            { "TimeSinceLastCollection", new ColumnMetadata {
                                Alias = "Time Since Last Collection"
                            }},
                            { "FailCount", new ColumnMetadata {
                                Alias = "Fail Count"
                            }},
                            { "FirstMessage", new ColumnMetadata {
                                Alias = "First Message"
                            }},
                            { "LastMessage", new ColumnMetadata {
                                Alias = "Last Message"
                            }}
                        }
                    }
                },
                {
                    OutagesResultSet, new CustomReportResult
                    {
                        ResultName = "Outages and Failovers",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            ["InstanceDisplayName"] = new() { Alias = "Instance" },
                            ["EventTime"] = new() { Alias = "Time", Description = "The first connection that failed, or when SQL Server started after a failover if DBA Dash didn't detect an outage" },
                            ["OutageStatus"] = new() { Alias = "Outage", Description = "Detected: DBA Dash couldn't connect.\nNot detected: a failover cluster instance failed over or restarted, but every connection from DBA Dash worked.  Applications could still have been affected: their connections are closed, and they can't connect until it's started on the new node.\nPart of an outage: another failover or restart during an outage that has a row of its own." },
                            ["FirstFail"] = new() { Alias = "First Fail", Description = "The first connection that failed", Visible = false },
                            ["LastFail"] = new() { Alias = "Last Fail", Description = "The last connection that failed" },
                            ["ClosedDate"] = new() { Alias = "Online By", Description = "When DBA Dash reported that it could connect again, or that it had started tracking the outage again.  Blank if it's still offline." },
                            ["Duration"] = new() { Description = "From the first connection that failed to the last" },
                            ["Result"] = new() { Alias = "Result", Description = ResultDescription, Highlighting = new CellHighlightingRuleSet("ResultStatus") { IsStatusColumn = true } },
                            ["Failover"] = new() { Alias = "Failover", Description = "For a failover cluster instance: the node it moved from and to, or the node it restarted on" },
                            ["Reason"] = new() { Alias = "Reason", Description = "If SQL Server restarted, click for the events logged around the restart", Link = RestartEventsLink },
                            ["Message"] = new() { Alias = "Message", Description = "The first and last errors from connecting" },
                            ["FailCount"] = new() { Alias = "Fail Count" },
                            ["StartTimeUtc"] = new() { Alias = "SQL Server Started", Description = "When SQL Server started, if it restarted" },
                            ["ChangedAfter"] = new() { Visible = false },
                            ["ChangedBefore"] = new() { Visible = false },
                            ["ResultStatus"] = new() { Visible = false },
                            ["InstanceID"] = new() { Visible = false }
                        }
                    }.SetDisplayIndexBasedOnColumnOrder()
                }
            },
        };

        public const string ResultDescription = "Whether SQL Server restarted while it was offline.\nThe cause of the restart: see below.  Restarted: the cause isn't known.\nFailover: it moved to another node of the cluster, but the cause isn't known.\nAfter a restart: SQL Server had started in the 5 minutes before, so it could have still been starting up.\nDidn't restart: SQL Server was running before and after, so it's something else, such as the network, a login or a timeout.  See the message.\nContinued: it was still offline when the DBA Dash service started tracking it again.\nUnknown: see the reason.\n\n" + RestartHistoryReport.CauseDescription;

        /// <summary>Opens the events collected for the restart.  In a new window, to keep the timeline</summary>
        public static SystemDrillDownLinkColumnInfo RestartEventsLink => new()
        {
            ReportFactory = () => RestartHistoryReport.EventsReport,
            RequiredColumns = new[] { "ChangedAfter", "ChangedBefore" },
            RequiredColumnsMessage = "There aren't any events to show, as a restart wasn't recorded for this outage.",
            ColumnToParameterMap = new Dictionary<string, string>
            {
                ["@InstanceIDs"] = "InstanceID",
                ["@ChangedAfter"] = "ChangedAfter",
                ["@ChangedBefore"] = "ChangedBefore"
            }
        };
    }
}
