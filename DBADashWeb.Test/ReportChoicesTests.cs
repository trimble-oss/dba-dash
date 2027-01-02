using DBADashGUI.CustomReports;
using DBADashWeb.Reports;
using DBADashWeb.Tree;

namespace DBADashWeb.Test;

[TestClass]
public class ReportChoicesTests
{
    private readonly ReportChoices choices = new();
    private static readonly TreeNode Root = new("root", "Root", NodeKind.Root, []);
    private readonly TreeNode sql1 = Root.Add(new TreeNode("i1", "SQL1", NodeKind.Instance, []));
    private readonly TreeNode sql2 = Root.Add(new TreeNode("i2", "SQL2", NodeKind.Instance, []));

    private static ReportRequest Waits => new(WaitsReport.Report);
    private static ReportRequest Objects => new(ObjectExecutionReport.Report);

    private static void AreSame(ReportRequest expected, ReportRequest actual) =>
        CollectionAssert.AreEquivalent(expected.Values.ToList(), actual.Values.ToList());

    [TestMethod]
    public void AWait_IsStillChosenForAnotherInstance()
    {
        var chosen = Waits.With("@ChartWaitType", "LCK_M_X").With("@Baseline", "1440").With("@Measures", "WaitTimeMsPerSec").With("@BaselineLine", "Average");
        choices.Remember(sql1, chosen);
        AreSame(chosen, choices.Apply(sql1, Waits));
        AreSame(chosen, choices.Apply(sql2, Waits));
        AreSame(Objects, choices.Apply(sql1, Objects));
    }

    [TestMethod]
    public void AnObject_IsOnlyChosenForItsOwnNode()
    {
        var usual = Objects.With("@Baseline", "1440").With("@Measures", "AvgCPU");
        var chosen = usual.With("@ChartInstanceID", 1).With("@ChartObjectID", 5L);
        choices.Remember(sql1, chosen);
        AreSame(usual, choices.Apply(sql2, Objects));

        // It is still there after looking at another
        choices.Remember(sql2, usual);
        AreSame(chosen, choices.Apply(sql1, Objects));
    }

    [TestMethod]
    public void WhatIsNoLongerChosen_IsForgotten()
    {
        choices.Remember(sql1, Waits.With("@ChartWaitType", "LCK_M_X").With("@Baseline", "1440"));
        choices.Remember(sql1, Waits.With("@Baseline", "1440"));
        AreSame(Waits.With("@Baseline", "1440"), choices.Apply(sql1, Waits));
        choices.Remember(sql2, Waits);
        AreSame(Waits, choices.Apply(sql1, Waits));

        choices.Remember(sql1, Objects.With("@ChartInstanceID", 1).With("@ChartObjectID", 5L));
        choices.Remember(sql1, Objects);
        AreSame(Objects, choices.Apply(sql1, Objects));
    }

    [TestMethod]
    public void OnlyTheTabsOwnChoices_AreRemembered()
    {
        // The instances it was opened for would be wrong for another
        choices.Remember(sql1, Waits.With("@InstanceID", 1).With("@Baseline", "1440"));
        AreSame(Waits.With("@Baseline", "1440"), choices.Apply(sql2, Waits));

        // One object opened from somewhere else
        choices.Remember(sql1, ObjectExecutionReport.ForObject(5, "dbo.Test").With("@Baseline", "1440"));
        AreSame(Objects, choices.Apply(sql1, Objects));

        var other = new ReportRequest(new CustomReport { ReportName = "Other" }).With("@Baseline", "1440");
        choices.Remember(sql1, other);
        Assert.AreEqual(0, choices.Apply(sql1, new ReportRequest(other.Report)).Values.Count);
    }
}
