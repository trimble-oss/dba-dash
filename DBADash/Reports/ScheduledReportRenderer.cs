using DBADash.DailyReport;
using DBADashGUI.Charts;
using DBADashSharedGUI;
using Serilog;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DBADash.Reports
{
    /// <summary>Lays out a report's results as an email: tables with the formats, highlighting and data bars of the app's grid, and all the rows as a workbook</summary>
    public static partial class ScheduledReportRenderer
    {
        private const int BodyWidth = 1100;
        /// <summary>The body without its padding</summary>
        private const int ChartsWidth = BodyWidth - 48;
        private const int ChartHeight = 260;
        /// <summary>The app can have more across a screen than there's space for in an email</summary>
        private const int MaxChartColumns = 2;
        /// <summary>Longer names in a chart's legend get a line each</summary>
        private const int MaxInlineLegendLength = 35;
        private const int MaxLegendLength = 200;
        private const int MaxLegendItems = 30;
        private const int MaxCellLength = 300;
        /// <summary>Mail servers commonly refuse a message over 25MB, and attachments grow by a third when they're sent</summary>
        private const int MaxAttachmentBytes = 15 * 1024 * 1024;

        private const string InsightSeverityColumn = "InsightSeverity";
        private const string InsightColumn = "Insight";

        [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
        private static partial Regex MarkdownLink();

        /// <param name="usesScope">The report runs for the instances in the schedule's scope</param>
        /// <param name="hasPeriod">The report covers the period in the options</param>
        /// <param name="charts">The charts, for a report where they're not drawn from its results</param>
        /// <param name="getCells">Finds the colours and formats that depend on the row for a result set</param>
        public static DailyReportContent Render(DailyReportConfig config, ScheduledReportOptions options, ReportLayout layout, DataSet ds, DateTime nowUtc, bool usesScope, bool hasPeriod,
            List<ReportChart> charts = null, Func<DataTable, Func<DataRow, Dictionary<string, SystemReportCell>>> getCells = null)
        {
            var timeZone = FindTimeZone(config.TimeZone);
            // Where the app shows a result set of insights as cards rather than a grid, it isn't counted as one
            bool IsInsightCards(DataTable t) => layout.ShowInsights && IsInsights(t);
            var insights = ds.Tables.Cast<DataTable>().Where(IsInsightCards).SelectMany(t => t.Rows.Cast<DataRow>()).Select(InsightText).ToList();
            var tables = ds.Tables.Cast<DataTable>().Where(t => !IsInsightCards(t)).ToList();
            for (var i = 0; i < tables.Count; i++)
            {
                ReportResult.ConvertDates(tables[i], layout.Results?.GetValueOrDefault(i), timeZone);
            }

            var plainTextOnly = config.Settings?.PlainTextOnly ?? false;
            charts ??= options.IncludeCharts && !plainTextOnly
                ? ReportChart.FromLayout(layout, tables, options, TimeZoneInfo.ConvertTimeFromUtc(nowUtc.AddMinutes(-options.PeriodMinutes), timeZone), TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone))
                : new List<ReportChart>();

            // Every result goes in the workbook, including the ones the email doesn't show
            var allResults = tables.Select((t, i) => new ReportResult(t, layout.Results?.GetValueOrDefault(i), tables.Count == 1 ? "Results" : $"Result {i + 1}", getCells?.Invoke(t))).ToList();
            // A report that only has charts in the app still needs its tables where there are no charts
            var results = layout.ShowTables || charts.Count == 0
                ? allResults.Where((_, i) => layout.Results?.GetValueOrDefault(i)?.ShowWithAllResults != false).ToList()
                : new List<ReportResult>();

            var rowCount = results.Sum(r => r.Table.Rows.Count);
            var subject = results.Count == 0 && charts.Count > 0 ? config.ReportName : $"{config.ReportName}: {RowsText(rowCount, results.Any(r => r.IsTruncated))}";
            var truncatedNote = allResults.Any(r => r.IsTruncated)
                ? string.Create(CultureInfo.InvariantCulture, $"The report returned more than {ReportWorkbook.MaxRows:N0} rows.  Only the first {ReportWorkbook.MaxRows:N0} rows of each result are included.")
                : null;
            var details = new[]
            {
                DailyReportRenderer.FormatTime(nowUtc, config.TimeZone),
                options.InstanceDescription ?? (usesScope ? ScopeText(config.ScopeDescription) : null),
                hasPeriod ? PeriodText(options.PeriodMinutes) : null,
                string.Join(", ", options.Parameters.Select(p => $"{p.Name.TrimStart('@')}: {p.Value ?? "NULL"}"))
            };

            var attachments = new List<DailyReportAttachment>();
            string attachmentNote = null;
            if (options.AttachExcel && allResults.Any(r => r.Table.Rows.Count > 0))
            {
                var workbook = ReportWorkbook.Create(allResults);
                if (workbook.Length > MaxAttachmentBytes)
                {
                    attachmentNote = $"The workbook is too large to attach ({workbook.Length / 1048576} MB).";
                }
                else
                {
                    attachments.Add(new DailyReportAttachment { FileName = FileName(config.ReportName, nowUtc), Content = workbook });
                    if (truncatedNote == null && allResults.Any(r => r.Table.Rows.Count > ReportWorkbook.MaxRows))
                    {
                        attachmentNote = string.Create(CultureInfo.InvariantCulture, $"The attached workbook has the first {ReportWorkbook.MaxRows:N0} rows of each result.");
                    }
                }
            }

            var html = new StringBuilder();
            var text = new StringBuilder();
            DailyReportRenderer.AppendDocumentStart(subject, "DBA Dash report", config.ReportName, details, html, text, BodyWidth);
            AppendNotes(new[] { layout.Description, truncatedNote, attachmentNote }.Concat(insights), html, text);
            var images = AppendCharts(charts, layout, html, text);
            foreach (var result in results)
            {
                AppendResult(result, options.MaxRows, attachments.Count > 0, html, text);
            }
            DailyReportRenderer.AppendDocumentEnd(html, text);

            return new DailyReportContent
            {
                Subject = subject,
                HtmlBody = html.ToString(),
                TextBody = text.ToString(),
                Attachments = attachments,
                Images = images,
                PlainTextOnly = plainTextOnly,
                // Not when the workbook has rows of results the email doesn't show
                NothingToSend = rowCount == 0 && attachments.Count == 0 && attachmentNote == null && !charts.Any(c => c.HasData) && options.SkipWhenEmpty
            };
        }

        private static void AppendNotes(IEnumerable<string> notes, StringBuilder html, StringBuilder text)
        {
            foreach (var note in notes.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                html.Append($"<tr><td class=\"dr-pad\" style=\"padding:14px 24px 0 24px;font-size:13px\">{DailyReportRenderer.Enc(note)}</td></tr>");
                text.AppendLine(note);
                text.AppendLine();
            }
        }

        /// <summary>The charts as images, laid out as in the app but no more than two across: where there's space, the first is wider than the rest</summary>
        private static List<DailyReportImage> AppendCharts(IReadOnlyList<ReportChart> charts, ReportLayout layout, StringBuilder html, StringBuilder text)
        {
            var images = new List<DailyReportImage>();
            if (charts.Count == 0) return images;
            // A column fewer for each chart that's left out, as in the app
            var layoutColumns = layout.ChartColumns > 0 ? Math.Max(1, layout.ChartColumns - Math.Max(0, (layout.Charts?.Count ?? 0) - charts.Count)) : 0;
            var (_, columns) = ChartBuilder.CalculateLayout(charts.Count, layout.ChartRows, layoutColumns);
            (var rows, columns) = ChartBuilder.CalculateLayout(charts.Count, null, Math.Min(columns, MaxChartColumns));
            var columnWidth = ChartsWidth / columns;
            var height = columns == 1 ? ChartHeight : ChartHeight * 4 / 5;

            html.Append("<tr><td class=\"dr-pad\" style=\"padding:10px 24px 14px 24px\">").Append(ChartsTableStart);
            var column = 0;
            for (var i = 0; i < charts.Count; i++)
            {
                if (column >= columns)
                {
                    html.Append("</tr></table>").Append(ChartsTableStart);
                    column = 0;
                }
                var span = i == 0 ? Math.Min(columns, 1 + rows * columns - charts.Count) : 1;
                column += span;
                AppendChart(charts[i], columnWidth * span, 100 * span / columns, height, images, html, text);
            }
            if (column < columns) html.Append($"<td class=\"dr-chart\" width=\"{100 * (columns - column) / columns}%\"></td>");
            html.Append("</tr></table></td></tr>");
            text.AppendLine();
            return images;
        }

        /// <summary>
        /// A row of charts.  No wider than the body is meant to be, as a wide table of results can widen it: the charts would then be spread
        /// across a row wider than the window, with the last of them off the side
        /// </summary>
        private static readonly string ChartsTableStart = $"<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"max-width:{ChartsWidth}px\"><tr>";

        /// <param name="width">Of the image</param>
        /// <param name="widthPercent">Of the row.  Not in pixels, as a cell's width is its least, so the email couldn't be narrower than the row</param>
        private static void AppendChart(ReportChart chart, int width, int widthPercent, int height, List<DailyReportImage> images, StringBuilder html, StringBuilder text)
        {
            var title = chart.Title ?? "Chart";
            html.Append($"<td class=\"dr-chart\" width=\"{widthPercent}%\" valign=\"top\" style=\"padding-top:14px\">");
            if (chart.Title != null) html.Append($"<div style=\"font-size:14px;font-weight:bold\">{DailyReportRenderer.Enc(chart.Title)}</div>");
            string note = null;
            if (!chart.HasData)
            {
                note = "No data.";
            }
            else
            {
                try
                {
                    var id = $"chart{images.Count + 1}@dbadash";
                    var image = chart.Render(width, height);
                    images.Add(new DailyReportImage { ContentId = id, Png = image.Png });
                    html.Append($"<img src=\"cid:{id}\" width=\"{width}\" height=\"{height}\" alt=\"{DailyReportRenderer.Enc(title)}\" style=\"display:block;width:100%;max-width:{width}px;height:auto;border:0\">");
                    AppendLegend(image.Legend, html);
                }
                catch (Exception ex)
                {
                    // A column the chart uses is no longer returned, or the drawing library isn't available.  The rest of the report still goes out
                    Log.Warning(ex, "Chart {Title} of a scheduled report could not be drawn", title);
                    note = "The chart could not be drawn. See the service log.";
                }
            }
            if (note != null) html.Append($"<div style=\"padding:10px 0;font-size:13px\">{note}</div>");
            html.Append("</td>");
            text.AppendLine($"[{title}] {note ?? "See the chart in the HTML version of this email."}");
        }

        /// <summary>On a line together when the names are short, otherwise one to a line</summary>
        private static void AppendLegend(IReadOnlyCollection<ReportChartLegendItem> allItems, StringBuilder html)
        {
            if (allItems.Count == 0) return;
            var legend = allItems.Take(MaxLegendItems).ToList();
            var more = allItems.Count > legend.Count ? $"<div style=\"padding:4px 8px 0 8px;font-size:12px;text-align:center\">and {allItems.Count - legend.Count} more</div>" : string.Empty;
            static string Share(ReportChartLegendItem item) => (item.Value == null ? "" : DailyReportRenderer.Enc(item.Value) + " &nbsp;") + item.Share?.ToString("0.0%", CultureInfo.InvariantCulture);
            static string Swatch(ReportChartLegendItem item) => $"<span style=\"color:{item.HtmlColor}\">&#9632;</span>";
            if (legend.All(i => i.Name.Length <= MaxInlineLegendLength))
            {
                html.Append("<div style=\"padding:4px 8px 0 8px;font-size:12px;line-height:20px;text-align:center\">");
                html.AppendJoin(" &nbsp; ", legend.Select(i => $"<span style=\"white-space:nowrap\">{Swatch(i)} {DailyReportRenderer.Enc(i.Name)}{(i.Share.HasValue ? $" <b>{Share(i)}</b>" : "")}</span>"));
                html.Append("</div>").Append(more);
                return;
            }
            html.Append("<table width=\"100%\" cellpadding=\"2\" cellspacing=\"0\" border=\"0\" style=\"font-size:12px;margin-top:4px\">");
            foreach (var item in legend)
            {
                var name = item.Name.Length > MaxLegendLength ? item.Name[..MaxLegendLength] + "…" : item.Name;
                html.Append($"<tr><td width=\"14\" valign=\"top\">{Swatch(item)}</td><td valign=\"top\" style=\"word-break:break-word\">{DailyReportRenderer.Enc(name)}</td>");
                if (item.Share.HasValue) html.Append($"<td width=\"{(item.Value == null ? 50 : 130)}\" valign=\"top\" align=\"right\" style=\"padding-right:14px\"><b>{Share(item)}</b></td>");
                html.Append("</tr>");
            }
            html.Append("</table>").Append(more);
        }

        private static void AppendResult(ReportResult result, int maxRows, bool hasAttachment, StringBuilder html, StringBuilder text)
        {
            var rows = result.Table.Rows;
            DailyReportRenderer.SectionStart(result.Name, RowsText(rows.Count, result.IsTruncated), html, text);
            if (rows.Count == 0)
            {
                html.Append("<div style=\"padding:10px 0;font-size:13px\">No rows.</div>");
                text.AppendLine("No rows.");
                DailyReportRenderer.SectionEnd(html, text);
                return;
            }

            // The cells' look is in the head's style block (dr-grid): repeated on every cell, it would make a message long enough for Gmail to cut short
            // A table with more columns than fit scrolls on its own, rather than widening the whole email.  The width of 0 is so its columns don't
            // count towards the width of the body - min-width then makes it as wide as the body.  Outlook doesn't scroll, but the charts keep their
            // width (ChartsTableStart)
            html.Append("<div style=\"overflow-x:auto;width:0;min-width:100%\"><table class=\"dr-grid\" width=\"100%\" cellpadding=\"5\" cellspacing=\"0\" border=\"0\"><tr>");
            foreach (var column in result.Columns)
            {
                html.Append($"<th align=\"{(column.IsNumeric ? "right" : "left")}\" bgcolor=\"{Hex(DashColors.TrimbleBlue)}\" style=\"color:#ffffff\">{DailyReportRenderer.Enc(column.Header)}</th>");
            }
            html.Append("</tr>");

            foreach (var row in rows.Cast<DataRow>().Take(maxRows))
            {
                html.Append("<tr>");
                var values = new List<string>();
                foreach (var column in result.Columns)
                {
                    var value = column.GetText(row).Truncate(MaxCellLength, true);
                    AppendCell(column, row, value, html);
                    if (value.Length > 0) values.Add($"{column.Header}: {value}");
                }
                html.Append("</tr>");
                text.AppendLine("- " + string.Join("; ", values));
            }
            html.Append("</table></div>");

            if (rows.Count > maxRows)
            {
                var note = string.Create(CultureInfo.InvariantCulture, $"Showing the first {maxRows:N0} of {RowsText(rows.Count, result.IsTruncated)}.") + (hasAttachment ? " See the attached workbook for the rest." : string.Empty);
                html.Append($"<div style=\"padding:8px 0;font-size:12px\">{note}</div>");
                text.AppendLine(note);
            }
            DailyReportRenderer.SectionEnd(html, text);
        }

        private static void AppendCell(ReportColumn column, DataRow row, string value, StringBuilder html)
        {
            html.Append(column.IsNumeric ? "<td align=\"right\"" : "<td");
            if (column.GetStyle(row) is { } style)
            {
                if (!style.BackColor.IsEmpty) html.Append($" bgcolor=\"{Hex(style.BackColor)}\"");
                var css = (style.ForeColor.IsEmpty ? string.Empty : $"color:{Hex(style.ForeColor)};") + (style.Bold ? "font-weight:bold" : string.Empty);
                if (css.Length > 0) html.Append($" style=\"{css}\"");
            }
            html.Append('>').Append(DailyReportRenderer.Enc(value));
            if (column.GetDataBar(row) is { } bar) AppendDataBar(bar.From, bar.To, bar.Color, html);
            html.Append("</td>");
        }

        /// <summary>A bar under the value, made of table cells as Outlook draws neither gradients nor the width of a div</summary>
        private static void AppendDataBar(double from, double to, Color color, StringBuilder html)
        {
            var before = (int)Math.Round(from * 100);
            var width = (int)Math.Round(to * 100) - before;
            if (width <= 0) return;
            html.Append("<table class=\"dr-bar\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>");
            if (before > 0) html.Append($"<td width=\"{before}%\"></td>");
            html.Append($"<td width=\"{width}%\" bgcolor=\"{Hex(color)}\">&nbsp;</td>");
            if (before + width < 100) html.Append($"<td width=\"{100 - before - width}%\"></td>");
            html.Append("</tr></table>");
        }

        private static bool IsInsights(DataTable table) =>
            table.Columns.Count == 2 && table.Columns.Contains(InsightSeverityColumn) && table.Columns.Contains(InsightColumn);

        /// <summary>The insight without its markdown</summary>
        private static string InsightText(DataRow row) =>
            MarkdownLink().Replace(Convert.ToString(row[InsightColumn]) ?? string.Empty, "$1").Replace("**", string.Empty).Replace("`", string.Empty);

        internal static TimeZoneInfo FindTimeZone(string id)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return TimeZoneInfo.Utc; // As the time in the report's heading is
            }
        }

        public static string PeriodText(int minutes) => minutes switch
        {
            60 => "Last hour",
            <= 1440 when minutes % 60 == 0 => $"Last {minutes / 60} hours",
            _ when minutes % 1440 == 0 => $"Last {minutes / 1440} days",
            _ => $"Last {minutes} minutes"
        };

        private static string ScopeText(string scopeDescription) => scopeDescription is null or "{All}" ? "All instances" : scopeDescription;

        /// <param name="more">Rows were left out of a result that had more</param>
        private static string RowsText(int rows, bool more = false) => rows switch
        {
            _ when more => string.Create(CultureInfo.InvariantCulture, $"more than {rows:N0} rows"),
            0 => "no rows",
            1 => "1 row",
            _ => string.Create(CultureInfo.InvariantCulture, $"{rows:N0} rows")
        };

        private static string FileName(string reportName, DateTime nowUtc) =>
            string.Join("_", reportName.Split(Path.GetInvalidFileNameChars())) + nowUtc.ToString(" yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + ".xlsx";

        private static string Hex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";
    }
}
