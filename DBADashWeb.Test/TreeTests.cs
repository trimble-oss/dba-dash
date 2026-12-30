using DBADashWeb.Reports;
using DBADashWeb.Tree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

[TestClass]
public class TreeTests
{
    private static readonly InstanceRow Sql1 = new(1, "SQL1", "SQL1", false) { TagGroups = ["Prod/EU"], HasLatchStats = true };
    private static readonly InstanceRow Sql2 = new(2, "SQL2", "SQL2", false) { TagGroups = ["Test"] };
    private static readonly InstanceRow Azure1 = new(3, "az", "az|DB1", true) { DatabaseID = 31, DatabaseName = "DB1", ElasticPool = "Pool1", TagGroups = ["Prod/EU"] };
    private static readonly InstanceRow Azure2 = new(4, "az", "az|DB2", true) { DatabaseID = 41, DatabaseName = "DB2", TagGroups = ["Test"] };

    private static Task Load(TreeNode node)
    {
        TreeBuilder.AddDatabases(node, [(5, "master", ""), (6, "Sales", "Offline")]);
        return Task.CompletedTask;
    }

    [TestMethod]
    public void Tree_IsInTheWindowsAppsOrder()
    {
        var root = TreeBuilder.Build("DBADashDB", [Sql1, Azure1, Azure2, Sql2], []);

        CollectionAssert.AreEqual(new[] { "Configuration", "Checks", "HA/DR", "Storage", "Jobs", "SQL1", "az", "SQL2" }, root.Children.Select(c => c.Text).ToList());
        CollectionAssert.AreEqual(new[] { "Configuration", "Checks", "HA/DR", "Storage", "Databases", "Jobs" }, root.Children[5].Children.Select(c => c.Text).ToList());
        CollectionAssert.AreEqual(new[] { "Configuration", "Checks", "Tags", "Storage", "Pool1", "DB1", "DB2" }, root.Children[6].Children.Select(c => c.Text).ToList());
    }

    [TestMethod]
    public void Groups_OnlyHaveTheirOwnInstances()
    {
        var root = TreeBuilder.Build("DBADashDB", [Sql1, Azure1, Azure2, Sql2], ["Role"]);
        var prod = root.Children.Single(c => c.Text == "Role: Prod/EU");

        CollectionAssert.AreEquivalent(new[] { 1, 3 }, prod.Instances.Select(i => i.InstanceID).ToList());
        CollectionAssert.AreEquivalent(new[] { 3 }, prod.Children.Single(c => c.Kind == NodeKind.AzureServer).Instances.Select(i => i.InstanceID).ToList());
        Assert.AreEqual(4, root.Instances.Count);
    }

    [TestMethod]
    public async Task Links_FindTheirNode()
    {
        var root = TreeBuilder.Build("DBADashDB", [Sql1, Sql2], ["Role"]);
        var folder = root.Children.Single(c => c.Text == "Role: Prod/EU").Children.Single(c => c.Kind == NodeKind.Instance).Children.Single(c => c.Kind == NodeKind.DatabasesFolder);
        await Load(folder);
        var sales = folder.Children.Single(c => c.Kind == NodeKind.Database);
        Assert.AreEqual("Sales (Offline)", sales.Text);

        Assert.AreEqual(sales.Path, (await TreeBuilder.FindAsync(TreeBuilder.Build("X", [Sql1, Sql2], ["Role"]), sales.Path, Load))!.Path);
        Assert.AreEqual("i1/databases/db6", (await TreeBuilder.FindAsync(TreeBuilder.Build("X", [Sql1, Sql2], []), sales.Path, Load))!.Path, "Grouping turned off");
        Assert.IsNull(await TreeBuilder.FindAsync(TreeBuilder.Build("X", [Sql2], []), sales.Path, Load), "An instance that can't be seen");
    }

    [TestMethod]
    public void Tabs_DependOnTheNode()
    {
        var root = TreeBuilder.Build("DBADashDB", [Sql1, Sql2], []);
        var (sql1, sql2) = (root.Children.Single(c => c.Text == "SQL1"), root.Children.Single(c => c.Text == "SQL2"));

        CollectionAssert.AreEqual(new[] { "Summary", "Alerts", "Performance Summary", "Slow Queries", "Running Queries" }, TabRules.For(root, false).ToList());
        CollectionAssert.Contains(TabRules.For(sql1, false).ToList(), "Latches");
        CollectionAssert.DoesNotContain(TabRules.For(sql2, false).ToList(), "Latches");
        var checks = sql1.Children.Single(c => c.Kind == NodeKind.Checks);
        CollectionAssert.Contains(TabRules.For(checks, true).ToList(), "Security");
        CollectionAssert.DoesNotContain(TabRules.For(checks, false).ToList(), "Security");
    }

    [TestMethod]
    public void QueryStoreTabs_AreForInstancesThatCanBeRead()
    {
        static bool HasTabs(InstanceRow row) => TabRules.For(TreeBuilder.Build("DBADashDB", [row], []).Children.Single(c => c.Kind == NodeKind.Instance), false).Contains(QueryStoreReports.TopQueriesTab);

        Assert.IsTrue(HasTabs(Sql1 with { CanRead = true, MajorVersion = 13 }));
        Assert.IsFalse(HasTabs(Sql1 with { CanRead = true, MajorVersion = 12 }), "It has no Query Store");
        Assert.IsFalse(HasTabs(Sql1 with { MajorVersion = 16 }));
    }

    [TestMethod]
    public void CustomDates_AreInTheChosenTimeZone()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var range = DateRangeSelection.Between(new DateTime(2026, 7, 1, 9, 0, 0), new DateTime(2026, 7, 1, 10, 0, 0), newYork)!;

        Assert.AreEqual(new DateTime(2026, 7, 1, 13, 0, 0), range.At(DateTime.UtcNow).FromUtc);
        Assert.IsNull(DateRangeSelection.Between(new DateTime(2026, 7, 2), new DateTime(2026, 7, 1), newYork));
        Assert.IsNotNull(DateRangeSelection.Between(new DateTime(2026, 3, 8, 2, 30, 0), new DateTime(2026, 3, 9), newYork), "A time the clocks skipped");
    }
}
