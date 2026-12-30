using DBADash.Timeline;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using System.Data;

namespace DBADashWeb.Viewers;

/// <summary>
/// Loads the job timeline, as the Windows app does: the whole period with runs too close together to tell apart merged, then the time in view in
/// more detail as it is zoomed.  Across instances, an instance's jobs are loaded when it is expanded.
/// </summary>
/// <param name="describe">What to say about something that failed, or null if there is nobody to tell</param>
public sealed class JobTimelineSource(TimelineQueries queries, DrawingQueue queue, Func<Exception, string?> describe) : IAsyncDisposable
{
    /// <summary>The most instances to load the jobs of at once</summary>
    private const int MaxLoads = 4;

    private sealed record Loaded<T>(T Data, int Gap, bool Capped);

    /// <param name="RequestedGap">Compared with rather than what was used: if there were too many, asking again would only find that again</param>
    private sealed record Window(DateTime FromUtc, DateTime ToUtc, int RequestedGap);

    private readonly SemaphoreSlim childLoads = new(MaxLoads);
    private readonly Dictionary<int, DataTable> children = [];
    private readonly HashSet<int> cappedChildren = [];
    private CancellationTokenSource loading = new(), detailLoading = new(), concurrencyLoading = new(), cpuLoading = new();
    private TimelineDrawing? drawing;
    private ReportScope? scope;
    private IReadOnlyList<int> instanceIDs = [];
    private bool isLoading;

    // The whole period
    private Loaded<DataTable>? jobs;
    private Loaded<DataSet>? summary;

    // The time in view, and as much again either side
    private Window? detail;
    private Loaded<DataTable>? detailJobs;
    private Loaded<DataSet>? detailSummary;
    private Window? concurrency;
    private Window? cpu;

    public TimelineDrawing Drawing => drawing ??= Open();

    public bool IsMultiInstance => instanceIDs.Count != 1;

    /// <summary>There is nothing with SQL Server Agent in the scope</summary>
    public bool IsEmpty => scope != null && instanceIDs.Count == 0;

    public JobRunFilters Filters { get; set; } = new(null, null, 0, false);

    /// <summary>Only for one instance.  Across instances it is each job's outcome</summary>
    public bool Steps { get; set; }

    public bool Outcome { get; set; } = true;

    /// <summary>How many minutes to merge the runs of, or null for what suits the zoom</summary>
    public int? GroupMinutes { get; set; }

    public bool ShowCpu { get; set; }

    private TimelineDrawing Open()
    {
        var opened = new TimelineDrawing(() => Local(DateTime.UtcNow), queue);
        opened.View.ShowConcurrency = true;
        opened.View.ChildrenRequested += (_, row) => _ = LoadChildrenAsync(row);
        return opened;
    }

