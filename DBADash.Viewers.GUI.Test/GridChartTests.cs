using DBADashGUI.Charts;
using DBADashGUI.Grids;
using DBADashGUI.Viewers;
using DBADashGUI.CustomReports;
using LiveChartsCore.SkiaSharpView.WinForms;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>Charts added above a result grid: what's suggested, what's drawn, and that they come back.</summary>
    [TestClass]
    // The folder the charts are kept in is shared
    [DoNotParallelize]
    public class GridChartTests
    {
        private string _original;

        [TestInitialize]
        public void Setup()
        {
            _original = GridChartMemory.Folder;
            GridChartMemory.Folder = Path.Combine(Path.GetTempPath(), "DBADashGridChartTests_" + Guid.NewGuid().ToString("N"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(GridChartMemory.Folder)) Directory.Delete(GridChartMemory.Folder, recursive: true);
            GridChartMemory.Folder = _original;
        }

        /// <summary>Waits by hour: two wait types an hour</summary>
        private static DataTable WaitsTable(int hours = 24)
        {
            var table = new DataTable("Waits");
            table.Columns.Add("id", typeof(string));
            table.Columns.Add("wait_type", typeof(string));
            table.Columns.Add("hour", typeof(DateTime));
            table.Columns.Add("wait_ms", typeof(long));
            for (var i = 0; i < hours; i++)
            {
                table.Rows.Add(Guid.NewGuid().ToString(), "CXPACKET", new DateTime(2026, 1, 1).AddHours(i), 100 + i);
                table.Rows.Add(Guid.NewGuid().ToString(), "LCK_M_X", new DateTime(2026, 1, 1).AddHours(i), 50 + i);
            }
            return table;
        }

        private static ChartConfiguration WaitsChart => new()
        {
            ChartType = ChartTypes.StackedColumn,
            XColumn = "hour",
            MetricColumn = "wait_ms",
            SeriesColumn = "wait_type",
            ChartTitle = "Waits"
        };

        private static DataTable Table(params (string Name, Type Type)[] columns)
        {
            var table = new DataTable();
            foreach (var (name, type) in columns) table.Columns.Add(name, type);
            return table;
        }

        [TestMethod]
        public void Suggestion_RepeatedDates_AreSplitByTheTextColumnWithFewValues()
        {
            var config = (ChartConfiguration)ChartSuggestion.For(WaitsTable());
            Assert.AreEqual(ChartTypes.Line, config.ChartType);
            Assert.AreEqual("hour", config.XColumn);
            Assert.AreEqual("wait_ms", config.MetricColumn);
            // Not id, which is different on every row
            Assert.AreEqual("wait_type", config.SeriesColumn);
        }

        [TestMethod]
        public void Suggestion_FollowsTheColumnsThereAre()
        {
            var byName = (ChartConfiguration)ChartSuggestion.For(Table(("total", typeof(decimal)), ("database", typeof(string))));
            Assert.AreEqual(ChartTypes.Column, byName.ChartType);
            Assert.AreEqual("database", byName.XColumn);
            Assert.AreEqual("total", byName.MetricColumn);

            var numbers = (ChartConfiguration)ChartSuggestion.For(Table(("a", typeof(int)), ("b", typeof(int))));
            Assert.AreEqual("a", numbers.XColumn);
            Assert.AreEqual("b", numbers.MetricColumn);

            var counted = (PieChartConfiguration)ChartSuggestion.For(Table(("status", typeof(string))));
            Assert.AreEqual("status", counted.CategoryColumn);
            Assert.IsTrue(counted.CountRows);

            Assert.IsNull(ChartSuggestion.For(Table(("a", typeof(int)))), "One number and nothing to chart it by");
            Assert.IsNull(ChartSuggestion.For(new DataTable()));
        }

        [TestMethod]
        public void Limits_Points()
        {
            Assert.IsNull(ChartLimits.Problem(ChartLimits.MaxPoints, WaitsChart));
            StringAssert.Contains(ChartLimits.Problem(ChartLimits.MaxPoints + 1, WaitsChart), "too many points");
            StringAssert.Contains(
                ChartLimits.Problem(ChartLimits.MaxPoints / 2 + 1, WaitsChart with { SeriesColumn = null, MetricColumn = null, MetricColumns = ["a", "b"] }),
                "too many points", "A point for each metric");
            Assert.IsNull(ChartLimits.Problem(int.MaxValue, new PieChartConfiguration()), "Slices are grouped");
        }

        private static Dictionary<string, double[]> Series(DataTable table, ChartConfiguration config) =>
            ChartBuilder.BuildCartesian(table, config, new ChartTextStyle()).Series.ToDictionary(s => s.Name, s => s.Values!.Cast<object>()
                .Select(v => v is LiveChartsCore.Defaults.DateTimePoint d ? d.Value!.Value : ((LiveChartsCore.Defaults.ObservablePoint)v).Y!.Value).ToArray());

        /// <summary>Three hours of a, b, c... each ten times the one before</summary>
        private static DataTable SeriesTable(params string[] names)
        {
            var table = Table(("name", typeof(string)), ("hour", typeof(DateTime)), ("n", typeof(int)), ("text", typeof(string)), ("value", typeof(int)));
            for (var hour = 0; hour < 3; hour++)
            {
                for (var i = 0; i < names.Length; i++)
                {
                    table.Rows.Add(names[i], new DateTime(2026, 1, 1).AddHours(hour), hour, "h" + hour, (int)Math.Pow(10, i));
                }
            }
            return table;
        }

        [TestMethod]
        [DataRow("hour")]
        [DataRow("n")]
        [DataRow("text")]
        public void MaxSeries_AddsTheSmallestTogetherAsOther(string xColumn)
        {
            var config = new ChartConfiguration { ChartType = ChartTypes.Line, XColumn = xColumn, SeriesColumn = "name", MetricColumn = "value", MaxSeries = 3 };

            var series = Series(SeriesTable("a", "b", "c", "d"), config);
            CollectionAssert.AreEqual(new[] { "c", "d", "Other" }, series.Keys.ToArray(), "The largest, then the rest");
            CollectionAssert.AreEqual(new double[] { 100, 100, 100 }, series["c"]);
            CollectionAssert.AreEqual(new double[] { 11, 11, 11 }, series["Other"], "a and b added together, for each X value");

            var scatter = Series(SeriesTable("a", "b", "c", "d"), config with { ChartType = ChartTypes.Scatter });
            Assert.AreEqual(6, scatter["Other"].Length, "Each row is still a point");

            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, Series(SeriesTable("a", "b", "c"), config).Keys.ToArray(), "No more than the limit");
            Assert.AreEqual(4, Series(SeriesTable("a", "b", "c", "d"), config with { MaxSeries = null }).Count, "No limit, as for a report");

            var named = Series(SeriesTable("a", "b", "c", "Other"), config);
            CollectionAssert.AreEqual(new[] { "b", "c", "Other" }, named.Keys.ToArray(), "Only one series is called Other");
            CollectionAssert.AreEqual(new double[] { 1001, 1001, 1001 }, named["Other"]);
        }

        [TestMethod]
        public void Memory_KeepsEachKindOfChartAndWhetherShown()
        {
            GridChartMemory.Remember(WaitsTable(), [WaitsChart, new PieChartConfiguration { CategoryColumn = "wait_type", CountRows = true, InnerRadius = 0.5 }],
                visible: false);

            var (charts, visible) = GridChartMemory.Recall(WaitsTable(1));
            Assert.IsFalse(visible);
            Assert.AreEqual(2, charts.Count);
            Assert.AreEqual(WaitsChart, charts[0]);
            var pie = (PieChartConfiguration)charts[1];
            Assert.AreEqual("wait_type", pie.CategoryColumn);
            Assert.IsTrue(pie.CountRows);
            Assert.AreEqual(0.5, pie.InnerRadius);

            Assert.AreEqual(0, GridChartMemory.Recall(Table(("other", typeof(int)))).Charts.Count, "Another shape has none");

            GridChartMemory.Remember(WaitsTable(), [], visible: true);
            Assert.AreEqual(0, GridChartMemory.Recall(WaitsTable()).Charts.Count);
            Assert.AreEqual(0, Directory.GetFiles(GridChartMemory.Folder).Length);
        }

        /// <summary>
        /// The column for what couldn't be read of a JSON file comes and goes as the file is written to, so it's not part of the shape:
        /// a chart added with it there is still there for the next read without it.
        /// </summary>
        [TestMethod]
        public void Memory_IsTheSameWithAndWithoutTheUnreadableColumn()
        {
            var table = WaitsTable();
            table.Columns.Add(JsonRecords.UnreadableColumnName, typeof(string));
            GridChartMemory.Remember(table, [WaitsChart], visible: true);

            Assert.AreEqual(1, GridChartMemory.Recall(WaitsTable()).Charts.Count);
        }

        /// <summary>A file read again while the dialog is open replaces the grid the chart is for, once the chart has been added.</summary>
        [STATestMethod]
        [Timeout(60_000)]
        public void Dialog_ChartIsKept_WhenTheFileIsReloadedWhileItIsOpen()
        {
            var path = Path.Combine(Path.GetTempPath(), $"DBADashGridChart_{Guid.NewGuid():N}.json");
            File.WriteAllText(path, """[{"Name":"a","Value":1},{"Name":"b","Value":2}]""");
            ViewerForm.OpenGridFile(path);
            var window = Application.OpenForms.OfType<ViewerForm>().Single();
            try
            {
                TabPage Page() => FindAll<TabPage>(window).Single();
                WaitFor(() => Page().Controls[0] is GridViewerControl, "Opens");
                var grid = (GridViewerControl)Page().Controls[0];
                var items = FindAll<ToolStrip>(grid).SelectMany(t => t.Items.Cast<ToolStripItem>()).ToList();
                var add = items.OfType<ToolStripDropDownButton>().SelectMany(m => m.DropDownItems.OfType<ToolStripMenuItem>())
                    .Single(i => i.Text == "Add Chart...");

                // The dialog is modal, so it's worked from a timer: reload the file, give that time to finish, then add the chart
                using var driver = new System.Windows.Forms.Timer { Interval = 100 };
                DateTime? reloaded = null;
                driver.Tick += (_, _) =>
                {
                    if (Application.OpenForms.OfType<ConfigureChart>().SingleOrDefault() is not { } dialog) return;
                    if (reloaded is null)
                    {
                        File.WriteAllText(path, """[{"Name":"c","Value":3},{"Name":"d","Value":4},{"Name":"e","Value":5}]""");
                        items.Single(i => i.ToolTipText?.StartsWith("Reload") == true).PerformClick();
                        reloaded = DateTime.UtcNow;
                    }
                    else if (DateTime.UtcNow > reloaded.Value.AddSeconds(2))
                    {
                        driver.Stop();
                        ((Button)dialog.Controls.Find("bttnAdd", searchAllChildren: true).Single()).PerformClick();
                    }
                };
                driver.Start();
                add.PerformClick();
                Assert.IsNotNull(reloaded, "The dialog opened");

                WaitFor(() => Page().Controls[0] is GridViewerControl fresh && fresh != grid && fresh.Charts.Count == 1, "The new grid has the chart");
                Assert.AreEqual(3, Page().Controls[0].FindGrid().Rows.Count);
            }
            finally
            {
                window.Close();
                File.Delete(path);
            }
        }

        /// <summary>The rows are only asked for once it's known there aren't too many, as they can be a copy of a large result set.</summary>
        [STATestMethod]
        public void Dialog_DoesNotGetTheRows_WhenThereAreTooManyToChart()
        {
            var problem = "Too many";
            var requested = 0;
            using var dialog = new ConfigureChart
            {
                Tables = [WaitsTable()],
                TableNames = new Dictionary<int, string> { [0] = "Waits" },
                Config = WaitsChart,
                GetProblem = _ => problem,
                GetRows = _ =>
                {
                    requested++;
                    return WaitsTable(1);
                },
                StartPosition = FormStartPosition.Manual,
                Left = -5000
            };
            dialog.Show();
            Application.DoEvents();
            Assert.AreEqual(0, requested);

            problem = null;
            dialog.Controls.Find("txtTitle", searchAllChildren: true).Single().Text = "Changed";
            WaitFor(() => requested > 0 && FindAll<CartesianChart>(dialog).Any(), "Drawn from the rows it was given");
        }

        /// <summary>The dialog is given the grid's own table for its columns, not a copy, and previews just the rows showing.</summary>
        [STATestMethod]
        [Timeout(60_000)]
        public void Dialog_PreviewsTheRowsShowing_OfAFilteredGrid()
        {
            var table = WaitsTable();
            using var viewer = new GridViewerControl(table, "Waits");
            using var form = Show(viewer);
            viewer.ApplyRowFilter("wait_type = 'CXPACKET'");

            var points = -1;
            var copied = true;
            using var driver = new System.Windows.Forms.Timer { Interval = 100 };
            driver.Tick += (_, _) =>
            {
                if (Application.OpenForms.OfType<ConfigureChart>().SingleOrDefault() is not { } dialog) return;
                driver.Stop();
                copied = !ReferenceEquals(table, dialog.Tables[0]);
                points = FindAll<CartesianChart>(dialog).SingleOrDefault()?.Series.Sum(s => s.Values!.Cast<object>().Count()) ?? 0;
                dialog.Close();
            };
            driver.Start();
            FindAll<ToolStrip>(viewer).SelectMany(t => t.Items.OfType<ToolStripDropDownButton>())
                .SelectMany(m => m.DropDownItems.OfType<ToolStripMenuItem>()).Single(i => i.Text == "Add Chart...").PerformClick();

            Assert.IsFalse(copied);
            Assert.AreEqual(24, points, "One wait type's hours");
        }

        [STATestMethod]
        public void Grid_LegendChoice_IsKeptWhenAChartIsRedrawnOrAnotherIsRemoved()
        {
            using var viewer = new GridViewerControl(WaitsTable(), "Waits");
            using var form = Show(viewer);
            viewer.SetCharts([WaitsChart, new PieChartConfiguration { CategoryColumn = "wait_type", CountRows = true }]);
            var pie = FindAll<PieChart>(viewer).Single();
            Assert.IsTrue(ChartLegends.IsShown(pie));
            ChartLegends.SetChartShown(pie, false);

            viewer.ApplyRowFilter("wait_type = 'CXPACKET'");
            WaitFor(() => FindAll<PieChart>(viewer).Single() != pie, "Redrawn");
            Assert.IsFalse(ChartLegends.IsShown(FindAll<PieChart>(viewer).Single()));
            Assert.IsTrue(ChartLegends.IsShown(FindAll<CartesianChart>(viewer).Single()), "Only the one chart's");

            viewer.SetCharts(viewer.Charts.Skip(1).ToList());
            Assert.IsFalse(ChartLegends.IsShown(FindAll<PieChart>(viewer).Single()));
        }

        private static IEnumerable<T> FindAll<T>(Control parent) where T : Control =>
            parent.Controls.Cast<Control>().SelectMany(c => (c is T match ? [match] : Enumerable.Empty<T>()).Concat(FindAll<T>(c)));

        private static Form Show(GridViewerControl viewer)
        {
            var form = new Form { ClientSize = new System.Drawing.Size(1200, 800), ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -5000 };
            viewer.Dock = DockStyle.Fill;
            form.Controls.Add(viewer);
            form.Show();
            Application.DoEvents();
            return form;
        }

        private static void WaitFor(Func<bool> condition, string what)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.IsTrue(DateTime.UtcNow < until, what);
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }
        }

        /// <summary>
        /// The dialog takes out the tabs that aren't for the type of chart it opens with.  Their options still have to update the
        /// preview once the type is changed to one they are for.
        /// </summary>
        [STATestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Dialog_OptionsUpdateThePreview_AfterChangingTheChartType(bool startWithPie)
        {
            var pie = new PieChartConfiguration { CategoryColumn = "wait_type", ValueColumn = "wait_ms" };
            using var dialog = new ConfigureChart
            {
                Tables = [WaitsTable()],
                TableNames = new Dictionary<int, string> { [0] = "Waits" },
                Config = startWithPie ? pie : WaitsChart,
                StartPosition = FormStartPosition.Manual,
                Left = -5000
            };
            dialog.Show();
            Application.DoEvents();

            T Find<T>(string name) where T : Control => (T)dialog.Controls.Find(name, searchAllChildren: true).Single();
            var preview = Find<Panel>("pnlChart");

            void AssertUpdates(string option, Action change)
            {
                // Any preview still due from the change before
                var settled = DateTime.UtcNow.AddMilliseconds(800);
                WaitFor(() => DateTime.UtcNow > settled, "Settles");
                var before = preview.Controls[0];
                change();
                WaitFor(() => preview.Controls.Count > 0 && preview.Controls[0] != before, $"{option} updates the preview");
            }

            AssertUpdates("Chart type", () => Find<ComboBox>("cboChartType").SelectedItem = startWithPie ? ChartTypes.Line : ChartTypes.Pie);
            if (startWithPie)
            {
                AssertUpdates("X column", () => Find<ComboBox>("cboXCol").SelectedItem = "wait_type");
                AssertUpdates("Metric", () => Find<CheckedListBox>("chkMetrics").SetItemChecked(0, true));
                AssertUpdates("Y axis label", () => Find<TextBox>("txtYLabel").Text = "ms");
            }
            else
            {
                AssertUpdates("Category", () => Find<ComboBox>("cboPieCategory").SelectedItem = "wait_type");
                AssertUpdates("Count rows", () => Find<CheckBox>("chkCountRows").Checked = true);
                AssertUpdates("Doughnut", () => Find<CheckBox>("chkDoughnut").Checked = true);
                AssertUpdates("Radius", () => Find<NumericUpDown>("numRadius").Value = 70);
                AssertUpdates("Data labels", () => Find<ComboBox>("cboPieLabelMode").SelectedItem = PieLabelMode.ValueOnly);
                AssertUpdates("Label format", () => Find<TextBox>("txtPieDataLabelFormat").Text = "N0");
            }
        }

        [STATestMethod]
        public void Grid_ChartsAreShownRememberedAndRemoved()
        {
            using (var viewer = new GridViewerControl(WaitsTable(), "Waits"))
            using (Show(viewer))
            {
                Assert.IsFalse(viewer.ChartsVisible, "Nothing above the grid until there's a chart");
                viewer.SetCharts([WaitsChart, new PieChartConfiguration { CategoryColumn = "wait_type", ValueColumn = "wait_ms" }]);
                Assert.IsTrue(viewer.ChartsVisible);
                CollectionAssert.AreEqual(new string[] { null, null }, viewer.ChartProblems.ToArray());
            }

            // The same query run again, or the file read again
            using (var viewer = new GridViewerControl(WaitsTable(48), "Waits"))
            using (Show(viewer))
            {
                WaitFor(() => viewer.Charts.Count == 2, "The charts come back");
                Assert.IsTrue(viewer.ChartsVisible);
                CollectionAssert.AreEqual(new string[] { null, null }, viewer.ChartProblems.ToArray());

                viewer.SetCharts([]);
                Assert.IsFalse(viewer.ChartsVisible);
            }

            Assert.AreEqual(0, GridChartMemory.Recall(WaitsTable()).Charts.Count, "Removed, so not remembered");
        }

        [STATestMethod]
        public void Grid_ChartsFollowTheFilter()
        {
            // Too many rows to chart, until they're filtered
            using var viewer = new GridViewerControl(WaitsTable(ChartLimits.MaxPoints / 2 + 1), "Waits");
            using var form = Show(viewer);
            viewer.SetCharts([WaitsChart]);
            StringAssert.Contains(viewer.ChartProblems[0], "too many points");

            viewer.ApplyRowFilter("wait_type = 'LCK_M_X'");
            WaitFor(() => viewer.ChartProblems[0] is null, "Half of the rows can be charted");

            viewer.ApplyRowFilter("wait_type = 'None'");
            WaitFor(() => viewer.ChartProblems[0] == "There are no rows to chart.", "The chart is replaced by why there isn't one");

            viewer.ApplyRowFilter("wait_type = 'CXPACKET'");
            WaitFor(() => viewer.ChartProblems[0] is null, "And comes back");
        }

        [STATestMethod]
        public void Grid_ComparisonTable_DoesNotRememberCharts()
        {
            var table = WaitsTable();
            table.ExtendedProperties[GridViewerControl.RememberDataBarsProperty] = false;
            using var viewer = new GridViewerControl(table, "Comparison");
            using var form = Show(viewer);
            viewer.SetCharts([WaitsChart]);
            Assert.AreEqual(0, GridChartMemory.Recall(table).Charts.Count);
        }
    }
}
