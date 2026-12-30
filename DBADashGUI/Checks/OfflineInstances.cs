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
        public static SystemReport OfflineInstancesReport => OfflineReport.Instance;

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
            var dt = customReportView1.GetResultSet(OfflineReport.OutagesResultSet); // Dates have been converted to the app's time zone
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