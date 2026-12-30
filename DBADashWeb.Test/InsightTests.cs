using DBADash.PerformanceInsights;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Tree;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

[TestClass]
public class InsightTests
{
    private static PerformanceInsightItem Item(string text, InsightLevel level = InsightLevel.Info, bool isSummary = false) => new() { Text = text, Level = level, IsSummary = isSummary };

    [TestMethod]
    public void Links_AreTakenOutOfTheText()
    {
        var item = Item("Blocked by [60](action:open-60). See [the docs](https://dbadash.com/docs/)!");
        item.Links.Add(new InsightLink { Key = "open-60", SessionID = 60 });

        CollectionAssert.AreEqual(new InsightPart[] { new("Blocked by "), new("60", Link: item.Links[0]), new(". See "), new("the docs", "https://dbadash.com/docs/"), new("!") }, InsightCards.Parts(item).ToArray());
        Assert.AreEqual("Nothing <b>to</b> open", InsightCards.Parts(Item("Nothing <b>to</b> open")).Single().Text);
        Assert.AreEqual(0, InsightCards.Parts(Item("")).Count);
    }

    /// <summary>Text can come from an instance, so only a web page is a link</summary>
    [TestMethod]
    [DataRow("javascript:alert(1)")]
    [DataRow("data:text/html,x")]
    [DataRow("file:///c:/x")]
    [DataRow("action:unknown")]
    public void Links_ThatCantBeFollowedAreText(string address)
    {
        var part = InsightCards.Parts(Item($"[Fix it]({address})"))[0];

        Assert.AreEqual(new InsightPart("Fix it"), part);
    }

    [TestMethod]
    public void Heading_CountsAllButTheSummary()
    {
        Assert.AreEqual("Insights", InsightCards.Heading([Item("", isSummary: true)]));
        Assert.AreEqual("Insights: 1 critical, 2 warnings, 1 note", InsightCards.Heading([Item("", InsightLevel.Critical), Item("", InsightLevel.Warning), Item("", InsightLevel.Warning), Item(""), Item("", isSummary: true)]));
    }
}

public partial class RepositorySqlTests
{
    [TestMethod]
    public async Task Insights_OnASnapshotOpenItsSessionsAndFilterIt()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var instance = page.Node("SQL1");
        var snapshot = (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {ids["SQL1"]}").Rows[0][0];
        var run = await page.RunAsync(TabReports.RunningQueries(ids["SQL1"], snapshot, null), instance);

        var blocking = run.Insights[0];
        Assert.AreEqual(InsightLevel.Critical, blocking.Level, blocking.Text);
        StringAssert.Contains(run.Insights[^1].Text, "3 sessions captured");

        var blocked = (LinkTarget.Report)ReportLinks.Open(blocking.Links.Single(l => l.Key == SnapshotInsights.BlockedQueries), run)!;
        var filtered = await page.RunAsync(blocked.Request, instance);
        CollectionAssert.AreEquivalent(new[] { 61, 62 }, filtered.Results[0].Rows.Select(r => Convert.ToInt32(r["session_id"])).ToList());
        Assert.AreEqual(run.Insights.Count, filtered.Insights.Count, "They are still for the whole snapshot");

        // The blocker, from the card and from the grid
        var root = (LinkTarget.Report)ReportLinks.Open(blocking.Links.Single(l => l.SessionID == 60), run)!;
        var row = run.Results[0].Rows.Single(r => Convert.ToInt32(r["session_id"]) == 61);
        var reader = (LinkTarget.Report)ReportLinks.Open(run.Results[0].Links["session_id"], "session_id", row, run, page.Catalogue)!;
        Assert.AreEqual(snapshot, reader.Request.Values["@SnapshotDate"]);

        var blocker = await page.RunAsync(root.Request, instance);
        Assert.AreEqual(1, blocker.Results[0].Rows.Count);
        StringAssert.Contains(blocker.Insights[0].Text, "blocking 2 queries");
        Assert.IsFalse(blocker.Results[0].Links.ContainsKey("session_id"), "It would open what is shown");

        var session = await page.RunAsync(reader.Request, instance);
        StringAssert.Contains(session.Insights[0].Text, "blocked by session [60]");
        Assert.AreEqual(root.Request.Values["@SessionID"], ((LinkTarget.Report)ReportLinks.Open(session.Insights[0].Links.Single(), session)!).Request.Values["@SessionID"]);
    }

    [TestMethod]
    public async Task Insights_OnPerformanceAreReadApartFromTheCharts()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var instance = page.Node("SQL1");
        var request = TabReports.For("Performance", instance, page.Catalogue)[0];
        Assert.AreEqual(0, (await page.RunAsync(request, instance)).Insights.Count, "Not something the charts wait for");

