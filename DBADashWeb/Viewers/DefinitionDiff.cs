using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace DBADashWeb.Viewers;

public enum DiffKind { Same, Added, Removed, Skipped }

/// <param name="Text">The line, or how many were left out for <see cref="DiffKind.Skipped"/></param>
public sealed record DiffLine(DiffKind Kind, string Text);

/// <summary>What changed between two definitions of an object, line by line</summary>
public static class DefinitionDiff
{
    /// <summary>The lines shown around each change</summary>
    private const int Context = 3;

    /// <summary>More than anyone would read, and few enough for the page</summary>
    internal const int MaxLines = 5000;

    /// <param name="onlyChanges">Leave out what is the same, except for a few lines around each change</param>
    public static List<DiffLine> Compare(string before, string after, bool onlyChanges)
    {
        var lines = InlineDiffBuilder.Diff(before, after, ignoreWhiteSpace: false).Lines
            .Select(l => new DiffLine(l.Type switch { ChangeType.Inserted => DiffKind.Added, ChangeType.Deleted => DiffKind.Removed, _ => DiffKind.Same }, l.Text ?? string.Empty)).ToList();
        if (onlyChanges) lines = NearChanges(lines);
        if (lines.Count <= MaxLines) return lines;
        var rest = lines.Count - MaxLines;
        return [.. lines.Take(MaxLines), new DiffLine(DiffKind.Skipped, $"{rest:N0} more lines")];
    }

    private static List<DiffLine> NearChanges(List<DiffLine> lines)
    {
        var near = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Kind == DiffKind.Same) continue;
            for (var j = Math.Max(0, i - Context); j <= Math.Min(lines.Count - 1, i + Context); j++) near[j] = true;
        }
        var shown = new List<DiffLine>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (near[i])
            {
                shown.Add(lines[i]);
                continue;
            }
            var start = i;
            while (i + 1 < lines.Count && !near[i + 1]) i++;
            shown.Add(i == start ? lines[i] : new DiffLine(DiffKind.Skipped, $"{i - start + 1:N0} lines the same"));
        }
        return shown;
    }
}
