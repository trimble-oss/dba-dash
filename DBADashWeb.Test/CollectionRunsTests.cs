using DBADashWeb.Components;
using DBADashWeb.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>What someone is told about the collections they asked for</summary>
[TestClass]
public class CollectionRunsTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Asked(int InstanceID, string Collections, bool EvenIfDisabled, Action<string> Progress, TaskCompletionSource<CollectResult> Reply);

    private readonly Clock clock = new();
    private readonly List<Asked> asked = [];
    private readonly List<string> collected = [];
    private int changes;

    private CollectionRuns Create()
    {
        var runs = new CollectionRuns((instanceID, collections, evenIfDisabled, progress, token) =>
        {
            var reply = new TaskCompletionSource<CollectResult>();
            token.Register(() => reply.TrySetCanceled(token));
            asked.Add(new Asked(instanceID, string.Join(",", collections), evenIfDisabled, progress!, reply));
            return reply.Task;
        }, new PageErrors(NullLogger<PageErrors>.Instance), clock);
        runs.Changed += () => changes++;
        runs.Collected += run => collected.Add(run.Names);
        return runs;
    }

    [TestMethod]
    public async Task Run_SaysHowFarItIsAndWhenItIsDone()
    {
        using var runs = Create();
        var running = runs.RunAsync(1, "SQL1", ["Drives"]);
        var run = runs.All.Single();
        Assert.AreEqual(CollectionState.Waiting, run.State, "The service hasn't said anything");
        Assert.IsTrue(runs.IsRunning(1, "drives"));
        Assert.IsFalse(runs.IsRunning(2, "Drives"));

        asked[0].Progress("Message Received");
        Assert.AreEqual((CollectionState.Collecting, null), (run.State, run.Text));
        asked[0].Progress("Message relay to remote service");
        Assert.AreEqual("Message relay to remote service", run.Text);

        clock.Now += TimeSpan.FromSeconds(5);
        asked[0].Reply.SetResult(new CollectResult("Completed", true, []));
        await running;
        clock.Now += TimeSpan.FromSeconds(3);
        Assert.AreEqual((CollectionState.Done, null, TimeSpan.FromSeconds(5)), (run.State, run.Text, run.Elapsed(clock.Now)));
        CollectionAssert.AreEqual(new[] { "Drives" }, collected);
        Assert.AreEqual(4, changes);

        // It goes away by itself
        Assert.IsTrue(runs.CloseOld());
        clock.Now += CollectionRuns.ShowDoneFor;
        Assert.IsFalse(runs.CloseOld());
        Assert.AreEqual(0, runs.All.Count);
    }

    [TestMethod]
    public async Task Run_CanHaveOthersAtTheSameTime()
    {
        using var runs = Create();
        var drives = runs.RunAsync(1, "SQL1", ["Drives"]);
        var backups = runs.RunAsync(1, "SQL1", ["Backups"]);
        var other = runs.RunAsync(2, "SQL2", ["Drives"]);
        await runs.RunAsync(1, "SQL1", ["Drives"]); // A second click
        Assert.AreEqual(3, asked.Count);

        asked[1].Reply.SetResult(new CollectResult("Completed", true, []));
        await backups;
        Assert.IsTrue(runs.IsRunning(1, "Drives"));
        Assert.IsFalse(runs.IsRunning(1, "Backups"));
        asked[0].Reply.SetResult(new CollectResult("Completed", true, []));
        asked[2].Reply.SetResult(new CollectResult("Completed", true, []));
        await Task.WhenAll(drives, other);
        CollectionAssert.AreEqual(new[] { "Backups", "Drives", "Drives" }, collected);
    }

    [TestMethod]
    public async Task Failure_StaysUntilItIsClosedOrRunAgain()
    {
        using var runs = Create();
        var running = runs.RunAsync(1, "SQL1", ["Drives"]);
        runs.Close(runs.All.Single());
        Assert.AreEqual(1, runs.All.Count, "It is still running");
        asked[0].Reply.SetException(new MessageException("Access denied"));
        await running;
        clock.Now += TimeSpan.FromHours(1);
        Assert.IsFalse(runs.CloseOld(), "Nothing to wait for");
        Assert.AreEqual((CollectionState.Failed, "Access denied"), (runs.All.Single().State, runs.All.Single().Text));
        Assert.AreEqual(0, collected.Count);

        _ = runs.RunAsync(1, "SQL1", ["Drives"]);
        Assert.AreEqual(CollectionState.Waiting, runs.All.Single().State);
        asked[1].Reply.SetResult(new CollectResult("It isn't valid for this instance", false, []));
        Assert.AreEqual((CollectionState.Failed, "It isn't valid for this instance"), (runs.All.Single().State, runs.All.Single().Text));
        runs.Close(runs.All.Single());
        Assert.AreEqual(0, runs.All.Count);
    }

    [TestMethod]
    public async Task TurnedOff_CanBeRunAnyway()
    {
        using var runs = Create();
        var running = runs.RunAsync(1, "SQL1", ["Deadlocks"]);
        asked[0].Reply.SetResult(new CollectResult("It is disabled", false, ["Deadlocks"]));
        await running;
        var off = runs.All.Single();
        Assert.AreEqual(CollectionState.TurnedOff, off.State);

        running = runs.RunAnywayAsync(off);
        Assert.AreEqual((1, "Deadlocks", true), (asked[1].InstanceID, asked[1].Collections, asked[1].EvenIfDisabled));
        Assert.AreEqual("SQL1", runs.All.Single().Instance);
        asked[1].Reply.SetResult(new CollectResult("Completed", true, []));
        await running;
        CollectionAssert.AreEqual(new[] { "Deadlocks" }, collected);
    }

    [TestMethod]
    public async Task ClosedPage_IsNotTold()
    {
        var runs = Create();
        var running = runs.RunAsync(1, "SQL1", ["Drives"]);
        runs.Dispose();
        await running;
        Assert.AreEqual(0, runs.All.Count);
        Assert.AreEqual(0, collected.Count);
    }
}
