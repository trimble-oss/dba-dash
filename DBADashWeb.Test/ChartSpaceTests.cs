using DBADash.Reports;
using DBADashWeb.Components;

namespace DBADashWeb.Test;

[TestClass]
public class ChartSpaceTests
{
    [TestMethod]
    [DataRow(1984, 1, false, 1968)] // 1970 without the border
    [DataRow(1984, 2, false, 972)]
    [DataRow(1984, 2, true, 1968)]
    public void ChartsFillTheirColumn(double width, int columns, bool isNarrow, int expected) =>
        Assert.AreEqual(expected, new ChartSpace(width, 1, isNarrow).ChartWidth(columns));

    [TestMethod]
    [DataRow(4, 0, 5, 5, 4, 4)] // Query Stats: one chart over a row of the rest
    [DataRow(4, 0, 4, 5, 3, 3)] // Without one of them
    [DataRow(4, 0, 3, 3, 3, 1)]
    [DataRow(3, 0, 5, 5, 3, 2)]
    [DataRow(1, 0, 3, 3, 1, 1)]
    [DataRow(0, 2, 5, 5, 3, 2)]
    [DataRow(0, 0, 3, 3, 2, 2)]
    [DataRow(0, 0, 1, 0, 1, 1)]
    [DataRow(0, 1, 9, 9, 4, 4)] // No more than 4 columns
    public void TheFirstChart_TakesTheSpareColumns(int columns, int rows, int shown, int all, int expectedColumns, int expectedSpan) =>
        Assert.AreEqual((expectedColumns, expectedSpan), ChartSpace.GetLayout(new ReportLayout { ChartColumns = columns, ChartRows = rows }, shown, all));

    [TestMethod]
    [DataRow(4, 1968)]
    [DataRow(2, 972)]
    public void AChart_FillsAllOfItsColumns(int span, int expected) => Assert.AreEqual(expected, new ChartSpace(1984, 1, false).ChartWidth(4, span));

    [TestMethod]
    [DataRow(4, false, 240)]
    [DataRow(2, false, 320)]
    [DataRow(4, true, 320)]
    public void Pies_AreSmallerInARow(int columns, bool isNarrow, int expected) => Assert.AreEqual(expected, new ChartSpace(1984, 1, isNarrow).PieSize(columns));

    [TestMethod]
    [DataRow(1)]
    [DataRow(1.25)]
    [DataRow(1.5)]
    [DataRow(1.75)]
    [DataRow(2)]
    public void Images_AreWholePixelsOfTheScreen(double ratio)
    {
        var space = new ChartSpace(1111, ratio, false);
        var pixels = space.ChartWidth(2) * space.Scale(space.ChartWidth(2));
        Assert.AreEqual(Math.Round(pixels), pixels);
        Assert.AreEqual(ratio, space.Scale(space.ChartWidth(2)));
    }

    [TestMethod]
    [DataRow(1e9, 1e9)]
    [DataRow(-1, -1)]
    [DataRow(double.NaN, double.NaN)]
    [DataRow(double.PositiveInfinity, double.PositiveInfinity)]
    public void ABrowser_CannotAskForAnImageOfAnySize(double width, double ratio)
    {
        var space = new ChartSpace(width, ratio, false);
        var chart = space.ChartWidth(1);
        Assert.IsTrue(chart is >= 200 and <= 4000, $"{chart}");
        Assert.IsTrue(chart * space.Scale(chart) is >= 200 and <= 8000);
    }
}
