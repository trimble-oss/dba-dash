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