    private DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope?.Zone ?? TimeZoneInfo.Utc);

    private bool TryToUtc(DateTime local, out DateTime utc)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        utc = default;
        if (scope!.Zone.IsInvalidTime(local)) return false;
        utc = TimeZoneInfo.ConvertTimeToUtc(local, scope.Zone);
        return true;
    }

    public DateTime ToUtc(DateTime local) => TryToUtc(local, out var utc) ? utc : TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.AddHours(1), DateTimeKind.Unspecified), scope!.Zone);

    /// <summary>Stops what was being loaded, and gives the token for what is to be loaded instead</summary>
    private static CancellationToken Restart(ref CancellationTokenSource source)
    {
        source.Cancel();
        source = new CancellationTokenSource();
        return source.Token;
    }

    public async Task<List<string>> CategoriesAsync(ReportScope of) => Agents(of) is { Count: > 0 } ids ? await queries.CategoriesAsync(ids, CancellationToken.None) : [];

    private static List<int> Agents(ReportScope of) => [.. of.Instances.Where(i => !i.IsAzure).Select(i => i.InstanceID).Distinct()];

    /// <summary>Loads the period.  What is being loaded for another one is stopped</summary>
    public async Task LoadAsync(ReportScope of)
    {
        var token = Restart(ref loading);
        isLoading = true;
        try
        {
            await LoadAsync(of, token);
        }
        finally
        {
            if (!token.IsCancellationRequested) isLoading = false;
        }
        await LoadBandsAsync(true);
    }

    private async Task LoadAsync(ReportScope of, CancellationToken token)
    {
        Restart(ref detailLoading);
        Restart(ref concurrencyLoading);
        Restart(ref cpuLoading);
        var reset = scope == null || !scope.Zone.Equals(of.Zone);
        (scope, instanceIDs) = (of, Agents(of));
        if (IsEmpty) return;
        await Drawing.WaitForSizeAsync(token);
        token.ThrowIfCancellationRequested();

        var filters = Filters;
        var gap = GroupMinutes == null ? TimelineData.GapFor(of.ToUtc - of.FromUtc, Drawing.View.TimeAxisWidth) : 0;
        Loaded<DataTable>? newJobs = null;
        Loaded<DataSet>? newSummary = null;
        List<(DateTime, DateTime)>? busy = null;
        if (IsMultiInstance)
        {
            newSummary = await CappedAsync(g => queries.SummaryAsync(instanceIDs, of.FromUtc, of.ToUtc, filters, g, of.Zone, token), d => d.Tables[1].Rows.Count, gap);
        }
        else
        {
            var busyLoading = queries.BusyHoursAsync(instanceIDs[0], of.FromUtc, of.ToUtc, of.Zone, token);
            newJobs = await JobsAsync(instanceIDs[0], of.FromUtc, of.ToUtc, Steps, Outcome || !Steps, GroupMinutes ?? 0, gap, token);
            busy = await busyLoading;
        }
        token.ThrowIfCancellationRequested();

        (jobs, summary) = (newJobs, newSummary);
        (detail, detailJobs, detailSummary) = (null, null, null);
        children.Clear();
        cappedChildren.Clear();
        await Drawing.ChangeAsync(view => view.BusyPeriods = busy);
        await ShowAsync(reset, token);
        (concurrency, cpu) = (null, null);
    }

    private Task<Loaded<DataTable>> JobsAsync(int instanceID, DateTime fromUtc, DateTime toUtc, bool steps, bool outcome, int groupMinutes, int gap, CancellationToken token)
    {
        var (filters, zone) = (Filters, scope!.Zone);
        return CappedAsync(g => queries.JobsAsync(instanceID, fromUtc, toUtc, filters, steps, outcome, groupMinutes, g, zone, token), d => d.Rows.Count, gap);
    }

    /// <summary>Loads, and again with more merged if there are too many: see <see cref="TimelineData.WiderGap"/></summary>
    private static async Task<Loaded<T>> CappedAsync<T>(Func<int, Task<T>> load, Func<T, int> count, int gap)
    {
        var data = await load(gap);
        return TimelineData.WiderGap(count(data), gap) is { } wider ? new Loaded<T>(await load(wider), wider, true) : new Loaded<T>(data, gap, false);
    }

    /// <summary>The time in view and as much again either side, within the period, so it can be moved a little without loading more</summary>
    private (DateTime ViewFrom, DateTime ViewTo, DateTime From, DateTime To)? InView()
    {
        var view = Drawing.View;
        if (scope == null || view.ViewTo <= view.ViewFrom || !TimelineData.TryViewToUtc(view.ViewFrom, view.ViewTo, TryToUtc, out var from, out var to)) return null;
        var span = to - from;
        var (windowFrom, windowTo) = (from - span < scope.FromUtc ? scope.FromUtc : from - span, to + span > scope.ToUtc ? scope.ToUtc : to + span);
        return windowTo <= windowFrom ? null : (from, to, windowFrom, windowTo);
    }

    /// <summary>For when it has been zoomed or moved, and has stopped: loads what suits the time now in view</summary>
    public async Task LoadViewAsync()
    {
        if (isLoading || (jobs == null && summary == null)) return;
        try
        {
            await LoadDetailAsync();
        }
        catch (Exception ex)
        {
            await SayAsync("Couldn't load more detail: ", ex);
        }
        await LoadBandsAsync();
    }

    private async Task LoadDetailAsync()
    {
        if (GroupMinutes != null || InView() is not { } at) return;
        var need = TimelineData.GapFor(at.ViewTo - at.ViewFrom, Drawing.View.TimeAxisWidth);
        var (gap, capped) = summary != null ? (summary.Gap, summary.Capped) : (jobs!.Gap, jobs.Capped);
        if (!Drawing.View.IsZoomed || (need * 2 >= gap && !capped))
        {
            // The whole period is detailed enough
            var stop = Restart(ref detailLoading);
            if (detail == null) return;
            (detail, detailJobs, detailSummary) = (null, null, null);
            await ShowAsync(false, stop);
            return;
        }
        if (detail != null && detail.FromUtc <= at.ViewFrom && detail.ToUtc >= at.ViewTo && detail.RequestedGap <= need * 2) return;

        var token = Restart(ref detailLoading);
        var (filters, zone) = (Filters, scope!.Zone);
        Loaded<DataTable>? newJobs = null;
        Loaded<DataSet>? newSummary = null;
        if (summary != null) newSummary = await CappedAsync(g => queries.SummaryAsync(instanceIDs, at.From, at.To, filters, g, zone, token), d => d.Tables[1].Rows.Count, need);
        else newJobs = await JobsAsync(instanceIDs[0], at.From, at.To, Steps, Outcome || !Steps, 0, need, token);
        token.ThrowIfCancellationRequested();
        (detail, detailJobs, detailSummary) = (new Window(at.From, at.To, need), newJobs, newSummary);
        await ShowAsync(false, token);
    }

    private async Task ShowAsync(bool reset, CancellationToken token)
    {
        var of = scope!;
        var (windowFrom, windowTo) = detail == null ? default : (Local(detail.FromUtc), Local(detail.ToUtc));
        var (wholeJobs, wholeSummary, moreJobs, moreSummary) = (jobs, summary, detailJobs, detailSummary);
        var (steps, instanceID) = (Steps, instanceIDs[0]);
        // There can be tens of thousands of runs, so not on the page's thread
        var (model, title) = await Task.Run(() =>
        {
            if (wholeSummary != null)
            {
                var data = wholeSummary.Data;
                if (moreSummary != null)
                {
                    data = wholeSummary.Data.Clone();
                    data.Tables[0].Merge(moreSummary.Data.Tables[0].Rows.Count >= wholeSummary.Data.Tables[0].Rows.Count ? moreSummary.Data.Tables[0] : wholeSummary.Data.Tables[0]);
                    data.Tables[1].Merge(TimelineData.Combine(wholeSummary.Data.Tables[1], moreSummary.Data.Tables[1], windowFrom, windowTo));
                    data.Tables[2].Merge(wholeSummary.Data.Tables[2]); // The legend counts the whole period
                }
                return (JobTimelineModel.BuildSummary(data), $"{data.Tables[0].Rows.Count:N0} instances");
            }
            var built = JobTimelineModel.Build(moreJobs == null ? wholeJobs!.Data : TimelineData.Combine(wholeJobs!.Data, moreJobs.Data, windowFrom, windowTo), false, steps, instanceID);
            // Some of what is drawn is shared out from merged bars, so the legend counts what every run is in once
            if (moreJobs != null) built.CountsFrom = JobTimelineModel.Build(wholeJobs!.Data, false, steps, instanceID);
            return (built, of.Instances.First(i => i.InstanceID == instanceID).DisplayName);
        }, token);
        token.ThrowIfCancellationRequested();
        await Drawing.ChangeAsync(view =>
        {
            view.Title = title;
            view.SetData(model, Local(of.FromUtc), Local(of.ToUtc), reset);
            view.Banner = MergedText();
        });
    }

    private string? MergedText()
    {
        if (GroupMinutes != null) return null;
        var (gap, capped) = summary != null ? (detailSummary ?? summary) is var s ? (s.Gap, s.Capped) : default : (detailJobs ?? jobs!) is var j ? (j.Gap, j.Capped) : default;
        // An instance's runs are always merged, so only those of jobs count
        var merged = gap > 0 && (summary != null ? children.Count > 0 : (detailJobs ?? jobs!).Data.AsEnumerable().Any(r => (int)r["Executions"] > 1));
        return TimelineData.MergedText(gap, capped || cappedChildren.Count > 0, merged);
    }

    private async Task LoadChildrenAsync(TimelineRowModel row)
    {
        var token = loading.Token;
        var (of, whole, window) = (scope!, summary, detail);
        var windowGap = detailSummary?.Gap ?? 0;
        if (whole == null) return;
        try
        {
            await childLoads.WaitAsync(token);
            JobTimelineModel model;
            try
            {
                // An instance can have few times when jobs were running and a great many runs, so each is merged as it needs to be
                if (!children.TryGetValue(row.InstanceId, out var all))
                {
                    var loaded = await JobsAsync(row.InstanceId, of.FromUtc, of.ToUtc, false, true, GroupMinutes ?? 0, whole.Gap, token);
                    token.ThrowIfCancellationRequested();
                    children[row.InstanceId] = all = loaded.Data;
                    if (loaded.Capped) cappedChildren.Add(row.InstanceId);
                }
                DataTable? more = null;
                if (window != null)
                {
                    var loaded = await JobsAsync(row.InstanceId, window.FromUtc, window.ToUtc, false, true, 0, windowGap, token);
                    if (loaded.Capped) cappedChildren.Add(row.InstanceId);
                    more = loaded.Data;
                }
                model = await Task.Run(() => JobTimelineModel.Build(more == null ? all : TimelineData.Combine(all, more, Local(window!.FromUtc), Local(window.ToUtc)), false, false, row.InstanceId), token);
            }
            finally
            {
                childLoads.Release();
            }
            token.ThrowIfCancellationRequested();
            await Drawing.ChangeAsync(view =>
            {
                view.SetChildren(row, model);
                view.Banner = MergedText();
            });
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || ex is OperationCanceledException || describe(ex) is not { } text) return;
            await TryChangeAsync(view => view.SetChildrenError(row, text));
        }
    }

    /// <summary>How many jobs were running at once, and the CPU, if they are shown and what there is doesn't suit the time in view</summary>
    /// <param name="again">Even if it does: what it is for has changed</param>
    public async Task LoadBandsAsync(bool again = false)
    {
        try
        {
            if (isLoading || (jobs == null && summary == null)) return;
            await Task.WhenAll(LoadConcurrencyAsync(again), LoadCpuAsync());
        }
        catch (Exception ex)
        {
            await SayAsync("Couldn't load how busy it was: ", ex);
        }
    }

    private async Task LoadConcurrencyAsync(bool again)
    {
        if (!Drawing.View.ShowConcurrency || InView() is not { } at) return;
        var slice = TimelineData.SliceFor(at.ViewTo - at.ViewFrom, Drawing.View.TimeAxisWidth);
        if (!again && concurrency != null && concurrency.FromUtc <= at.ViewFrom && concurrency.ToUtc >= at.ViewTo && concurrency.RequestedGap <= slice * 2 && concurrency.RequestedGap * 2 >= slice) return;
        var token = Restart(ref concurrencyLoading);
        var peaks = await queries.ConcurrencyAsync(instanceIDs, at.From, at.To, Filters, slice, token);
        token.ThrowIfCancellationRequested();
        concurrency = new Window(at.From, at.To, slice);
        var edges = TimelineData.SliceEdges(at.From, at.To, slice, peaks.Length, Local);
        await Drawing.ChangeAsync(view => view.SetConcurrency(edges, peaks));
    }

    private async Task LoadCpuAsync()
    {
        var show = ShowCpu && !IsMultiInstance;
        if (Drawing.View.ShowCpu != show) await Drawing.ChangeAsync(view => view.ShowCpu = show);
        if (!show || InView() is not { } at) return;
        var group = TimelineData.CpuGroupMinutes(at.ViewTo - at.ViewFrom, Drawing.View.TimeAxisWidth);
        if (cpu != null && cpu.FromUtc <= at.ViewFrom && cpu.ToUtc >= at.ViewTo && cpu.RequestedGap == group) return;
        var token = Restart(ref cpuLoading);
        var samples = await queries.CpuAsync(instanceIDs[0], at.From, at.To, group, scope!.Zone, token);
        token.ThrowIfCancellationRequested();
        cpu = new Window(at.From, at.To, group);
        await Drawing.ChangeAsync(view => view.SetCpu(samples));
    }

    /// <summary>What was loaded before is still shown, so only says why there is no more</summary>
    private async Task SayAsync(string what, Exception ex)
    {
        if (ex is not OperationCanceledException && describe(ex) is { } text) await TryChangeAsync(view => view.Banner = what + text);
    }

    private async Task TryChangeAsync(Action<TimelineView> change)
    {
        try
        {
            await Drawing.ChangeAsync(change);
        }
        catch (OperationCanceledException)
        {
            // It was closed
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in new[] { loading, detailLoading, concurrencyLoading, cpuLoading }) await source.CancelAsync();
        if (drawing != null) await drawing.DisposeAsync();
    }
}
