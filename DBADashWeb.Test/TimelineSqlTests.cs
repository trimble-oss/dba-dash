using DBADash.Timeline;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The timelines, with the jobs in ReportData.sql</summary>
public partial class RepositorySqlTests
{
    private const string FailingJob = "22222222-2222-2222-2222-222222222222";

    private static JobTimelineSource Open(Repository repository, List<string>? errors = null) => new(new TimelineQueries(repository), TestAccess.Queue(), ex =>
    {
        errors?.Add(ex.Message);
        return ex.Message;
    });

    private static ReportScope TimelineScope(ReportPage page, string node) => page.Scope(page.Node(node)) with { ToUtc = DateTime.UtcNow, FromUtc = DateTime.UtcNow.AddHours(-2) };

    private static List<TimelineBar> Bars(TimelineDrawing drawing)
    {
        var bars = new List<TimelineBar>();
        drawing.View.SelectBar(b => { bars.Add(b); return false; });
        return bars;
    }

    [TestMethod]
    public async Task JobTimeline_HasTheRunsOfAnInstance()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var errors = new List<string>();
        await using var source = Open(page.Repository, errors);
        await source.Drawing.ResizeAsync(1200, 600, 1);
        source.ShowCpu = true;
        source.Steps = true;
        var scope = TimelineScope(page, "SQL1");
        await source.LoadAsync(scope);

        Assert.AreEqual(0, errors.Count, string.Join("\n", errors));
        Assert.IsFalse(source.IsMultiInstance);
        Assert.AreEqual("SQL1", source.Drawing.View.Title);
        var bars = Bars(source.Drawing);
        Assert.AreEqual(2, bars.Select(b => b.JobId).Distinct().Count());
        CollectionAssert.AreEquivalent(new[] { 0, 1, 2 }, bars.Select(b => b.StepId).Distinct().ToList());
        // In their time zone
        var utc = (DateTime)Query($"SELECT MAX(RunDateTime) FROM dbo.JobHistory WHERE InstanceID = {ids["SQL1"]}").Rows[0][0];
        Assert.AreEqual(utc.AddHours(9), bars.Max(b => b.Start));
        var middle = utc.AddHours(9).AddSeconds(20);
        Assert.IsNotNull(source.Drawing.View.RunningText(middle));
        Assert.IsNotNull(source.Drawing.View.CpuText(middle));
        CollectionAssert.AreEqual(new[] { "Maintenance" }, await source.CategoriesAsync(scope));

