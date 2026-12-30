using DBADashWeb.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

[TestClass]
public class DefinitionDiffTests
{
    private static string Lines(int count, int changed) => string.Join("\r\n", Enumerable.Range(1, count).Select(i => i == changed ? "changed" : $"line {i}"));

    [TestMethod]
    public void Compare_ShowsWhatIsNearAChange()
    {
        var all = DefinitionDiff.Compare(Lines(30, 0), Lines(30, 15), false);
        Assert.AreEqual(31, all.Count);
        CollectionAssert.AreEqual(new[] { "line 15", "changed" }, all.Where(l => l.Kind is DiffKind.Removed or DiffKind.Added).Select(l => l.Text).ToList());

        var near = DefinitionDiff.Compare(Lines(30, 0), Lines(30, 15), true);
        CollectionAssert.AreEqual(new[] { "11 lines the same", "12 lines the same" }, near.Where(l => l.Kind == DiffKind.Skipped).Select(l => l.Text).ToList());
        Assert.AreEqual(2 + 6 + 2, near.Count);
        // One line isn't worth leaving out
        Assert.AreEqual("line 1", DefinitionDiff.Compare(Lines(5, 0), Lines(5, 5), true)[0].Text);
    }

    [TestMethod]
    public void Compare_IndentationIsAChange() => Assert.IsTrue(DefinitionDiff.Compare("a", "  a", true).Any(l => l.Kind == DiffKind.Added));

    [TestMethod]
    public void Compare_HasALimit()
    {
        var lines = DefinitionDiff.Compare(string.Empty, Lines(DefinitionDiff.MaxLines + 50, 0), false);
        Assert.AreEqual(DefinitionDiff.MaxLines + 1, lines.Count);
        Assert.AreEqual(DiffKind.Skipped, lines[^1].Kind);
    }
}
