using DBADashWeb.Components;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>What someone is told about the changes they confirmed</summary>
[TestClass]
public class ChangeRunsTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock clock = new();
    private readonly List<(InstanceChange Change, string? Choice, TaskCompletionSource<string> Reply)> asked = [];

    private ChangeRuns Create() => new((change, choice) =>
    {
        var reply = new TaskCompletionSource<string>();
        asked.Add((change, choice, reply));
        return reply.Task;
    }, new PageErrors(NullLogger<PageErrors>.Instance), clock);

    private static InstanceChange Change(string done, int instanceID = 1) => new(instanceID, "SQL1", "Plan 1", "Do it?", "Do it", "Doing it", done, "It changes", [], (_, _) => throw new InvalidOperationException());

    [TestMethod]
    public async Task Run_IsOncePerSubject()
    {
        var runs = Create();
        var loaded = clock.Now;
        var running = runs.RunAsync(Change("Forced"), "Notes");
        await runs.RunAsync(Change("Unforced"), null); // Not while the other is being done
        Assert.AreEqual(1, asked.Count);
        Assert.AreEqual("Notes", asked[0].Choice);
        Assert.IsTrue(runs.TextFor(Change("Unforced"), loaded)?.IsRunning);
        Assert.IsNull(runs.TextFor(Change("Forced", 2), loaded), "Another instance's");
        runs.Close(runs.Shown.Single());
        Assert.AreEqual(1, runs.Shown.Count(), "It is still running");

        asked[0].Reply.SetResult("It is forced");
        await running;
        Assert.AreEqual((ChangeState.Done, "It is forced"), (runs.Shown.Single().State, runs.Shown.Single().Text));
        Assert.AreEqual(("Forced", false), runs.TextFor(Change("Unforced"), loaded));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.IsNull(runs.TextFor(Change("Unforced"), clock.Now), "The report has been loaded since, so it says what can be done now");

        clock.Now += ChangeRuns.ShowDoneFor;
        Assert.IsFalse(runs.CloseOld());
        Assert.AreEqual(0, runs.Shown.Count());
    }

    [TestMethod]
    public async Task Failure_StaysAndCanBeTriedAgain()
    {
        var runs = Create();
        var running = runs.RunAsync(Change("Done"), null);
        asked[0].Reply.SetException(new MessageException("No longer running the same request"));
        await running;
        clock.Now += TimeSpan.FromHours(1);
        Assert.IsFalse(runs.CloseOld());
        Assert.AreEqual((ChangeState.Failed, "No longer running the same request"), (runs.Shown.Single().State, runs.Shown.Single().Text));
        Assert.IsNull(runs.TextFor(Change("Done"), clock.Now - TimeSpan.FromHours(2)));

        _ = runs.RunAsync(Change("Done"), null);
        Assert.AreEqual(2, asked.Count);
        Assert.IsTrue(runs.Shown.Single().IsRunning);
    }
}
