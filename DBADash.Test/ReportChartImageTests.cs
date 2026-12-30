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

        [TestMethod]
        public void Email_DoesNotNeedPoints()
        {
            var table = Table(("Name", typeof(string)), ("GB", typeof(double)));
            table.Rows.Add("SERVER1", 75);
            Assert.IsNull(new ReportChart("Test", table, new PieChartConfiguration { CategoryColumn = "Name", ValueColumn = "GB" }).Render(320, 320).Points);
        }
    }
}
