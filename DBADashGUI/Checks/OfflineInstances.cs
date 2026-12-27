using DBADashGUI.AgentJobs;
using DBADashGUI.CustomReports;
using DBADashGUI.Performance;
using Humanizer;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Windows.Forms;
using static DBADashGUI.AgentJobs.TimelineRow;

namespace DBADashGUI.Checks
{
    public partial class OfflineInstances : UserControl, IRefreshData, ISetContext
    {
        private DBADashContext CurrentContext;
        private string html;
        private const int OutagesResultSet = 1;

        public static SystemReport OfflineInstancesReport => new()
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

        private const string ResultDescription = "Whether SQL Server restarted while it was offline.\nThe cause of the restart: see below.  Restarted: the cause isn't known.\nFailover: it moved to another node of the cluster, but the cause isn't known.\nAfter a restart: SQL Server had started in the 5 minutes before, so it could have still been starting up.\nDidn't restart: SQL Server was running before and after, so it's something else, such as the network, a login or a timeout.  See the message.\nContinued: it was still offline when the DBA Dash service started tracking it again.\nUnknown: see the reason.\n\n" + RestartHistoryReport.CauseDescription;

        /// <summary>Opens the events collected for the restart.  In a new window, to keep the timeline</summary>
        private static SystemDrillDownLinkColumnInfo RestartEventsLink => new()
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

        public OfflineInstances()
        {
            InitializeComponent();
            customReportView1.PostGridRefresh += PostGridRefresh;
            customReportView1.Report = OfflineInstancesReport;
        }

        private async void PostGridRefresh(object sender, EventArgs e)
        {
            foreach (var grid in customReportView1.Grids)
            {
                grid.AutoResizeColumnsWithMaxColumnWidth();
            }

            await RefreshTimeline();
        }

        private async Task DrawTimeline()
        {
            await webView2Wrapper1.NavigateToLargeString(html);
        }

