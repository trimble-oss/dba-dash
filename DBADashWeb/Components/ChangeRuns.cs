using DBADashWeb.Data;
using DBADashWeb.Reports;

namespace DBADashWeb.Components;

public enum ChangeState { Running, Done, Failed }

/// <summary>A change to an instance that someone confirmed, and how it went</summary>
public sealed class ChangeRun(InstanceChange change, DateTimeOffset started)
{
    public InstanceChange Change => change;
    public ChangeState State { get; internal set; }

    /// <summary>What to tell them about it</summary>
    public string? Text { get; internal set; }

    public bool IsRunning => State == ChangeState.Running;

    /// <summary>Whether it is still to be shown</summary>
    public bool IsShown { get; internal set; } = true;

    internal DateTimeOffset? Ended { get; set; }
    public TimeSpan Elapsed(DateTimeOffset now) => (Ended ?? now) - started;
}

/// <summary>
/// The changes to the instances that a person has confirmed on the page they have open.  As with <see cref="CollectionRuns"/>, they are the page's
/// so that they are told how it went whatever they open.
/// </summary>
public sealed class ChangeRuns
{
    /// <summary>How long to say that something was done.  What went wrong stays until it is closed</summary>
    public static readonly TimeSpan ShowDoneFor = TimeSpan.FromSeconds(30);

    internal delegate Task<string> Apply(InstanceChange change, string? choice);

    private readonly List<ChangeRun> runs = [];
    private readonly Apply apply;
    private readonly PageErrors errors;
    private readonly TimeProvider time;

    public ChangeRuns(InstanceMessenger messenger, PageErrors errors, TimeProvider time) : this((change, choice) => change.ApplyAsync(messenger, choice), errors, time) { }

    internal ChangeRuns(Apply apply, PageErrors errors, TimeProvider time) => (this.apply, this.errors, this.time) = (apply, errors, time);

    /// <summary>The oldest first</summary>
    public IEnumerable<ChangeRun> Shown => runs.Where(r => r.IsShown);

    public bool HasAny => runs.Count > 0;

    /// <summary>Something is different.  It can be raised on any thread</summary>
    public event Action? Changed;

    /// <summary>What to show in place of the link for a change: that it is being done, or was after the report was loaded</summary>
    public (string Text, bool IsRunning)? TextFor(InstanceChange change, DateTimeOffset loaded) => Find(change) switch
    {
        { IsRunning: true } => ("Working…", true),
        { State: ChangeState.Done } run when run.Ended >= loaded => (run.Change.Done, false),
        _ => null
    };

    /// <summary>Makes a change, unless there is one being made to the same thing</summary>
    /// <param name="choice">The step or the notes, if it asks for them</param>
    public async Task RunAsync(InstanceChange change, string? choice)
    {
        if (Find(change) is { } last)
        {
            if (last.IsRunning) return;
            runs.Remove(last);
        }
        var run = new ChangeRun(change, time.GetUtcNow());
        runs.Add(run);
        Changed?.Invoke();
        try
        {
            End(ChangeState.Done, await apply(change, choice));
        }
        catch (Exception ex)
        {
            End(ChangeState.Failed, errors.Describe(ex));
        }

        void End(ChangeState state, string? text)
        {
            (run.State, run.Text, run.Ended) = (state, text, time.GetUtcNow());
            Changed?.Invoke();
        }
    }

    public void Close(ChangeRun run)
    {
        if (run.IsRunning) return;
        run.IsShown = false;
        Changed?.Invoke();
    }

    /// <summary>Closes what was done a while ago</summary>
    /// <returns>Whether any are still running, or to be closed later</returns>
    public bool CloseOld()
    {
        foreach (var run in runs.Where(r => r.State == ChangeState.Done && r.Ended + ShowDoneFor <= time.GetUtcNow())) run.IsShown = false;
        return runs.Any(r => r.IsRunning || (r.IsShown && r.State == ChangeState.Done));
    }

    private ChangeRun? Find(InstanceChange change) => runs.Find(r => r.Change.InstanceID == change.InstanceID && r.Change.Subject == change.Subject);
}
