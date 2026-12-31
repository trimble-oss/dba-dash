using DBADash.Reports;
using DBADashGUI.Charts;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>Charts drawn as images, and what the web app's tooltips are shown from</summary>
    [TestClass]
    public class ReportChartImageTests
    {
        private static readonly DateTime From = new(2026, 7, 1, 12, 0, 0);

        private static DataTable Table(params (string Name, Type Type)[] columns)
        {
            var table = new DataTable();
            foreach (var (name, type) in columns) table.Columns.Add(name, type);
            return table;
        }

        private static ReportChartPoints Points(DataTable table, ChartConfigurationBase config) => new ReportChart("Test", table, config).Render(800, 320, withPoints: true).Points;

        [TestMethod]
        public void Pie_HasSizesInTheLegendAndSlicesWhereTheyAre()
        {
            var table = Table(("Name", typeof(string)), ("GB", typeof(double)));
            table.Rows.Add("SERVER1", 75);
            table.Rows.Add("SERVER2", 25);
            var image = new ReportChart("Test", table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB", DataLabelMode = PieLabelMode.ValueAndPercent, DataLabelsValueSuffix = " GB" })
                .Render(320, 320, withPoints: true);

            Assert.AreEqual("SERVER1 75.0 GB,SERVER2 25.0 GB", string.Join(",", image.Legend.Select(l => $"{l.Name} {l.Value}")));
            Assert.AreEqual(0.75, image.Legend[0].Share);
            var pie = image.Points.Pie;
            Assert.AreEqual(160, pie.CenterX, 1);
            Assert.AreEqual(160, pie.CenterY, 1);
            Assert.IsTrue(pie.Radius is > 100 and <= 160, $"{pie.Radius}");
            Assert.AreEqual(0, pie.Slices[0].Start, 0.5);
            Assert.AreEqual(270, pie.Slices[0].End, 0.5);
            Assert.AreEqual(360, pie.Slices[1].End, 0.5);
            StringAssert.StartsWith(pie.Slices[1].Value, "25.0 GB (25.0");
        }

        [TestMethod]
        public void Donut_HasItsHole()
        {
            var table = Table(("Name", typeof(string)), ("GB", typeof(double)));
            table.Rows.Add("SERVER1", 75);
            var image = new ReportChart("Test", table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB", InnerRadius = 0.5 }).Render(320, 320, withPoints: true);
            using var drawn = SkiaSharp.SKBitmap.Decode(image.Png);
            var pie = image.Points.Pie;
            // The image is twice the size
            bool IsDrawn(double x) => drawn.GetPixel((int)(x * 2), (int)(pie.CenterY * 2) + 4) != SkiaSharp.SKColors.White;

            Assert.IsTrue(pie.InnerRadius > 0 && pie.InnerRadius < pie.Radius, $"{pie.InnerRadius} {pie.Radius}");
            Assert.IsFalse(IsDrawn(pie.CenterX - pie.InnerRadius + 3), $"{pie.InnerRadius} {pie.Radius}");
            Assert.IsTrue(IsDrawn(pie.CenterX - pie.InnerRadius - 3), $"{pie.InnerRadius} {pie.Radius}");
            Assert.IsTrue(IsDrawn(pie.CenterX - pie.Radius + 3));
            Assert.IsFalse(IsDrawn(pie.CenterX - pie.Radius - 3));
        }

        [TestMethod]
        public void StackedColumns_ArePartsOfTheStack()
        {
            var table = Table(("Time", typeof(DateTime)), ("A", typeof(double)), ("B", typeof(double)));
            for (var i = 0; i < 5; i++) table.Rows.Add(From.AddMinutes(i), 30, i == 2 ? 0 : 10);
            var points = Points(table, new ChartConfiguration { XColumn = "Time", MetricColumns = new[] { "A", "B" }, ChartType = ChartTypes.StackedColumn });

            Assert.AreEqual(5, points.Groups.Count);
            Assert.AreEqual("2026-07-01 12:01:00", points.Groups[1].Label);
            Assert.IsTrue(points.Groups.Zip(points.Groups.Skip(1)).All(g => g.First.X < g.Second.X));
            var (a, b) = (points.Groups[1].Points[0], points.Groups[1].Points[1]);
            Assert.AreEqual(a.Top, b.Bottom, 0.2, "B is on top of A");
            Assert.AreEqual(3, (a.Bottom - a.Top) / (b.Bottom - b.Top), 0.1);
            Assert.AreEqual(1, points.Groups[2].Points.Count, "Nothing of B");
            CollectionAssert.AreEqual(new[] { "A", "B" }, points.Names);
        }

        [TestMethod]
        public void Lines_ArePoints()
        {
            var table = Table(("Time", typeof(DateTime)), ("A", typeof(double)));
            for (var i = 0; i < 4; i++) table.Rows.Add(From.AddMinutes(i), i == 1 ? DBNull.Value : i * 10);
            var points = Points(table, new ChartConfiguration { XColumn = "Time", MetricColumns = new[] { "A" }, ChartType = ChartTypes.Line, YAxisFormat = "0.0" });

            var all = points.Groups.SelectMany(g => g.Points).ToList();
            Assert.IsTrue(all.All(p => p.Top == p.Bottom && p.Top is >= 0 and <= 320));
            Assert.AreEqual("30.0", all[^1].Value);
            Assert.IsTrue(all[^1].Top < all[0].Top, "Up is more");
            Assert.IsTrue(points.Groups.All(g => g.X is > 0 and < 800));
        }

        /// <summary>The row of each point that can be opened, by the name of its series and the text of its place on the chart</summary>
        private static string Opens(DataTable table, ChartConfigurationBase config, Func<DataRow, bool>? canOpen = null, params ChartOverlayData[] overlays)
        {
            var image = new ReportChart("Test", table, config, overlays).Render(800, 320, withPoints: true, canOpen: canOpen ?? (_ => true));
            var points = image.Points;
            return string.Join(", ", points.Pie != null
                ? points.Pie.Slices.Select(s => $"{points.Names[s.Series]}={(s.Id is { } id ? image.Rows[id]["ID"] : "-")}")
                : points.Groups.SelectMany(g => g.Points.Select(p => $"{points.Names[p.Series]}={(p.Id is { } id ? image.Rows[id]["ID"] : "-")}")));
        }

        /// <summary>Rows for the same time are told apart by their series, whatever order they're in</summary>
        [TestMethod]
        public void StackedSeries_OpenTheirOwnRows()
        {
            var table = Table(("ID", typeof(int)), ("Time", typeof(DateTime)), ("Query", typeof(string)), ("CPU", typeof(double)));
            table.Rows.Add(1, From, "A", 30);
            table.Rows.Add(2, From.AddMinutes(1), "A", 30);
            table.Rows.Add(3, From, "B", 20);
            table.Rows.Add(4, From.AddMinutes(1), "B", 20);
            table.Rows.Add(5, From, "C", 1);
            table.Rows.Add(6, From.AddMinutes(1), "D", 2);
            var config = new ChartConfiguration { XColumn = "Time", MetricColumn = "CPU", SeriesColumn = "Query", ChartType = ChartTypes.StackedColumn };

            Assert.AreEqual("A=1, B=3, C=5, A=2, B=4, D=6", Opens(table, config));
            Assert.AreEqual("A=1, B=-, C=5, A=2, B=-, D=6", Opens(table, config, r => (string)r["Query"] != "B"));
            Assert.AreEqual("A=1, B=3, Other=-, A=2, B=4, Other=-", Opens(table, config with { MaxSeries = 3 }), "Several queries, so not one of them");
        }

        [TestMethod]
        public void ColumnsAndOverlays_OpenTheRowTheyAreFrom()
        {
            var table = Table(("ID", typeof(int)), ("Time", typeof(DateTime)), ("A", typeof(double)), ("B", typeof(double)));
            table.Rows.Add(1, From, 1, 2);
            table.Rows.Add(2, From.AddMinutes(1), 3, DBNull.Value);
            var events = Table(("ID", typeof(int)), ("Time", typeof(DateTime)), ("Blocked", typeof(double)), ("Deadlocks", typeof(double)));
            events.Rows.Add(10, From.AddSeconds(30), 5, DBNull.Value);
            events.Rows.Add(11, From.AddSeconds(30), DBNull.Value, 1);
            var config = new ChartConfiguration { XColumn = "Time", MetricColumns = new[] { "A", "B" }, ChartType = ChartTypes.Line };
            var overlay = new ChartOverlayData(new ChartOverlay { MetricColumns = new[] { "Blocked", "Deadlocks" }, ChartType = ChartTypes.Scatter }, events);

            Assert.AreEqual("A=1, B=1, Blocked=10, Deadlocks=11, A=2", Opens(table, config, null, overlay));
            Assert.AreEqual("A=-, B=-, Blocked=10, Deadlocks=11, A=-", Opens(table, config, r => r.Table == events, overlay));
        }

        [TestMethod]
        public void NumbersCategoriesAndSlices_OpenTheirRows()
        {
            var table = Table(("ID", typeof(int)), ("Name", typeof(string)), ("Number", typeof(int)), ("GB", typeof(double)));
            table.Rows.Add(1, "Zebra", 300, 50);
            table.Rows.Add(2, "Apple", 100, 30);
            table.Rows.Add(3, DBNull.Value, 200, 20);

            Assert.AreEqual("GB=2, GB=3, GB=1", Opens(table, new ChartConfiguration { XColumn = "Number", MetricColumn = "GB", ChartType = ChartTypes.Scatter }));
            Assert.AreEqual("GB=2, GB=1", Opens(table, new ChartConfiguration { XColumn = "Name", MetricColumn = "GB", ChartType = ChartTypes.Column }), "In order of name");
            Assert.AreEqual("Zebra=1, Apple=2, (null)=3", Opens(table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB" }));
            Assert.AreEqual("Number=-, GB=-", Opens(table, new PieChartConfiguration { MetricColumns = new[] { "GB", "Number" } }), "A total of every row");
        }

        /// <summary>A slice of several rows is of none of them in particular, and one with no value for it isn't in it</summary>
        [TestMethod]
        public void Slices_OpenTheOneRowTheyAreOf()
        {
            var table = Table(("ID", typeof(int)), ("Name", typeof(string)), ("GB", typeof(double)));
            table.Rows.Add(1, "A", DBNull.Value);
            table.Rows.Add(2, "A", 50);
            table.Rows.Add(3, "B", 20);
            table.Rows.Add(4, "B", 10);
            table.Rows.Add(5, "C", 5);

            Assert.AreEqual("A=2, B=-, C=5", Opens(table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB" }));
            Assert.AreEqual("A=-, B=-, C=5", Opens(table, new PieChartConfiguration { CategoryColumn = "Name", CountRows = true }), "Every row is counted");
        }

        /// <summary>A procedure can return a message in place of its results</summary>
        [TestMethod]
        public void Layout_HasThePiesThatTheResultIsFor()
        {
            var results = Table(("Name", typeof(string)), ("Data", typeof(double)), ("Log", typeof(double)));
            var message = Table(("Message", typeof(string)));
            var layout = new ReportLayout
            {
                Charts =
                [
                    new ReportChartLayout { Title = "Columns", Pie = new PieChartConfiguration { MetricColumns = new[] { "Data", "Log" } } },
                    new ReportChartLayout { Title = "One column", Pie = new PieChartConfiguration { MetricColumns = new[] { "Data", "Another" } } },
                    new ReportChartLayout { Title = "Categories", Pie = new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "Data" } }
                ]
            };
            string Charts(DataTable table) => string.Join(", ", ReportChart.FromLayout(layout, new[] { table }, new ScheduledReportOptions(), From, From.AddDays(1)).Select(c => c.Title));

            Assert.AreEqual("Columns, One column, Categories", Charts(results));
            Assert.AreEqual("", Charts(message));
        }

        [TestMethod]
        public void Email_DoesNotNeedPoints()
        {
            var table = Table(("Name", typeof(string)), ("GB", typeof(double)));
            table.Rows.Add("SERVER1", 75);
            Assert.IsNull(new ReportChart("Test", table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB" }).Render(320, 320).Points);
        }
    }
}
