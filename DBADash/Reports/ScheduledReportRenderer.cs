using DBADash.DailyReport;
using DBADashSharedGUI;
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
        private const int MaxCellLength = 300;
        /// <summary>Mail servers commonly refuse a message over 25MB, and attachments grow by a third when they're sent</summary>
        private const int MaxAttachmentBytes = 15 * 1024 * 1024;

        private const string InsightSeverityColumn = "InsightSeverity";
        private const string InsightColumn = "Insight";

        [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
        private static partial Regex MarkdownLink();

        /// <param name="usesScope">The report runs for the instances in the schedule's scope</param>
        /// <param name="hasPeriod">The report covers the period in the options</param>
        public static DailyReportContent Render(DailyReportConfig config, ScheduledReportOptions options, ReportLayout layout, DataSet ds, DateTime nowUtc, bool usesScope, bool hasPeriod)
        {
            // The app shows a result set of insights as cards rather than a grid, so it isn't counted as one
            var insights = ds.Tables.Cast<DataTable>().Where(IsInsights).SelectMany(t => t.Rows.Cast<DataRow>()).Select(InsightText).ToList();
            var tables = ds.Tables.Cast<DataTable>().Where(t => !IsInsights(t)).ToList();
            var results = new List<ReportResult>();
            for (var i = 0; i < tables.Count; i++)
            {
                var resultLayout = layout.Results?.GetValueOrDefault(i);
                if (resultLayout?.ShowWithAllResults == false) continue;
                ConvertDates(tables[i], resultLayout, config.TimeZone);
                results.Add(new ReportResult(tables[i], resultLayout, tables.Count == 1 ? "Results" : $"Result {i + 1}"));
            }

            var rowCount = results.Sum(r => r.Table.Rows.Count);
            var subject = $"{config.ReportName}: {RowsText(rowCount)}";
            var details = new[]
            {
                DailyReportRenderer.FormatTime(nowUtc, config.TimeZone),
                options.InstanceDescription ?? (usesScope ? ScopeText(config.ScopeDescription) : null),
                hasPeriod ? PeriodText(options.PeriodMinutes) : null,
                string.Join(", ", options.Parameters.Select(p => $"{p.Name.TrimStart('@')}: {p.Value ?? "NULL"}"))
            };

            var attachments = new List<DailyReportAttachment>();
            string attachmentNote = null;
            if (options.AttachExcel && rowCount > 0)
            {
                var workbook = ReportWorkbook.Create(results);
                if (workbook.Length > MaxAttachmentBytes)
                {
                    attachmentNote = $"The workbook is too large to attach ({workbook.Length / 1048576} MB).";
                }
                else
                {
                    attachments.Add(new DailyReportAttachment { FileName = FileName(config.ReportName, nowUtc), Content = workbook });
                    if (results.Any(r => r.Table.Rows.Count > ReportWorkbook.MaxRows))
                    {
                        attachmentNote = string.Create(CultureInfo.InvariantCulture, $"The attached workbook has the first {ReportWorkbook.MaxRows:N0} rows of each result.");
                    }
                }
            }

            var html = new StringBuilder();
            var text = new StringBuilder();
            DailyReportRenderer.AppendDocumentStart(subject, "DBA Dash report", config.ReportName, details, html, text, BodyWidth);
            AppendNotes(new[] { layout.Description, attachmentNote }.Concat(insights), html, text);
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
                PlainTextOnly = config.Settings?.PlainTextOnly ?? false,
                NothingToSend = rowCount == 0 && options.SkipWhenEmpty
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

        private static void AppendResult(ReportResult result, int maxRows, bool hasAttachment, StringBuilder html, StringBuilder text)
        {
            var rows = result.Table.Rows;
            DailyReportRenderer.SectionStart(result.Name, RowsText(rows.Count), html, text);
            if (rows.Count == 0)
            {
                html.Append("<div style=\"padding:10px 0;font-size:13px\">No rows.</div>");
                text.AppendLine("No rows.");
                DailyReportRenderer.SectionEnd(html, text);
                return;
            }

            // The cells' look is in the head's style block (dr-grid): repeated on every cell, it would make a message long enough for Gmail to cut short
            html.Append("<table class=\"dr-grid\" width=\"100%\" cellpadding=\"5\" cellspacing=\"0\" border=\"0\"><tr>");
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
                    var value = column.Format(row[column.Column]).Truncate(MaxCellLength, true);
                    AppendCell(column, row, value, html);
                    if (value.Length > 0) values.Add($"{column.Header}: {value}");
                }
                html.Append("</tr>");
                text.AppendLine("- " + string.Join("; ", values));
            }
            html.Append("</table>");

            if (rows.Count > maxRows)
            {
                var note = string.Create(CultureInfo.InvariantCulture, $"Showing the first {maxRows:N0} of {rows.Count:N0} rows.") + (hasAttachment ? " See the attached workbook for the rest." : string.Empty);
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

        /// <summary>Changes UTC dates to the report's time zone, as the app shows them in its own</summary>
        private static void ConvertDates(DataTable table, ReportResultLayout layout, string timeZone)
        {
            TimeZoneInfo tz;
            try
            {
                tz = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return; // Left in UTC, as the time in the report's heading is
            }
            foreach (DataColumn column in table.Columns)
            {
                if (column.DataType != typeof(DateTime) && column.DataType != typeof(DateTimeOffset)) continue;
                if (layout?.Columns?.GetValueOrDefault(column.ColumnName)?.ConvertToLocalTimeZone == false) continue;
                column.ReadOnly = false;
                foreach (DataRow row in table.Rows)
                {
                    row[column] = row[column] switch
                    {
                        DateTime d => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(d, DateTimeKind.Utc), tz),
                        DateTimeOffset o => TimeZoneInfo.ConvertTime(o, tz),
                        var other => other
                    };
                }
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

        private static string RowsText(int rows) => rows switch
        {
            0 => "no rows",
            1 => "1 row",
            _ => string.Create(CultureInfo.InvariantCulture, $"{rows:N0} rows")
        };

        private static string FileName(string reportName, DateTime nowUtc) =>
            string.Join("_", reportName.Split(Path.GetInvalidFileNameChars())) + nowUtc.ToString(" yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + ".xlsx";

        private static string Hex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";
    }
}
