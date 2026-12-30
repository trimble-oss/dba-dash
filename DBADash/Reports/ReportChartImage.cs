using System.Collections.Generic;

namespace DBADash.Reports
{
    /// <summary>A series or slice of a chart.  Share is the fraction of the pie, and Value the size of the slice if the chart shows it</summary>
    public record ReportChartLegendItem(string Name, string HtmlColor, double? Share, string Value = null);

    /// <summary>A chart as an image, and its legend to show as text.  Points is null unless asked for</summary>
    public record ReportChartImage(byte[] Png, List<ReportChartLegendItem> Legend, ReportChartPoints Points);

    /// <summary>
    /// What is where on a chart's image, for tooltips.  Positions are in pixels of the size the chart was asked for.  Names and Colors are of the
    /// series or slices, which the rest refer to by index.
    /// </summary>
    public record ReportChartPoints(int Width, int Height, List<string> Names, List<string> Colors, List<ReportChartPointGroup> Groups, ReportChartPie Pie);

    /// <summary>The points at one place on the X axis</summary>
    public record ReportChartPointGroup(double X, string Label, List<ReportChartPoint> Points);

    /// <param name="Top">Of the point, or its part of a stack</param>
    /// <param name="Bottom">The same as Top if it is only a point</param>
    public record ReportChartPoint(int Series, string Value, double Top, double Bottom);

    public record ReportChartPie(double CenterX, double CenterY, double InnerRadius, double Radius, List<ReportChartSlice> Slices);

    /// <summary>Start and End are degrees clockwise from the right</summary>
    public record ReportChartSlice(int Series, string Value, double Start, double End);
}
