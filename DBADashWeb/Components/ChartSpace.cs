using DBADash.Reports;
using DBADashGUI.Charts;

namespace DBADashWeb.Components;

/// <summary>What there is to draw a report's charts in.  It comes from the browser, so isn't to be trusted</summary>
/// <param name="Width">Of the report, in the page's pixels</param>
/// <param name="PixelRatio">The screen's pixels for each of the page's</param>
/// <param name="IsNarrow">The style sheet has the charts in one column</param>
public sealed record ChartSpace(double Width, double PixelRatio, bool IsNarrow)
{
    public const int Height = 320;

    /// <summary>For when the browser can't be asked</summary>
    public static readonly ChartSpace Default = new(1240, 1, false);

    private const int Gap = 8; // .charts
    private const int Border = 14; // .charts figure: padding and border, both sides
    private const int MinWidth = 200;
    private const int MaxWidth = 4000;
    private const int MaxImageWidth = 8000;

    private const int MaxColumns = 4; // .columns-4

    /// <summary>
    /// The columns to lay charts out in, and how many of them the first chart has: it takes what the others leave of a full last row, as in the
    /// Windows app
    /// </summary>
    /// <param name="shown">The charts there are</param>
    /// <param name="all">The charts of the report, with any that are left out.  There is a column fewer for each of those</param>
    public static (int Columns, int FirstSpan) GetLayout(ReportLayout layout, int shown, int all)
    {
        var wanted = layout.ChartColumns > 0 ? Math.Max(1, layout.ChartColumns - Math.Max(0, all - shown)) : layout.ChartRows > 0 ? 0 : 2;
        var (_, columns) = ChartBuilder.CalculateLayout(shown, layout.ChartRows, wanted);
        (var rows, columns) = ChartBuilder.CalculateLayout(shown, null, Math.Min(columns, MaxColumns));
        return (columns, Math.Min(columns, 1 + rows * columns - shown));
    }

    /// <summary>The width of a chart, so that it fills its columns without being stretched</summary>
    /// <param name="span">How many of the columns it has</param>
    public int ChartWidth(int columns, int span = 1)
    {
        if (IsNarrow) columns = span = 1;
        var width = (Width - Gap * (columns - 1)) / columns * span + Gap * (span - 1) - Border;
        // A multiple of 4 is a whole number of the screen's pixels at 125%, 150% and 175%
        return double.IsFinite(width) ? (int)Math.Clamp(width, MinWidth, MaxWidth) / 4 * 4 : MinWidth;
    }

    /// <summary>The width and height of a pie.  It is smaller with 3 or more in a row, where the style sheet has its legend under it</summary>
    public int PieSize(int columns) => IsNarrow || columns < 3 ? Height : 240;

    public double Scale(int chartWidth) => double.IsFinite(PixelRatio) ? Math.Min(Math.Clamp(PixelRatio, 1, 4), (double)MaxImageWidth / chartWidth) : 1;
}
