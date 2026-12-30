using DBADashWeb.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>One person can't take everything the app has</summary>
[TestClass]
public class WorkLimitsTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task Queries_WaitForThePersonsOwn()
    {
        var limits = new WorkLimits();
        var running = new List<IDisposable>();
        for (var i = 0; i < WorkLimits.QueriesPerPerson; i++) running.Add(await limits.StartQueryAsync("a", default).WaitAsync(Soon));

        var next = limits.StartQueryAsync("A", default);
        Assert.IsFalse(next.IsCompleted, "The same person, whatever the case of their name");
        (await limits.StartQueryAsync("b", default).WaitAsync(Soon)).Dispose();

        running[0].Dispose();
        running[0].Dispose(); // Only counts once
        await next.WaitAsync(Soon);
        Assert.IsFalse(limits.StartQueryAsync("a", default).IsCompleted);
    }

    [TestMethod]
    public async Task CancelledWait_DoesNotUseUpATurn()
    {
        var limits = new WorkLimits();
        var running = new List<IDisposable>();
        for (var i = 0; i < WorkLimits.QueriesPerPerson; i++) running.Add(await limits.StartQueryAsync("a", default).WaitAsync(Soon));
        using var closed = new CancellationTokenSource();
        var waiting = limits.StartQueryAsync("a", closed.Token);
        await closed.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);

        running[0].Dispose();
        (await limits.StartQueryAsync("a", default).WaitAsync(Soon)).Dispose();
    }

    [TestMethod]
    public async Task Messages_WaitForThePersonsOwnAndForEveryones()
    {
        var limits = new WorkLimits();
        var waiting = new List<IDisposable>();
        for (var i = 0; i < WorkLimits.Messages; i++) waiting.Add(await limits.StartMessageAsync($"p{i / WorkLimits.MessagesPerPerson}", default).WaitAsync(Soon));
        using var closed = new CancellationTokenSource();
        var next = limits.StartMessageAsync("other", closed.Token);
        Assert.IsFalse(next.IsCompleted);
        await closed.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => next);

        waiting.ForEach(w => w.Dispose());
        for (var i = 0; i < WorkLimits.MessagesPerPerson; i++) await limits.StartMessageAsync("other", default).WaitAsync(Soon);
        Assert.IsFalse(limits.StartMessageAsync("OTHER", default).IsCompleted, "The one that was given up doesn't have a place, and no more than their own");
    }

    [TestMethod]
    public void Collections_AreNotRunAgainStraightAway()
    {
        var recent = new RecentCollections(TimeProvider.System);
        recent.Start(1, ["Drives", "RunningQueries"]);
        Assert.Throws<MessageException>(() => recent.Start(1, ["Backups", "drives"]));
        recent.Start(1, ["Backups"]); // It wasn't started with the other
        recent.Start(2, ["Drives"]);
        recent.Start(1, ["RunningQueries"]);
        recent.Forget(1, ["Drives"]);
        recent.Start(1, ["Drives"]);
    }

    [TestMethod]
    public async Task Drawings_LeaveRoomForOthers()
    {
        var limits = new WorkLimits(2);
        using var finish = new ManualResetEventSlim();
        try
        {
            var drawings = Enumerable.Range(0, 5).Select(i => limits.DrawAsync("a", () =>
            {
                finish.Wait(Soon);
                return i;
            }, default)).ToList();

            Assert.AreEqual(1, await limits.DrawAsync("b", () => 1, default).WaitAsync(Soon), "The other place isn't taken by the first person's");
            finish.Set();
            Assert.AreEqual(10, (await Task.WhenAll(drawings).WaitAsync(Soon)).Sum());
        }
        finally
        {
            finish.Set();
        }
    }

    [TestMethod]
    public async Task FailedDrawing_GivesItsPlaceBack()
    {
        var limits = new WorkLimits(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => limits.DrawAsync<int>("a", () => throw new InvalidOperationException(), default));
        Assert.AreEqual(1, await limits.DrawAsync("a", () => 1, default).WaitAsync(Soon));
    }
}
