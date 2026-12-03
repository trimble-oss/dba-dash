using ClosedXML.Excel;
using DBADash.DailyReport;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class ScheduledReportTests
    {
        private static readonly DateTime Now = new(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc);

        private static DataTable Table()
        {
            var dt = new DataTable();
            dt.Columns.Add("InstanceID", typeof(int));
            dt.Columns.Add("Instance", typeof(string));
            dt.Columns.Add("UsedPct", typeof(decimal));
            dt.Columns.Add("SnapshotDate", typeof(DateTime));
            dt.Columns.Add("Status", typeof(int));
            dt.Columns.Add("Files", typeof(string));
            dt.Rows.Add(1, "SERVER1", 0.95m, new DateTime(2026, 7, 1, 12, 0, 0), 1, "Files");
            dt.Rows.Add(2, "=SUM(1,2) <b>", 0.5m, new DateTime(2026, 7, 1, 13, 0, 0), 4, "Files");
            dt.Rows.Add(3, "SERVER3", DBNull.Value, DBNull.Value, 3, "Files");
            return dt;
        }

        private static ReportLayout Layout() => new()
        {
            Description = "Space used",
            Results =
            {
                [0] = new ReportResultLayout
                {
                    Name = "Space",
                    Columns =
                    {
                        ["InstanceID"] = new ReportColumnLayout { Visible = false },
                        ["Status"] = new ReportColumnLayout { Visible = false },
                        ["Files"] = new ReportColumnLayout { IsLink = true },
                        ["SnapshotDate"] = new ReportColumnLayout { DisplayIndex = 0, Alias = "Collected" },
                        ["Instance"] = new ReportColumnLayout { Highlighting = new ReportHighlighting { TargetColumn = "Status", IsStatusColumn = true } },
                        ["UsedPct"] = new ReportColumnLayout
                        {
                            Alias = "Used",
                            FormatString = "P0",
                            NullValue = "n/a",
                            DataBar = new DataBarSettings { Minimum = 0, Maximum = 1, Color = Color.FromArgb(1, 2, 3) },
                            Highlighting = new ReportHighlighting
                            {
                                TargetColumn = "UsedPct",
                                Rules = { new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.GreaterThan, Value1 = "0.9", BackColor = Color.FromArgb(10, 20, 30), Bold = true } }
                            }
                        }
                    }
                }
            }
        };

        private static DailyReportContent Render(DataTable table, ScheduledReportOptions? options = null, ReportLayout? layout = null, string timeZone = "UTC")
        {
            var ds = new DataSet();
            ds.Tables.Add(table);
            // As the service reads it
            layout = ReportLayout.FromJson((layout ?? Layout()).ToJson());
            var config = new DailyReportConfig { ReportName = "Space: all", ReportType = DailyReportType.Report, TimeZone = timeZone, ScopeDescription = "{All}" };
            return ScheduledReportRenderer.Render(config, options ?? new ScheduledReportOptions(), layout, ds, Now, usesScope: true, hasPeriod: true);
        }

        [TestMethod]
        public void Layout_AppliesNamesOrderFormatsAndVisibility()
        {
            var result = new ReportResult(Table(), ReportLayout.FromJson(Layout().ToJson()).Results[0], "Result 1");

            Assert.AreEqual("Space", result.Name);
            CollectionAssert.AreEqual(new[] { "Collected", "Instance", "Used" }, result.Columns.Select(c => c.Header).ToArray(),
                "Hidden columns and links with no data of their own are left out");
            var used = result.Columns.Single(c => c.Header == "Used");
            Assert.AreEqual("95", used.Format(0.95m).TrimEnd('%', ' '));
            Assert.AreEqual("n/a", used.Format(DBNull.Value));
        }

        [TestMethod]
        public void Highlighting_UsesRulesAndStatusOfAnotherColumn()
        {
            var table = Table();
            var result = new ReportResult(table, ReportLayout.FromJson(Layout().ToJson()).Results[0], "Result 1");
            var used = result.Columns.Single(c => c.Header == "Used");
            Assert.AreEqual(new ReportCellStyle(Color.FromArgb(10, 20, 30), Color.Empty, true), used.GetStyle(table.Rows[0]));
            Assert.IsNull(used.GetStyle(table.Rows[1]));
            var instance = result.Columns.Single(c => c.Header == "Instance");
            Assert.AreEqual(DashColors.Fail, instance.GetStyle(table.Rows[0]).BackColor);
            Assert.AreEqual(DashColors.Success, instance.GetStyle(table.Rows[1]).BackColor);
        }

        [TestMethod]
        public void DataBar_DrawnOutFromZero()
        {
            var table = new DataTable();
            table.Columns.Add("Change", typeof(double));
            foreach (var value in new[] { -50d, 100, 0 }) table.Rows.Add(value);
            table.Rows.Add(double.NaN);
            var column = new ReportColumn(table.Columns[0], new ReportColumnLayout { DataBar = new DataBarSettings() });

            var negative = column.GetDataBar(table.Rows[0])!.Value;
            Assert.AreEqual(0, negative.From, 0.001);
            Assert.AreEqual(1 / 3d, negative.To, 0.001);
            var positive = column.GetDataBar(table.Rows[1])!.Value;
            Assert.AreEqual(1 / 3d, positive.From, 0.001);
            Assert.AreEqual(1, positive.To, 0.001);
            Assert.IsNull(column.GetDataBar(table.Rows[3]));
        }

        [TestMethod]
        public void Email_HasEncodedRowsHighlightingAndBars()
        {
            var content = Render(Table());

            Assert.AreEqual("Space: all: 3 rows", content.Subject);
            StringAssert.Contains(content.HtmlBody, "=SUM(1,2) &lt;b&gt;");
            Assert.IsFalse(content.HtmlBody.Contains("<b>"));
            StringAssert.Contains(content.HtmlBody, "bgcolor=\"#0a141e\" style=\"font-weight:bold\"");
            StringAssert.Contains(content.HtmlBody, "<td width=\"95%\" bgcolor=\"#010203\">");
            StringAssert.Contains(content.HtmlBody, "All instances");
            StringAssert.Contains(content.HtmlBody, "Last 24 hours");
            StringAssert.Contains(content.TextBody, "Instance: SERVER1");
            Assert.IsFalse(content.NothingToSend);
        }

        [TestMethod]
        public void Email_ConvertsDatesToTheReportsTimeZoneUnlessTurnedOff()
        {
            StringAssert.Contains(Render(Table(), timeZone: "GMT Standard Time").TextBody, "Collected: 2026-07-01 13:00:00; Instance: SERVER1");

            var layout = Layout();
            layout.Results[0].Columns["SnapshotDate"].ConvertToLocalTimeZone = false;
            StringAssert.Contains(Render(Table(), layout: layout, timeZone: "GMT Standard Time").TextBody, "Collected: 2026-07-01 12:00:00; Instance: SERVER1");
        }

        [TestMethod]
        public void Email_LimitsRowsAndAttachesThemAll()
        {
            var content = Render(Table(), new ScheduledReportOptions { MaxRows = 1 });

            StringAssert.Contains(content.HtmlBody, "Showing the first 1 of 3 rows.");
            Assert.IsFalse(content.HtmlBody.Contains("SERVER3"));
            var attachment = content.Attachments.Single();
            Assert.AreEqual("Space_ all 2026-12-03 0800.xlsx", attachment.FileName);
            using var workbook = new XLWorkbook(new MemoryStream(attachment.Content));
            var sheet = workbook.Worksheet("Space");
            Assert.AreEqual(4, sheet.LastRowUsed()!.RowNumber());
            Assert.AreEqual("Used", sheet.Cell(1, 3).GetString());
            Assert.AreEqual(0.95, sheet.Cell(2, 3).GetDouble());
            Assert.AreEqual("0%", sheet.Cell(2, 3).Style.NumberFormat.Format);
            Assert.AreEqual(XLDataType.DateTime, sheet.Cell(2, 1).DataType);
            Assert.IsFalse(sheet.Cell(3, 2).HasFormula, "Text from a monitored instance must never run as a formula");
            Assert.AreEqual("=SUM(1,2) <b>", sheet.Cell(3, 2).GetString());
        }

        [TestMethod]
        public void Email_NoRows()
        {
            var empty = Table().Clone();
            Assert.IsFalse(Render(empty.Clone()).NothingToSend);
            var skipped = Render(empty, new ScheduledReportOptions { SkipWhenEmpty = true });
            Assert.IsTrue(skipped.NothingToSend);
            Assert.AreEqual(0, skipped.Attachments.Count);
        }

        [TestMethod]
        public void Email_InsightsAreNotesRatherThanARow()
        {
            var ds = new DataSet();
            var insights = new DataTable();
            insights.Columns.Add("InsightSeverity");
            insights.Columns.Add("Insight");
            insights.Rows.Add("Warning", "**Old** data. See [the docs](https://example.com)");
            ds.Tables.Add(insights);
            var config = new DailyReportConfig { ReportName = "R", TimeZone = "UTC" };
            var content = ScheduledReportRenderer.Render(config, new ScheduledReportOptions { SkipWhenEmpty = true }, new ReportLayout(), ds, Now, false, false);
            StringAssert.Contains(content.HtmlBody, "Old data. See the docs");
            Assert.IsTrue(content.NothingToSend);
        }

        [TestMethod]
        [DataRow(SqlDbType.Int, 5)]
        [DataRow(SqlDbType.NVarChar, "a;b")]
        [DataRow(SqlDbType.Bit, true)]
        [DataRow(SqlDbType.Float, 1.5)]
        [DataRow(SqlDbType.NVarChar, null)]
        public void Parameter_KeepsItsValue(SqlDbType type, object? value)
        {
            var saved = ReportParameterValue.FromParameter(new SqlParameter("@P", type) { Value = value ?? DBNull.Value });
            var settings = DailyReportSettings.FromJson(new DailyReportSettings { Report = new ScheduledReportOptions { Parameters = { saved } } }.ToJson());

            var read = settings.Report.Parameters.Single().ToParameter();

            Assert.AreEqual(type, read.SqlDbType);
            Assert.AreEqual(value == null ? DBNull.Value : type == SqlDbType.Int ? 5L : value, read.Value);
        }

        [TestMethod]
        public void Parameter_KeepsDatesAndGuids()
        {
            var date = new DateTime(2026, 2, 1, 3, 4, 5, 678);
            Assert.AreEqual(date, ReportParameterValue.FromParameter(new SqlParameter("@D", SqlDbType.DateTime2) { Value = date }).ToParameter().Value);
            var guid = Guid.NewGuid();
            Assert.AreEqual(guid, ReportParameterValue.FromParameter(new SqlParameter("@G", SqlDbType.UniqueIdentifier) { Value = guid }).ToParameter().Value);
            Assert.IsNull(ReportParameterValue.FromParameter(new SqlParameter("@T", SqlDbType.Structured)));
        }

        [TestMethod]
        [DataRow("UserReport", "Anything", true)]
        [DataRow("dbo", "ServerServices_Get", true)]
        [DataRow("dbo", "Instance_Del", false)]
        [DataRow("sys", "sp_executesql", false)]
        [DataRow("UserReport", "", false)]
        [DataRow(null, null, false)]
        public void OnlyKnownReportsCanBeScheduled(string? schema, string? procedure, bool expected) =>
            Assert.AreEqual(expected, SchedulableReports.IsSchedulable(schema, procedure));

        [TestMethod]
        [DataRow(60, 60)]
        [DataRow(61, 180)]
        [DataRow(1440, 1440)]
        [DataRow(10000000, 129600)]
        public void Period_CoversTheDateRange(int minutes, int expected) =>
            Assert.AreEqual(expected, ScheduledReportOptions.NearestPeriod(TimeSpan.FromMinutes(minutes)));
    }
}
