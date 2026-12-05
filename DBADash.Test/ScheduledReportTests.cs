using ClosedXML.Excel;
using DBADash.DailyReport;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using LiveChartsCore.Measure;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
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
            var content = ScheduledReportRenderer.Render(config, new ScheduledReportOptions { SkipWhenEmpty = true }, new ReportLayout { ShowInsights = true }, ds, Now, false, false);
            StringAssert.Contains(content.HtmlBody, "Old data. See the docs");
            Assert.IsTrue(content.NothingToSend);

            // A report the app doesn't show insights for: a table like any other
            content = ScheduledReportRenderer.Render(config, new ScheduledReportOptions { SkipWhenEmpty = true }, new ReportLayout(), ds, Now, false, false);
            StringAssert.Contains(content.TextBody, "InsightSeverity: Warning");
            Assert.IsFalse(content.NothingToSend);
        }

        [TestMethod]
        public void Email_NotSkippedWhenTheWorkbookHasRows()
        {
            var ds = new DataSet();
            ds.Tables.Add(Table().Clone());
            ds.Tables.Add(Table());
            var layout = Layout();
            layout.Results[1] = new ReportResultLayout { ShowWithAllResults = false };
            var config = new DailyReportConfig { ReportName = "Space", TimeZone = "UTC" };
            Render(new ScheduledReportOptions { SkipWhenEmpty = true, AttachExcel = true }, out var attached);
            Assert.IsFalse(attached.NothingToSend);
            Render(new ScheduledReportOptions { SkipWhenEmpty = true, AttachExcel = false }, out var notAttached);
            Assert.IsTrue(notAttached.NothingToSend, "The rows aren't in the email at all");

            void Render(ScheduledReportOptions options, out DailyReportContent content) =>
                content = ScheduledReportRenderer.Render(config, options, ReportLayout.FromJson(layout.ToJson()), ds.Copy(), Now, false, false);
        }

        [TestMethod]
        public void Email_SaysWhenRowsWereLeftOut()
        {
            var table = Table();
            table.ExtendedProperties[ReportResult.TruncatedProperty] = true;
            var content = Render(table);
            Assert.AreEqual("Space: all: more than 3 rows", content.Subject);
            StringAssert.Contains(content.TextBody, "Only the first 50,000 rows of each result are included.");
        }

        [TestMethod]
        public void Loader_ReadsUpToTheLimitOfEachResult()
        {
            var source = new DataSet();
            foreach (var rows in new[] { 5, 3, 0 })
            {
                var t = new DataTable();
                t.Columns.Add("N", typeof(int));
                t.Columns.Add("N1", typeof(int));
                for (var i = 0; i < rows; i++) t.Rows.Add(i, i);
                source.Tables.Add(t);
            }
            var ds = ReportResultLoader.Load(source.CreateDataReader(), 3);

            CollectionAssert.AreEqual(new[] { 3, 3, 0 }, ds.Tables.Cast<DataTable>().Select(t => t.Rows.Count).ToArray());
            CollectionAssert.AreEqual(new[] { true, false, false }, ds.Tables.Cast<DataTable>().Select(t => new ReportResult(t, null, "R").IsTruncated).ToArray(),
                "Exactly the limit isn't more than it");
            Assert.AreEqual(2, ds.Tables[1].Rows[2][1]);
        }

        [TestMethod]
        public void View_KeptWhenTheLayoutIsReplaced()
        {
            var view = new ReportView { ShowTables = false, Columns = { [0] = new List<ReportColumnView> { new("Instance", false, 2), new("New", true, 0) } } };
            var options = JsonRoundTrip(new ScheduledReportOptions { View = view });
            var layout = ReportLayout.FromJson(Layout().ToJson()).ApplyView(options.View);

            Assert.IsFalse(layout.ShowTables);
            Assert.IsFalse(layout.Results[0].Columns["Instance"].Visible);
            Assert.AreEqual(2, layout.Results[0].Columns["Instance"].DisplayIndex);
            Assert.IsNotNull(layout.Results[0].Columns["Instance"].Highlighting, "The rest of the report's layout stays");
            Assert.AreEqual(0, layout.Results[0].Columns["New"].DisplayIndex);

            static T JsonRoundTrip<T>(T value) => Newtonsoft.Json.JsonConvert.DeserializeObject<T>(Newtonsoft.Json.JsonConvert.SerializeObject(value))!;
        }

        [TestMethod]
        public void Highlighting_PatternThatTakesTooLongIsDropped()
        {
            var rule = new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.Like, Value1 = "^(a+)+$" };
            var slow = new string('a', 40) + "b";
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Assert.IsFalse(rule.IsMet(slow));
            for (var i = 0; i < 20; i++) Assert.IsFalse(rule.IsMet(slow));
            Assert.IsLessThan(HighlightingCondition.RegexTimeout.TotalMilliseconds * 5, timer.ElapsedMilliseconds, "Tried once, not for every row");
            Assert.IsTrue(new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.Like, Value1 = "^a+b$" }.IsMet(slow));
        }

        [TestMethod]
        public void Dates_WithAnOffsetAreConvertedToUtc()
        {
            var table = new DataTable();
            table.Columns.Add("At", typeof(DateTimeOffset));
            table.Rows.Add(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(2)));
            ReportResult.ConvertDates(table, null, TimeZoneInfo.Utc);
            Assert.AreEqual(new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.Zero), table.Rows[0][0]);
            Assert.AreEqual(TimeSpan.Zero, ((DateTimeOffset)table.Rows[0][0]).Offset);
        }

        private static DailyReportContent RenderCharts(ReportLayout layout, ScheduledReportOptions? options = null, bool plainTextOnly = false)
        {
            var ds = new DataSet();
            var sizes = new DataTable();
            sizes.Columns.Add("Time", typeof(DateTime));
            sizes.Columns.Add("Database");
            sizes.Columns.Add("SizeGB", typeof(decimal));
            for (var hour = 0; hour < 24; hour++)
            {
                sizes.Rows.Add(Now.AddHours(-hour), "DB1", hour);
                sizes.Rows.Add(Now.AddHours(-hour), "DB2", 5);
            }
            ds.Tables.Add(sizes);
            var config = new DailyReportConfig { ReportName = "Charts", TimeZone = "GMT Standard Time", Settings = new DailyReportSettings { PlainTextOnly = plainTextOnly } };
            return ScheduledReportRenderer.Render(config, options ?? new ScheduledReportOptions(), ReportLayout.FromJson(layout.ToJson()), ds, Now, false, true);
        }

        private static ReportLayout ChartLayout() => new()
        {
            ShowTables = false,
            Charts =
            {
                new ReportChartLayout
                {
                    Title = "Growth <b>",
                    BindXAxisToDateRange = true,
                    Cartesian = new ChartConfiguration { XColumn = "Time", MetricColumn = "SizeGB", SeriesColumn = "Database", ChartType = ChartTypes.StackedArea, DateUnit = TimeSpan.FromHours(1) },
                    Overlays = new List<ReportChartOverlayLayout> { new() { Overlay = new ChartOverlay { MetricColumns = new[] { "SizeGB" }, YAxis = new YAxisConfiguration { Label = "GB", Position = AxisPosition.End } } } }
                },
                new ReportChartLayout { Title = "Share", Pie = new PieChartConfiguration { CategoryColumn = "Database", ValueColumn = "SizeGB", InnerRadius = 0.5 } },
                new ReportChartLayout { Title = "Not for one database", HideWhenParameterSet = "@DatabaseID", Pie = new PieChartConfiguration { CategoryColumn = "Database", CountRows = true } },
                new ReportChartLayout { Title = "Column removed", Cartesian = new ChartConfiguration { XColumn = "Time", MetricColumn = "Gone" } }
            }
        };

        [TestMethod]
        public void Email_HasTheReportsCharts()
        {
            var content = RenderCharts(ChartLayout(), new ScheduledReportOptions { DatabaseID = 1 });

            Assert.AreEqual("Charts", content.Subject);
            Assert.AreEqual(2, content.Images.Count);
            foreach (var image in content.Images)
            {
                using var bitmap = SKBitmap.Decode(image.Png);
                Assert.IsGreaterThan(20, bitmap.Pixels.Distinct().Count(), "Something is drawn");
                StringAssert.Contains(content.HtmlBody, $"src=\"cid:{image.ContentId}\"");
            }
            StringAssert.Contains(content.HtmlBody, "Growth &lt;b&gt;");
            StringAssert.Matches(content.HtmlBody, new System.Text.RegularExpressions.Regex("class=\"dr-chart\" width=\"[0-9]+%\""), "A width in pixels is the least a cell can be");
            StringAssert.Contains(content.HtmlBody, "<span style=\"color:#2196F3\">&#9632;</span> DB1 <b>69.7%</b>", "A legend, as there are no tooltips");
            Assert.IsFalse(content.HtmlBody.Contains("Not for one database"));
            StringAssert.Contains(content.TextBody, "[Column removed] The chart could not be drawn.");
            Assert.IsFalse(content.HtmlBody.Contains("dr-grid\""), "The app only shows the report's charts");
            Assert.IsFalse(content.NothingToSend);
        }

        [TestMethod]
        public void Email_OfChartsAttachesTheirRows()
        {
            var content = RenderCharts(ChartLayout(), new ScheduledReportOptions { AttachExcel = true });

            Assert.IsFalse(content.HtmlBody.Contains("dr-grid\""));
            using var workbook = new XLWorkbook(new MemoryStream(content.Attachments.Single().Content));
            Assert.AreEqual(49, workbook.Worksheets.Single().LastRowUsed()!.RowNumber());
        }

        [TestMethod]
        public void Email_AttachesResultsOnlyThereForACharts()
        {
            var ds = new DataSet();
            ds.Tables.Add(Table());
            ds.Tables.Add(Table());
            var layout = Layout();
            layout.Results[1] = new ReportResultLayout { Name = "Chart data", ShowWithAllResults = false };
            var config = new DailyReportConfig { ReportName = "Space", TimeZone = "UTC" };
            var content = ScheduledReportRenderer.Render(config, new ScheduledReportOptions { AttachExcel = true }, ReportLayout.FromJson(layout.ToJson()), ds, Now, false, false);

            Assert.AreEqual("Space: 3 rows", content.Subject, "The email shows the first result only");
            using var workbook = new XLWorkbook(new MemoryStream(content.Attachments.Single().Content));
            CollectionAssert.AreEqual(new[] { "Space", "Chart data" }, workbook.Worksheets.Select(w => w.Name).ToArray());
        }

        [TestMethod]
        public void Highlighting_ReadsValuesInTheCultureOfTheApp()
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                // A service in the US, for an app in Germany
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-US");
                var rule = new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.GreaterThan, Value1 = "0,9", Culture = "de-DE" };
                rule = ReportLayout.FromJson(new ReportLayout { Results = { [0] = new ReportResultLayout { Columns = { ["A"] = new ReportColumnLayout { Highlighting = new ReportHighlighting { Rules = { rule } } } } } } }.ToJson())
                    .Results[0].Columns["A"].Highlighting.Rules.Single();
                Assert.IsTrue(rule.IsMet(0.95m));
                Assert.IsFalse(rule.IsMet(0.5m));

                var dates = new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.LessThan, Value1 = "01/02/2026", Culture = "en-GB" };
                Assert.IsTrue(dates.IsMet(new DateTime(2026, 1, 31)), "1 February, not 2 January");

                // The cell's number is read without its text, which would be 0,95 in Germany
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                Assert.IsTrue(new ReportHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.GreaterThan, Value1 = "0.9", Culture = "en-US" }.IsMet(0.95m));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [TestMethod]
        public void DBOptions_HistoryHasNoCellsOfItsOwn()
        {
            var history = new DataTable();
            history.Columns.Add("database_id", typeof(int));
            history.Columns.Add("OldValue");
            history.Rows.Add(4, "1");
            Assert.AreEqual(0, SystemReportCells.GetDBOption(history.Rows[0]).Count);
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, true)]
        public void Email_WithoutChartsHasTheTables(bool includeCharts, bool plainTextOnly)
        {
            var content = RenderCharts(ChartLayout(), new ScheduledReportOptions { IncludeCharts = includeCharts }, plainTextOnly);
            Assert.AreEqual(0, content.Images.Count);
            StringAssert.Contains(content.TextBody, "Database: DB1");
        }

        [TestMethod]
        public void SystemReportCells_StatusIsOnTheColumnTheThresholdIsFor()
        {
            var table = new DataTable();
            table.Columns.Add("Status", typeof(int));
            table.Columns.Add("DriveCheckType");
            table.Columns.Add("FreeGB", typeof(decimal));
            table.Columns.Add("PctFreeSpace", typeof(decimal));
            table.Columns.Add("DriveWarningThreshold", typeof(decimal));
            table.Rows.Add(1, "G", 5, 0.5, 10);
            table.Rows.Add(2, "%", 5, 0.1, 0.2);
            var result = new ReportResult(table, null, "Drives", SystemReportCells.Find("DrivesReport_Get", table, string.Empty, Now));
            ReportColumn Column(string name) => result.Columns.Single(c => c.Header == name);

            Assert.AreEqual(DashColors.Fail, Column("FreeGB").GetStyle(table.Rows[0]).BackColor);
            Assert.AreEqual(DashColors.NotApplicable, Column("PctFreeSpace").GetStyle(table.Rows[0]).BackColor);
            Assert.AreEqual("10.0 GB", Column("DriveWarningThreshold").GetText(table.Rows[0]));
            Assert.AreEqual(DashColors.Warning, Column("PctFreeSpace").GetStyle(table.Rows[1]).BackColor);
            StringAssert.StartsWith(Column("DriveWarningThreshold").GetText(table.Rows[1]), "20.00");
        }

        [TestMethod]
        [DataRow(null, 3)]
        [DataRow(-1, 1)]
        [DataRow(365, 2)]
        [DataRow(366, 4)]
        public void SystemReportCells_PatchingThresholds(int? daysLeft, int expected)
        {
            var table = new DataTable();
            foreach (var name in new[] { "DaysUntilSupportExpires", "DaysUntilMainstreamSupportExpires", "SPBehind", "CUBehind" }) table.Columns.Add(name, typeof(int));
            table.Columns.Add("IsWindowsUpdate", typeof(bool));
            var row = table.Rows.Add((object?)daysLeft ?? DBNull.Value, 1000, 0, 3, true);
            var cells = SystemReportCells.GetPatching(row, new PatchingThresholds());
            Assert.AreEqual(expected, cells["SupportedUntil"].Status);
            Assert.AreEqual(3, cells["SPBehind"].Status);
            Assert.AreEqual(1, cells["CUBehind"].Status);
            Assert.IsNull(cells["IsWindowsUpdate"].Status);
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

            // A DateTimeOffset parameter given a date keeps the app's offset
            var local = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Unspecified);
            var saved = ReportParameterValue.FromParameter(new SqlParameter("@O", SqlDbType.DateTimeOffset) { Value = local });
            Assert.AreEqual(new DateTimeOffset(local), saved!.ToParameter().Value);
            StringAssert.EndsWith(saved.Value, new DateTimeOffset(local).ToString("zzz"));
        }

        [TestMethod]
        [DataRow("UserReport", "Anything", true)]
        [DataRow("dbo", "ServerServices_Get", true)]
        [DataRow("dbo", "Instance_Del", false)]
        [DataRow("Alert", "ActiveAlerts_Get", true)]
        [DataRow("AI", "ActiveAlerts_Get", false)]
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
