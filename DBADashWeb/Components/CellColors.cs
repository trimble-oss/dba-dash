using DBADashWeb.Reports;
using System.Drawing;

namespace DBADashWeb.Components;

/// <summary>
/// Names of the style sheet rules for the colours of cells.  A report can use any colour, and the page's security policy doesn't allow styles
/// in it, so the script adds a rule for each colour as it is first used.
/// </summary>
internal static class CellColors
{
    public static string Background(Color color) => $"b-{Hex(color)}";
    public static string Text(Color color) => $"f-{Hex(color)}";
    public static string Hex(Color color) => $"{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>The colours used by a run of a report</summary>
    public static HashSet<string> In(ReportRun run, IEnumerable<string> legend)
    {
        var colors = In(run.Results);
        colors.UnionWith(In(legend));
        return colors;
    }

    public static IEnumerable<string> In(IEnumerable<string> legend) => legend.Select(c => c.TrimStart('#').ToUpperInvariant()).Where(c => c.Length == 6 && c.All(char.IsAsciiHexDigit));

    public static HashSet<string> In(IEnumerable<RunResult> results)
    {
        var colors = new HashSet<string>();
        foreach (var result in results)
        {
            foreach (var column in result.Result.Columns.Concat(result.Result.HiddenColumns))
            {
                foreach (var row in result.Rows)
                {
                    if (column.GetStyle(row) is not { } style) continue;
                    colors.Add(Hex(style.BackColor));
                    colors.Add(Hex(style.ForeColor));
                }
            }
        }
        return colors;
    }
}
