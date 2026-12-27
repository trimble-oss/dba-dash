using DBADash;
using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>Restarts of SQL Server and what caused them - see dbo.RestartReason</summary>
    internal static class RestartHistoryReport
    {
        private static ColumnMetadata Hidden() => new() { Visible = false };

        private static CellHighlightingRuleSet Status(string statusColumn) => new(statusColumn) { IsStatusColumn = true };

        internal const string CauseDescription = "Why SQL Server stopped, from the Windows event logs of the server.\nWindows Update: the server was restarted to install updates, which the reason lists.\nServer shutdown: the server was shut down or restarted.  The reason says who by, if that was logged.\nServer crash: the server stopped without shutting down, from a crash, loss of power or a reset.\nSQL Server crash: the SQL Server service terminated unexpectedly - it crashed or was killed.\nSHUTDOWN command: someone ran the T-SQL SHUTDOWN command.  The reason has the login.\nSQL Server patched: an update was installed while the service was stopped, or the version was different after it.  An update for another instance on the server can't be told apart until the version is next collected, which is hourly by default.\nService stopped: the service was stopped or restarted.  Windows doesn't log who by.\nNot logged: there's nothing in the event logs to say why.\nBlank if the event logs haven't been read.  They're read a couple of minutes after SQL Server starts, from Windows servers where the connection allows WMI.\nA failover cluster instance has the causes described on the Failover Cluster tab.";

        public static SystemReport Instance => new()
        {
            ReportName = "Restart History",
            Description = "Restarts of SQL Server since DBA Dash started recording them, and why.",
            SchemaName = "dbo",
            ProcedureName = "InstanceRestarts_Get",
            QualifiedProcedureName = "dbo.InstanceRestarts_Get",
            CanEditReport = false,
            TriggerCollectionTypes = new List<string>
            {
                CollectionType.OSInfo.ToString(),
                CollectionType.RestartEvents.ToString()
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Restart History",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["StartTimeUtc"] = new() { Alias = "Started", Description = "When SQL Server started after the restart" },
                        ["Cause"] = new() { Alias = "Cause", Description = CauseDescription, Highlighting = Status("CauseStatus") },
                        ["CauseStatus"] = Hidden(),
                        ["Reason"] = new() { Alias = "Reason", Description = "What the cause is based on.  Click for the events logged around the restart.", Link = EventsLink },
                        ["ChangedAfter"] = new() { Alias = "Last Seen Before", Description = "The last collection before the restart" },
                        ["ChangedBefore"] = new() { Alias = "First Seen After", Description = "The first collection after the restart" },
                        ["MaxDowntimeSeconds"] = new() { Alias = "Max Downtime (sec)", FormatString = "N0", Description = "From the last collection before the restart to SQL Server starting, so the actual downtime is less than this.  Databases also need to recover before they can be used.\nIt's overstated if the DBA Dash service wasn't collecting at the time." },
                        ["UptimeSeconds"] = new() { Alias = "Uptime (sec)", FormatString = "N0", Visible = false },
                        ["Uptime"] = new() { Description = "How long SQL Server ran after the restart: until it was last seen before the next one, or to the latest collection if it's still running" },
                        ["IsCurrent"] = new() { Alias = "Current", Description = "SQL Server has been running since this restart" },
                        ["PreviousStartTimeUtc"] = new() { Alias = "Previous Start", Description = "When SQL Server had started before the restart" },
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@Days", ParamType = "INT" }
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@Days",
                    Name = "Period",
                    PickerItems = new Dictionary<object, string>
                    {
                        [7] = "7 Days",
                        [30] = "30 Days",
                        [90] = "90 Days",
                        [365] = "1 Year",
                        [0] = "All"
                    },
                    DefaultValue = 30,
                    MenuBar = true,
                    DataType = typeof(int)
                }
            }
        };

        /// <summary>Opens the events collected for the restart on the row</summary>
        private static SystemDrillDownLinkColumnInfo EventsLink => new()
        {
            ReportFactory = () => EventsReport,
            DrillDownMode = DrillDownMode.ExistingWindow,
            ColumnToParameterMap = new Dictionary<string, string>
            {
                ["@InstanceIDs"] = "InstanceID",
                ["@ChangedAfter"] = "ChangedAfter",
                ["@ChangedBefore"] = "ChangedBefore"
            }
        };

        internal static SystemReport EventsReport => new()
        {
            ReportName = "Restart Events",
            Description = "Events from the Windows event logs around a restart.",
            SchemaName = "dbo",
            ProcedureName = "RestartEvents_Get",
            QualifiedProcedureName = "dbo.RestartEvents_Get",
            CanEditReport = false,
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                [0] = new CustomReportResult
                {
                    ResultName = "Events",
                    Columns = new Dictionary<string, ColumnMetadata>
                    {
                        ["InstanceDisplayName"] = new() { Alias = "Instance" },
                        ["EventTime"] = new() { Alias = "Time", FormatString = "yyyy-MM-dd HH:mm:ss.fff" },
                        ["EventName"] = new() { Alias = "Log", Description = "The Windows event log.  Logs read: when SQL Server started, once the event logs had been read for it.  Logs not read: they couldn't be read for a day, with the error.\nFor a failover cluster instance, the node that logged it is in brackets." },
                        ["Component"] = new() { Alias = "Source", Description = "Source of the event.  Windows Update: a restart to install updates." },
                        ["EventID"] = new() { Alias = "Event ID", Description = "Windows event ID" },
                        ["State"] = new() { Alias = "Level" },
                        ["Message"] = new() { Alias = "Message", Highlighting = Status("EventStatus") },
                        ["EventStatus"] = Hidden(),
                        ["InstanceID"] = Hidden()
                    }
                }.SetDisplayIndexBasedOnColumnOrder()
            },
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@ChangedAfter", ParamType = "DATETIME2" },
                    new() { ParamName = "@ChangedBefore", ParamType = "DATETIME2" }
                }
            }
        };
    }
}
