using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

public partial class RepositorySqlTests
{
    /// <summary>From one snapshot of what was running to another, as in the Windows app</summary>
    [TestMethod]
    public async Task Snapshots_CanBeMovedThrough()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var dates = Query($"SELECT SnapshotDateUTC FROM dbo.RunningQueriesSummary WHERE InstanceID = {ids["SQL1"]} ORDER BY SnapshotDateUTC").Rows.Cast<DataRow>().Select(r => (DateTime)r[0]).ToList();
        async Task<(DateTime? Date, string? Note)> Move(DateTime from, SnapshotTo to)
        {
            var request = TabReports.RunningQueries(ids["SQL1"], from, null);
            var behaviour = ((WebReport)request.Report).Behaviour!;
            Assert.AreEqual((from, true, true), (behaviour.SnapshotOf(request), behaviour.HasNeighbours(request), behaviour.CanCollect(request)));
            var move = await behaviour.MoveAsync(page.Repository, request, to, d => d.ToString("s"), default);
            return (move.Request?.Values["@SnapshotDate"] as DateTime?, move.Note);
        }

        Assert.AreEqual((dates[2], null), await Move(dates[1], SnapshotTo.Next));
        Assert.AreEqual((dates[0], null), await Move(dates[1], SnapshotTo.Previous));
        Assert.AreEqual((dates[^1], null), await Move(dates[1], SnapshotTo.Latest));
        Assert.AreEqual((null, "There are no snapshots before this one."), await Move(dates[0], SnapshotTo.Previous));
        Assert.AreEqual((null, "This is the latest snapshot."), await Move(dates[^1], SnapshotTo.Next));
        Assert.AreEqual((null, "This is the latest snapshot."), await Move(dates[^1], SnapshotTo.Latest));
    }

    [TestMethod]
    public async Task Snapshots_OfASessionGoToTheLastOneItWasIn()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var last = (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {ids["SQL1"]} AND session_id = 60").Rows[0][0];
        var request = TabReports.RunningQueries(ids["SQL1"], last.AddMinutes(-5), 60);
        var behaviour = ((WebReport)request.Report).Behaviour!;
        Task<SnapshotMove> Latest(ReportRequest from) => behaviour.MoveAsync(page.Repository, from, SnapshotTo.Latest, d => d.ToString("s"), default);
        Assert.IsFalse(behaviour.HasNeighbours(request));

        var latest = (await Latest(request)).Request!;
        Assert.AreEqual((last, 60), (latest.Values["@SnapshotDate"], latest.Values["@SessionID"]));
        Assert.IsNull((await Latest(latest)).Request);

        // Something has been collected since it ended
        Execute($"INSERT INTO dbo.RunningQueriesSummary(InstanceID,SnapshotDateUTC,RunningQueries,BlockedQueries,BlockedQueriesWaitMs,MaxMemoryGrant,LongestRunningQueryMs,CriticalWaitCount,CriticalWaitTime,TempDBWaitCount,TempDBWaitTimeMs) VALUES({ids["SQL1"]},DATEADD(yy,1,GETUTCDATE()),0,0,0,0,0,0,0,0,0)");
        try
        {
            StringAssert.StartsWith((await Latest(latest)).Note, "Session 60 isn't in the latest snapshot");
        }
        finally
        {
            Execute($"DELETE dbo.RunningQueriesSummary WHERE InstanceID = {ids["SQL1"]} AND SnapshotDateUTC > DATEADD(d,1,GETUTCDATE())");
        }
        StringAssert.Contains((await Latest(TabReports.RunningQueries(ids["SQL1"], last, 9999))).Note, "isn't in any");

        // From one time to another isn't a snapshot
        var range = TabReports.RunningQueries(ids["SQL1"], last.AddHours(-1), last, 60);
        Assert.AreEqual((null, false, false), (behaviour.SnapshotOf(range), behaviour.HasNeighbours(range), behaviour.CanCollect(range)));
    }

    [TestMethod]
    public async Task Snapshots_AreOnlyOfInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        await Assert.ThrowsAsync<InstanceAccessException>(() => page.Repository.GetSnapshotAsync(ids["SQL2"], DateTime.UtcNow, SnapshotTo.Latest));
        await Assert.ThrowsAsync<InstanceAccessException>(() => page.Repository.GetLatestSnapshotsAsync(ids["SQL2"], 60));
    }
}
