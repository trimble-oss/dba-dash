using SkiaSharp;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DBADashWeb.Viewers;

/// <summary>
/// A plan or a deadlock as the Windows app's renderer draws it, in SVG.  The page shows it as an image, so nothing in it can run, and it is sharp
/// at any zoom.
/// </summary>
/// <param name="CentreY">What to have in the middle to begin with, if it is taller than there is room for</param>
public sealed partial record GraphImage(byte[] Svg, double Width, double Height, double CentreY)
{
    /// <summary>The most XML to open.  Reading it takes many times as much memory, which everyone using the app shares</summary>
    public const int MaxXml = 20_000_000;

    internal static GraphImage Draw(double width, double height, double centreY, Action<SKCanvas> draw)
    {
        (width, height) = (Math.Ceiling(Math.Max(width, 1)), Math.Ceiling(Math.Max(height, 1)));
        using var stream = new MemoryStream();
        using (var canvas = SKSvgCanvas.Create(SKRect.Create((float)width, (float)height), stream)) draw(canvas);
        var svg = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        return new GraphImage(Encoding.UTF8.GetBytes(Shorten(svg)), width, height, centreY);
    }

    /// <summary>
    /// Rounds positions to hundredths, which can't be seen.  It halves the size, as every rounded corner is written out as a long path.
    /// </summary>
    private static string Shorten(string svg) =>
        Positions().Replace(svg, positions => Decimals().Replace(positions.Value, number => Math.Round(double.Parse(number.Value, CultureInfo.InvariantCulture), 2).ToString(CultureInfo.InvariantCulture)));

    [GeneratedRegex("""(?<= (?:d|x|y)=")[^"<]*""")]
    private static partial Regex Positions();

    [GeneratedRegex(@"-?\d*\.\d{3,}(?!\d|e)")]
    private static partial Regex Decimals();
}

/// <summary>What to say about the place pointed at</summary>
/// <param name="Bounds">Where it is about, so the page needn't ask again until the pointer leaves it: left, top, right and bottom.  Null for only where it was asked about</param>
public sealed record GraphTip(string Title, string? Subtitle, IReadOnlyList<GraphTipRow> Rows, string? Description, double[]? Bounds);

/// <param name="Level">"critical", "warning", "strong" or null</param>
public sealed record GraphTipRow(string Label, string Value, string? Level);

/// <summary>Something <see cref="Components.GraphView"/> can show.  It is only used by one thing at a time.</summary>
public interface IGraph
{
    GraphImage Draw(bool dark);
    GraphTip? Tip(double x, double y);
}

/// <summary>Drawing uses all of a processor, so only some of them are given to it.</summary>
internal static class DrawingQueue
{
    private static readonly SemaphoreSlim Places = new(Math.Max(1, Environment.ProcessorCount / 4));

    public static async Task<T> RunAsync<T>(Func<T> draw, CancellationToken token)
    {
        await Places.WaitAsync(token);
        try
        {
            return await Task.Run(draw, token);
        }
        finally
        {
            Places.Release();
        }
    }
}
