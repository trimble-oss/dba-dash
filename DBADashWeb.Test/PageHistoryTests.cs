using DBADashGUI.CustomReports;
using DBADashWeb.Reports;

namespace DBADashWeb.Test;

[TestClass]
public class PageHistoryTests
{
    private static ReportStep Step(string name, LinkTarget? viewer = null) => new(new ReportRequest(new CustomReport { ReportName = name }), viewer);

    [TestMethod]
    public void BackAndForward_ShowWhatWasOpen()
    {
        var history = new PageHistory();
        var (start, drilled) = (Step("Start"), Step("Drilled"));
        Assert.IsNull(history.BackTo("A"));
        history.Replace("A", start);
        var key = history.Push("A", "Start", drilled);
        Assert.AreSame(start, history.For("A"), "Until the browser is there");
        Assert.IsTrue(history.IsMoving);

        history.Open(key);
        Assert.IsFalse(history.IsMoving);
        Assert.AreSame(drilled, history.For("A"));
        Assert.AreEqual("Start", history.BackTo("A"));

        history.Open(null);
        Assert.AreSame(start, history.For("A"), "With what was chosen in it");
        Assert.IsNull(history.BackTo("A"));

        history.Open(key);
        Assert.AreSame(drilled, history.For("A"));
    }

    /// <summary>Back is for the last thing opened, so only the report it was opened from offers it</summary>
    [TestMethod]
    public void ReportsOfATab_KeepTheirOwn()
    {
        var history = new PageHistory();
        history.Open(history.Push("A", "Start", Step("A1")));
        var first = history.Current;
        history.Open(history.Push("B", "Other", Step("B1")));
        Assert.AreEqual("A1", history.For("A")!.Request!.Name);
        Assert.AreEqual("B1", history.For("B")!.Request!.Name);
        Assert.IsNull(history.BackTo("A"));
        Assert.AreEqual("Other", history.BackTo("B"));

        history.Open(first);
        Assert.IsNull(history.For("B"));
        Assert.AreEqual("Start", history.BackTo("A"));
    }

    [TestMethod]
    public void UnknownEntries_StartAgain()
    {
        var history = new PageHistory();
        Assert.IsFalse(history.Has("from before the page was loaded again"));
        history.Open("from before the page was loaded again");
        Assert.IsNull(history.For("A"));
        Assert.IsTrue(history.Has(history.Current));
    }

    [TestMethod]
    public void Viewers_AreOnlyKeptWhileOpen()
    {
        var history = new PageHistory();
        var step = Step("Start", new LinkTarget.Text("Title", "Text"));
        history.Open(history.Push("A", "Start", step));
        var key = history.Current;
        Assert.IsNotNull(history.For("A")!.Viewer);
        history.Open(null);
        history.Open(key);
        Assert.IsNull(history.For("A")!.Viewer);
        Assert.AreSame(step.Request, history.For("A")!.Request);
    }

    [TestMethod]
    public void OldestEntries_AreForgotten()
    {
        var history = new PageHistory();
        for (var i = 0; i < PageHistory.MaxEntries * 2; i++) history.Open(history.Push("A", "Start", Step($"A{i}")));
        Assert.IsFalse(history.Has(null));
        Assert.AreEqual($"A{PageHistory.MaxEntries * 2 - 1}", history.For("A")!.Request!.Name);

        // However many are opened from one that is shown, it stays
        var shown = history.Current;
        for (var i = 0; i < PageHistory.MaxEntries * 2; i++) history.Push("A", "Start", Step("B"));
        Assert.IsTrue(history.Has(shown));
    }
}
