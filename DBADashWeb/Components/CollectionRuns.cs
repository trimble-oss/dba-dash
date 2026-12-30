using DBADashWeb.Data;

namespace DBADashWeb.Components;

public enum CollectionState { Waiting, Collecting, Done, TurnedOff, Failed }

/// <summary>Collections that someone asked for on an instance, and how far they are</summary>
public sealed class CollectionRun(int instanceID, string instance, IReadOnlyList<string> collections, DateTimeOffset started)
{
    public int InstanceID => instanceID;
    public string Instance => instance;
    public IReadOnlyList<string> Collections => collections;
    public string Names => string.Join(", ", collections);
    public CollectionState State { get; internal set; }

    /// <summary>More about how far it is, or why it failed</summary>
    public string? Text { get; internal set; }

    /// <summary>What wasn't collected as it is turned off, and could be anyway</summary>
    public IReadOnlyList<string> Disabled { get; internal set; } = [];

    public bool IsRunning => State is CollectionState.Waiting or CollectionState.Collecting;
    internal DateTimeOffset? Ended { get; set; }
    public TimeSpan Elapsed(DateTimeOffset now) => (Ended ?? now) - started;
}

/// <summary>
/// The collections that a person has asked for on the page they have open.  They are the page's rather than a report's, so that they can still be
/// told how it went if they open something else in the meantime.
/// </summary>
public sealed class CollectionRuns : IDisposable
{
    /// <summary>How long to say that something was collected.  What went wrong stays until it is closed</summary>
    public static readonly TimeSpan ShowDoneFor = TimeSpan.FromSeconds(10);

    /// <summary>What the service says when it gets a message</summary>
    private const string Received = "Message Received";

    internal delegate Task<CollectResult> Collect(int instanceID, IEnumerable<string> collections, bool evenIfDisabled, Action<string>? progress, CancellationToken token);

    private readonly List<CollectionRun> runs = [];
    private readonly CancellationTokenSource closed = new();
    private readonly Collect collect;
    private readonly PageErrors errors;
    private readonly TimeProvider time;

    public CollectionRuns(InstanceMessenger messenger, PageErrors errors, TimeProvider time) : this(messenger.CollectAsync, errors, time) { }

    internal CollectionRuns(Collect collect, PageErrors errors, TimeProvider time) => (this.collect, this.errors, this.time) = (collect, errors, time);

    /// <summary>The oldest first</summary>
    public IReadOnlyList<CollectionRun> All => runs;

    /// <summary>Something is different.  It can be raised on any thread</summary>
    public event Action? Changed;

    /// <summary>There is something new to show for an instance</summary>
    public event Action<CollectionRun>? Collected;

    public bool IsRunning(int instanceID, string collection) => runs.Any(r => r.IsRunning && r.InstanceID == instanceID && r.Collections.Contains(collection, StringComparer.OrdinalIgnoreCase));

    /// <summary>Runs collections, unless they all are already</summary>
    public async Task RunAsync(int instanceID, string instance, IReadOnlyList<string> collections, bool evenIfDisabled = false)
    {
        if (collections.All(c => IsRunning(instanceID, c))) return;
        // How it went last time doesn't matter any more
        runs.RemoveAll(r => !r.IsRunning && r.InstanceID == instanceID && r.Collections.Intersect(collections, StringComparer.OrdinalIgnoreCase).Any());
        var run = new CollectionRun(instanceID, instance, collections, time.GetUtcNow());
        runs.Add(run);
        Changed?.Invoke();
        try
        {
            var result = await collect(instanceID, collections, evenIfDisabled, text =>
            {
                if (!run.IsRunning) return;
                (run.State, run.Text) = (CollectionState.Collecting, text == Received ? null : text);
                Changed?.Invoke();
            }, closed.Token);
            run.Disabled = result.Disabled;
            End(result.IsDone ? CollectionState.Done : result.Disabled.Count > 0 ? CollectionState.TurnedOff : CollectionState.Failed, result.IsDone ? null : result.Message);
        }
        catch (OperationCanceledException)
        {
            runs.Remove(run); // The page was closed.  It is still collected
        }
        catch (Exception ex)
        {
            End(CollectionState.Failed, errors.Describe(ex));
        }

        void End(CollectionState state, string? text)
        {
            (run.State, run.Text, run.Ended) = (state, text, time.GetUtcNow());
            Changed?.Invoke();
            if (state == CollectionState.Done) Collected?.Invoke(run);
        }
    }

    public Task RunAnywayAsync(CollectionRun run) => RunAsync(run.InstanceID, run.Instance, run.Disabled, true);

    public void Close(CollectionRun run)
    {
        if (!run.IsRunning && runs.Remove(run)) Changed?.Invoke();
    }

    /// <summary>Closes what was done a while ago</summary>
    /// <returns>Whether any are still running, or to be closed later</returns>
    public bool CloseOld()
    {
        runs.RemoveAll(r => r.State == CollectionState.Done && r.Ended + ShowDoneFor <= time.GetUtcNow());
        return runs.Any(r => r.IsRunning || r.State == CollectionState.Done);
    }

    public void Dispose()
    {
        closed.Cancel();
        closed.Dispose();
    }
}