        // Zoomed in, and with what only the repository can leave out
        await source.Drawing.ChangeAsync(view => view.ZoomToBar(bars.MaxBy(b => b.Start)!));
        await source.LoadViewAsync();
        Assert.IsTrue(Bars(source.Drawing).Count > 0);
        source.Filters = new JobRunFilters(null, null, 0, true);
        await source.LoadAsync(scope);
        Assert.IsTrue(Bars(source.Drawing).All(b => b.Status == RunStatus.Failed && b.JobId == new Guid(FailingJob)));
        source.Filters = new JobRunFilters("Other", null, 0, false);
        await source.LoadAsync(scope);
        Assert.AreEqual(0, Bars(source.Drawing).Count);
        Assert.AreEqual(0, errors.Count, string.Join("\n", errors));
    }

    [TestMethod]
    public async Task JobTimeline_HasOnlyTheInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1", "SQL2"));
        var errors = new List<string>();
        await using var source = Open(page.Repository, errors);
        await source.Drawing.ResizeAsync(1200, 600, 1);
        await source.LoadAsync(TimelineScope(page, "Jobs"));

        Assert.IsTrue(source.IsMultiInstance);
        Assert.AreEqual("2 instances", source.Drawing.View.Title);
        CollectionAssert.AreEquivalent(new[] { ids["SQL1"], ids["SQL2"] }, Bars(source.Drawing).Select(b => b.InstanceId).Distinct().ToList());

        await source.Drawing.ChangeAsync(view => view.SetAllCollapsed(false));
        for (var i = 0; i < 100 && Bars(source.Drawing).Where(b => !b.IsSummary).Select(b => b.InstanceId).Distinct().Count() < 2; i++) await Task.Delay(100);
        Assert.IsTrue(Bars(source.Drawing).Any(b => b.JobName == "Nightly backup on SQL2"));
        Assert.AreEqual(0, errors.Count, string.Join("\n", errors));
    }

    [TestMethod]
    public async Task Timelines_AreRefusedForOtherInstances()
    {
        var queries = new TimelineQueries(RepositoryFor(ByInstance("SQL1", "az|DB1")));
        var (from, to, filters) = (DateTime.UtcNow.AddHours(-2), DateTime.UtcNow, new JobRunFilters(null, null, 0, false));
        int[] both = [ids["SQL1"], ids["SQL2"]];

        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.JobsAsync(ids["SQL2"], from, to, filters, false, true, 0, 0, TimeZoneInfo.Utc, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.SummaryAsync(both, from, to, filters, 0, TimeZoneInfo.Utc, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.ConcurrencyAsync(both, from, to, filters, 60, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.CategoriesAsync(both, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.CpuAsync(ids["SQL2"], from, to, 1, TimeZoneInfo.Utc, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.BusyHoursAsync(ids["SQL2"], from, to, TimeZoneInfo.Utc, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.ElasticJobsAsync(ids["az|DB2"], from, to, false, false, 1, TimeZoneInfo.Utc, default));
        await Assert.ThrowsAsync<InstanceAccessException>(() => queries.ExecutionAsync(new JobExecutionKey(ids["SQL2"], new Guid(FailingJob), "x", 1, null), TimeZoneInfo.Utc, default));
    }

    [TestMethod]
    public async Task JobExecution_HasItsStepsAndNeighbours()
    {
        // Its history has an ID that is the same on every instance, as have its jobs
        Execute($"UPDATE dbo.JobHistory SET message = 'Only on SQL2' WHERE InstanceID = {ids["SQL2"]} AND job_id = '{FailingJob}'");
        var history = (int)Query($"SELECT instance_id FROM dbo.JobHistory WHERE InstanceID = {ids["SQL1"]} AND job_id = '{FailingJob}' AND run_status = 0 AND step_id = 0").Rows[0][0];
        var queries = new TimelineQueries(RepositoryFor(ByInstance("SQL1")));

        var results = await queries.ExecutionAsync(new JobExecutionKey(ids["SQL1"], new Guid(FailingJob), "Index maintenance", history, null), TimeZoneInfo.Utc, default);
        var steps = results.Tables[0];
        JobExecution.Describe(steps);
        Assert.IsTrue(steps.Rows.Count > 0 && results.Tables[1].Rows.Count == 1);
        Assert.IsTrue(steps.Rows.Cast<DataRow>().All(r => ((string)r["message"]).EndsWith("SQL1", StringComparison.Ordinal)));
        StringAssert.Contains(JobExecution.Summary(steps, "Index maintenance"), "Failed");
        Assert.AreEqual(0, (await queries.ExecutionAsync(new JobExecutionKey(ids["SQL1"], Guid.NewGuid(), "x", history, null), TimeZoneInfo.Utc, default)).Tables[0].Rows.Count);
    }

    [TestMethod]
    public async Task ElasticJobTimeline_HasTheTargets()
    {
        Execute($"""
            DECLARE @Now DATETIME2(0) = GETUTCDATE(), @Job UNIQUEIDENTIFIER = NEWID(), @Execution UNIQUEIDENTIFIER = NEWID();
            INSERT INTO dbo.ElasticJobs(InstanceID,job_id,job_name,enabled,IsActive,SnapshotCreatedDate,SnapshotUpdatedDate) VALUES({ids["az|DB1"]},@Job,'Purge',1,1,@Now,@Now);
            INSERT INTO dbo.ElasticJobExecutions(InstanceID,create_time,job_execution_id,step_id,TargetKey,job_id,is_active,lifecycle,start_time,end_time,target_type,target_server_name,target_database_name,step_name)
            SELECT {ids["az|DB1"]}, DATEADD(mi,-30,@Now), @Execution, V.s, CAST(V.k AS BINARY(16)), @Job, 0, V.l, DATEADD(mi,-30,@Now), DATEADD(mi,-25,@Now), V.t, CASE WHEN V.s > 0 THEN 'server' END, V.d, CASE WHEN V.s > 0 THEN 'Run' END
            FROM (VALUES(0,1,'Failed',NULL,NULL),(1,2,'Succeeded','SqlDatabase','Tenant1'),(1,3,'Failed','SqlDatabase','Tenant2')) V(s,k,l,t,d);
            """);
        try
        {
            var data = await new TimelineQueries(RepositoryFor(ByInstance("az|DB1"))).ElasticJobsAsync(ids["az|DB1"], DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, true, false, 1, TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time"), default);
            var info = new Dictionary<TimelineBar, ElasticJobTimelineModel.BarInfo>();
            var model = ElasticJobTimelineModel.Build(data, ids["az|DB1"], true, null!, info);

            var step = model.Roots.Single().Children.Single();
            CollectionAssert.AreEquivalent(new[] { "Tenant1", "Tenant2" }, step.Children.Select(c => c.Label).ToList());
            Assert.AreEqual(RunStatus.Failed, model.Roots[0].Bars.Single().Status);
            Assert.AreEqual(9, Math.Round((model.Roots[0].Bars[0].Start - (DateTime)data.Rows[0]["RunDateTimeUtc"]).TotalHours));
        }
        finally
        {
            Execute("DELETE dbo.ElasticJobExecutions; DELETE dbo.ElasticJobs;");
        }
    }
}