        private async Task RefreshTimeline()
        {
            var dt = customReportView1.GetResultSet(OutagesResultSet); // Dates have been converted to the app's time zone
            if (dt == null || dt.Rows.Count == 0)
            {
                html = JobTimeline.NoDataHTMLTemplate;
                html = JobTimeline.ReplaceColors(html.Replace("##SERVERNAME##", "Offline Instances"));
                await webView2Wrapper1.NavigateToLargeString(html);
                return;
            }
            StringBuilder sb = new();
            var appFrom = DateRange.FromUTC.ToAppTimeZone();
            var appTo = DateRange.ToUTC.ToAppTimeZone();
            var rowCount = dt.Rows.Cast<DataRow>().Select(row => row.Field<int>("InstanceID")).Distinct().Count();
            TimelineRow previousTlr = new();
            List<RunStatus> statuses = new();
            var lastInstance = "";
            var minStart = DateTime.MaxValue;
            var maxEnd = DateTime.MinValue;
            foreach (DataRow r in dt.Rows)
            {
                var outageStatus = r.Field<string>("OutageStatus");
                if (outageStatus == "Part of an outage") continue; // Within the bar of the outage
                var instanceName = HttpUtility.HtmlEncode(r.Field<string>("InstanceDisplayName")).Replace(@"\", @"\\");
                var result = r.Field<string>("Result");
                var reason = r.Field<string>("Reason");
                var failover = r.Field<string>("Failover");
                var resultHtml = EncodeForTooltip(result + (string.IsNullOrEmpty(reason) ? "" : ": " + reason)) + (string.IsNullOrEmpty(failover) ? "" : "<br>Failover: " + EncodeForTooltip(failover));
                if (r.IsNull("FirstFail")) // A failover without an outage: a thin bar, as how long it took isn't known
                {
                    var time = r.Field<DateTime>("EventTime");
                    if (time < minStart) minStart = time;
                    if (time > maxEnd) maxEnd = time;
                    lastInstance = instanceName;
                    sb.AppendFormat("[ '{0}', '{1}', '{2}', '{3}', new Date('{4}'), new Date('{4}') ],\n",
                        instanceName,
                        "",
                        DashColors.Warning.ToHexString(),
                        $"{instanceName} Outage not detected<br>Started:{time:g}<br>Result: {resultHtml}",
                        time.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
                    continue;
                }
                var firstFail = r.Field<DateTime>("FirstFail");
                var lastFail = r.Field<DateTime>("LastFail");
                var closed = r.IsNull("ClosedDate") ? DateHelper.AppNow : r.Field<DateTime>("ClosedDate");
                var start = firstFail < appFrom ? appFrom : firstFail;
                var end = lastFail > appTo ? appTo : lastFail;
                // From the last failed connection until it was closed.  Up to now if it's still offline
                var unknownStart = lastFail < appFrom ? appFrom : lastFail;
                var unknownEnd = closed > appTo ? appTo : closed;
                var hasUnknown = unknownEnd > unknownStart;
                var hasFailures = end >= start;
                if (!hasFailures && !hasUnknown) // The failover is in the period, but the connections failed just before or after it
                {
                    start = end = firstFail > appTo ? appTo : appFrom;
                    hasFailures = true;
                }

                var message = EncodeForTooltip(r.Field<string>("Message")).Replace(",", "<br>");
                var barStart = hasFailures ? start : unknownStart;
                var barEnd = hasUnknown ? unknownEnd : end;
                if (barStart < minStart) minStart = barStart;
                if (barEnd > maxEnd) maxEnd = barEnd;
                lastInstance = instanceName;
                if (hasFailures) sb.AppendFormat("[ '{0}', '{1}', '{2}', '{3}', new Date('{4}'), new Date('{5}') ],\n",
                    instanceName,
                    "",
                    DashColors.Fail.ToHexString(),
                    $"{instanceName} Offline<br>From:{firstFail:g}<br>To:{lastFail:g}<br>Duration: ({lastFail.Subtract(firstFail).Humanize(2)})<br>Result: {resultHtml}<br>Message: {message}",
                    start.ToString("s", System.Globalization.CultureInfo.InvariantCulture),
                    end.ToString("s", System.Globalization.CultureInfo.InvariantCulture));

                if (hasUnknown)
                {
                    var status = r.IsNull("ClosedDate") ? "Still offline, but no failed connections have been recorded since then" : "Unknown";
                    sb.AppendFormat("[ '{0}', '{1}', '{2}', '{3}', new Date('{4}'), new Date('{5}') ],\n",
                        instanceName,
                        "",
                        DashColors.RedLight.ToHexString(),
                        $"{instanceName} {status}<br>From:{lastFail:g}<br>To:{closed:g}<br>Duration: ({closed.Subtract(lastFail).Humanize(2)})" + (hasFailures ? "" : $"<br>Offline from:{firstFail:g}<br>Result: {resultHtml}<br>Message: {message}"),
                        unknownStart.ToString("s", System.Globalization.CultureInfo.InvariantCulture),
                        unknownEnd.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            if (minStart.Subtract(appFrom).TotalMinutes > 1)
            {
                sb.AppendFormat("[ '{0}', '{1}', '{2}', '{3}', new Date('{4}'), new Date('{5}') ],\n",
                    lastInstance,
                    "",
                    JobTimeline.ReplaceColors("##BODY_B_COLOR##"),
                    "",
                    appFrom.ToString("s", System.Globalization.CultureInfo.InvariantCulture),
                    appFrom.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (appTo.Subtract(maxEnd).TotalMinutes > 1)
            {
                sb.AppendFormat("[ '{0}', '{1}', '{2}', '{3}', new Date('{4}'), new Date('{5}') ],\n",
                    lastInstance,
                    "",
                    JobTimeline.ReplaceColors("##BODY_B_COLOR##"),
                    "",
                    appTo.ToString("s", System.Globalization.CultureInfo.InvariantCulture),
                    appTo.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
            }

            html = JobTimeline.ReplaceColors(JobTimeline.Template.Replace("##DATEFORMAT##", DateFormat).Replace("##SERVERNAME##", "Offline Instances Timeline" + (CurrentContext.InstanceID > 0 ? $" for {CurrentContext.InstanceName}" : "")).Replace("##HEIGHT##", ChartHeight(rowCount).ToString()));
            html = html.Replace("##DATA##", sb.ToString());
            await webView2Wrapper1.NavigateToLargeString(html);
        }

        /// <summary>For HTML in a JavaScript string.  A backslash, as in a login, would be an escape sequence.  An invalid one stops the timeline from loading.</summary>
        private static string EncodeForTooltip(string text) =>
            HttpUtility.HtmlEncode(text ?? "").Replace(@"\", "&#92;").Replace("\r", "").Replace("\n", "<br>");

        private static string DateFormat => DateRange.DurationMins < 1500 ? "HH:mm" : "MMM dd HH:mm";

        private static int ChartHeight(int rows)
        {
            return (42 * rows) + 100;
        }

        public void SetContext(DBADashContext _context)
        {
            CurrentContext = _context;
            customReportView1.SetContext(_context);
            RefreshData();
        }

        public void RefreshData()
        {
            customReportView1.RefreshData();
        }

        private void Copy_HTML(object sender, EventArgs e)
        {
            Clipboard.SetText(html);
        }

        private void Copy_Image(object sender, EventArgs e)
        {
            webView2Wrapper1.CopyImageToClipboard();
        }

        private async void OfflineInstances_Resize(object sender, EventArgs e)
        {
            if (this.IsTrulyVisible() && !string.IsNullOrEmpty(html))
            {
                await DrawTimeline();
            }
        }
    }
}