        var run = await page.RunAsync(request, instance);
        var insights = (await page.Runner.GetExtrasAsync(request, page.Scope(instance), default)).Insights;
        Assert.IsTrue(insights.Count > 0);
        Assert.IsFalse(insights.Any(i => i.Text.Contains("Couldn't read") || i.Text.Contains("couldn't be loaded")), string.Join("\n", insights.Select(i => i.Text)));
        foreach (var link in insights.SelectMany(i => i.Links).Where(l => l.Tab != null)) Assert.IsInstanceOfType<LinkTarget.Node>(ReportLinks.Open(link, run), link.Tab);
    }

    /// <summary>The charts that have a baseline in the Windows app have it here, where there are weeks to compare to</summary>
    [TestMethod]
    public async Task Baselines_AreAddedToThePerformanceCharts()
    {
        Execute($"""
            INSERT INTO dbo.CPU_60MIN(InstanceID,EventTime,SumSQLProcessCPU,SumSystemIdleCPU,SampleCount,MaxSQLProcessCPU,MaxOtherProcessCPU,MaxTotalCPU)
            SELECT {ids["SQL3"]}, DATEADD(hh,-H.h,DATEADD(wk,-W.w,DATEADD(hh,DATEDIFF(hh,0,GETUTCDATE()),0))), 60*20, 60*75, 60, 25, 5, 30
            FROM (VALUES(1),(2),(3),(4)) W(w) CROSS JOIN (VALUES(-1),(0),(1),(2)) H(h);
            """);
        try
        {
            var page = await OpenAsync(ByInstance("SQL3"));
            var instance = page.Node("SQL3");
            var request = TabReports.For("Performance", instance, page.Catalogue)[0];
            var run = await page.RunAsync(request, instance);
            Assert.IsNull(run.Charts[0].Overlays, "Not something the charts wait for");

            var charts = (await page.Runner.GetExtrasAsync(request, page.Scope(instance), default)).AddBaseline!(run.Charts);
            Assert.AreEqual(run.Charts.Count, charts.Count);
            var line = charts[0].Overlays.Single();
            Assert.IsTrue(line.Table.Rows.Cast<DataRow>().All(r => (double)r["Baseline"] == 25), "SQL Server and other");
            CollectionAssert.AreEqual(new[] { "CPU", "Waits", "IO", "Blocking" }, run.Charts.Where(c => c.Baseline != null).Select(c => c.Title).ToArray());
            Assert.AreSame(run.Charts[1], charts[1], "There are no weeks of waits");

            // The instance's total isn't a baseline for one of its databases
            var database = All(page.Root).First(n => n.Kind == NodeKind.Database); // Only of SQL3
            var ofDatabase = await page.RunAsync(TabReports.For("Performance", database, page.Catalogue)[0], database);
            Assert.IsNull(ofDatabase.Charts.Single(c => c.Title == "IO").Baseline);
        }
        finally
        {
            Execute($"DELETE dbo.CPU_60MIN WHERE InstanceID = {ids["SQL3"]}");
        }
    }

    /// <summary>Every tab the cards can open is one that an instance has</summary>
    [TestMethod]
    public void Insights_TabsAreOnTheWeb()
    {
        foreach (var tab in new[] { "RunningQueries", "Waits", "Jobs", "JobTimeline" }) Assert.IsTrue(ReportLinks.TabNames.ContainsKey(Enum.Parse<DBADashGUI.Tabs>(tab)), tab);
    }

    [TestMethod]
    public async Task Insights_AreOnlyForInstancesTheyCanSee()
    {
        var everyone = await OpenAsync(Everything());
        var other = everyone.Node("SQL1 looks like this"); // SQL2
        var restricted = await OpenAsync(ByInstance("SQL1"));

        await Assert.ThrowsAsync<Security.InstanceAccessException>(() => restricted.Runner.GetExtrasAsync(TabReports.For("Performance", other, everyone.Catalogue)[0], everyone.Scope(other), default));
        var read = false;
        await Assert.ThrowsAsync<Security.InstanceAccessException>(() => restricted.Repository.ReadInstanceAsync(ids["SQL2"], (_, _) => read = true, default));
        Assert.IsFalse(read);
    }

    /// <summary>They are as the person's own database user, and stop when something else is opened</summary>
    [TestMethod]
    public async Task ReadInstance_IsAsThePersonAndCanBeStopped()
    {
        var repository = RepositoryFor(Everything());
        Assert.AreEqual("web_read", await repository.ReadInstanceAsync(ids["SQL1"], (connection, _) =>
        {
            using var command = new SqlCommand("SELECT USER_NAME()", connection);
            return (string)command.ExecuteScalar();
        }, default));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<OperationCanceledException>(() => repository.ReadInstanceAsync(ids["SQL1"], (connection, token) =>
        {
            using var command = new SqlCommand("WAITFOR DELAY '00:00:20'", connection);
            using var cancel = token.Register(command.Cancel);
            return command.ExecuteNonQuery();
        }, stop.Token));
    }
}
