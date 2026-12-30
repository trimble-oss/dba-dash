using DBADash.DailyReport;
using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashWeb.Data;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DBADashWeb.Reports;

/// <summary>A piece of an insight's text</summary>
/// <param name="Address">Another site it opens</param>
/// <param name="Link">What it does in the app</param>
public sealed record InsightPart(string Text, string? Address = null, InsightLink? Link = null);

/// <summary>The cards above a report: what is worth knowing about what it shows.  What they say is worked out by code that is shared with the Windows app.</summary>
public static partial class InsightCards
{
    private const string ActionScheme = "action:";

    /// <summary>The text, with its [text](url) links taken out of it.  One that can't be followed is left as text.</summary>
    public static IReadOnlyList<InsightPart> Parts(PerformanceInsightItem insight)
    {
        var parts = new List<InsightPart>();
        var from = 0;
        foreach (Match match in Link().Matches(insight.Text))
        {
            if (match.Index > from) parts.Add(new InsightPart(insight.Text[from..match.Index]));
            from = match.Index + match.Length;
            var (text, target) = (match.Groups["text"].Value, match.Groups["url"].Value);
            parts.Add(target.StartsWith(ActionScheme, StringComparison.OrdinalIgnoreCase)
                ? new InsightPart(text, Link: insight.Links.FirstOrDefault(l => l.Key.Equals(target[ActionScheme.Length..], StringComparison.OrdinalIgnoreCase)))
                : new InsightPart(text, ReportLinks.WebAddress(target)));
        }
        if (from < insight.Text.Length) parts.Add(new InsightPart(insight.Text[from..]));
        return parts;
    }

    /// <summary>"Insights: 1 critical, 2 warnings".  A summary isn't counted</summary>
    public static string Heading(IReadOnlyList<PerformanceInsightItem> insights)
    {
        int Count(InsightLevel level) => insights.Count(i => i.Level == level && !i.IsSummary);
        var (critical, warnings, notes) = (Count(InsightLevel.Critical), Count(InsightLevel.Warning), Count(InsightLevel.Info));
        var counts = new List<string>();
        if (critical > 0) counts.Add($"{critical} critical");
        if (warnings > 0) counts.Add(warnings == 1 ? "1 warning" : $"{warnings} warnings");
        if (notes > 0) counts.Add(notes == 1 ? "1 note" : $"{notes} notes");
        return counts.Count == 0 ? "Insights" : "Insights: " + string.Join(", ", counts);
    }

    /// <summary>What was over a threshold or not normal for the time on the Performance tab, and what else happened.  With the baseline lines for its charts, which are from the same figures</summary>
    /// <param name="log">What went wrong, where only part of it could be read</param>
    public static async Task<ReportExtras> ForPerformanceAsync(Repository repository, ReportScope scope, ILogger log, CancellationToken token)
    {
        if (scope.InstanceID is not { } instanceID) return ReportExtras.None;
        var window = InsightWindow.For(scope.FromUtc, scope.ToUtc);
        var errors = new List<string>();
        var figures = window.IsTooLong ? Task.FromResult<PerformanceData?>(null) : repository.ReadInstanceAsync<PerformanceData?>(instanceID, (connection, stop) => PerformanceDataRepository.Get(connection, $"{instanceID}", window.EndUtc, window.Hours, window.BaselineWeeks, null,
            Repository.ReportTimeoutSeconds, PerformanceData.PeriodShifts(window.EndUtc, window.Hours, window.BaselineWeeks, scope.Zone), token: stop), token);
        var context = repository.ReadInstanceAsync(instanceID, (connection, stop) => PerformanceInsightsRepository.GetContext(connection, instanceID, window.FromUtc, window.ToUtc, Repository.ReportTimeoutSeconds, stop), token);
        var counters = repository.ReadInstanceAsync(instanceID, (connection, stop) => PerformanceInsightsRepository.GetCounters(connection, instanceID, window.FromUtc, window.ToUtc, Repository.ReportTimeoutSeconds, token: stop), token);
        await Task.WhenAll(figures, context, counters).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); // Each is looked at below
        token.ThrowIfCancellationRequested();

        var performance = await ReadAsync(figures, "CPU, IO and wait figures");
        var insights = PerformanceInsightBuilder.Build(new PerformanceInsightsInput
        {
            InstanceID = instanceID,
            Window = window,
            Performance = performance,
            Context = await ReadAsync(context, "alerts, restarts and changes"),
            Counters = await ReadAsync(counters, "performance counters"),
            TimeZone = scope.Zone,
            Errors = errors
        });
        return new ReportExtras(insights, performance == null || !window.IsCompared ? null : charts => PerformanceBaseline.AddTo(charts, performance, instanceID, window, BaselineSource.Default, scope.Zone));

        async Task<T?> ReadAsync<T>(Task<T> task, string what) where T : class?
        {
            try
            {
                return await task;
            }
            catch (Exception ex) when (ex is not (SessionEndedException or Security.InstanceAccessException))
            {
                log.LogError(ex, "Couldn't read {What} for the insights", what);
                errors.Add($"Couldn't read {what} for the insights.  The details are in the web app's log.");
                return null;
            }
        }
    }

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\((?<url>[^)\s]+)\)")]
    private static partial Regex Link();
}

/// <summary>What was running at a time, with insights on all of it or on the session that is shown</summary>
public sealed class RunningQueriesBehaviour : ReportBehaviour
{
    public override async Task<IReadOnlyList<PerformanceInsightItem>> GetInsightsAsync(Repository repository, ReportRequest request, DataTable table, CancellationToken token)
    {
        // What a session was seen running from one time to another has a row for each time: its session ID opens one of them
        if (!IsOneTime(request)) return [];
        var idle = await repository.GetIdleTransactionThresholdsAsync(token);
        if (!IsSession(request)) return SnapshotInsights.Build(table, idle);
        if (table.Rows.Count == 0) return [];

        var session = table.Rows[0];
        var everything = await repository.QueryAsync(request.Report.QualifiedProcedureName, [new("@InstanceID", request.Values["@InstanceID"]), new("@SnapshotDate", SqlDbType.DateTime2) { Value = request.Values["@SnapshotDate"] }], token);
        bool? hasSnapshotIsolation = null;
        if (SessionInsights.IsBlocking(session) && session["database_name"] is string { Length: > 0 } database)
        {
            var databases = await repository.QueryAsync("dbo.DatabasesAllInfo_Get", [new("@InstanceIDs", $"{request.Values["@InstanceID"]}"), new("@DatabaseName", database)], token);
            if (databases.Rows.Count > 0) hasSnapshotIsolation = databases.Rows[0]["is_read_committed_snapshot_on"] as bool?;
        }
        return SessionInsights.Build(session, SessionPeers.In(everything, session), hasSnapshotIsolation, idle);
    }

    /// <summary>The session ID opens the session, where that isn't what is shown.  What was running from one time to another isn't there to do anything to</summary>
    public override bool HasLink(ReportRequest request, string column) => column switch
    {
        "session_id" => !IsOneSession(request),
        "Kill" or "Live Plan" => IsOneTime(request),
        _ => true
    };

    /// <summary>What a session was doing at each time starts with that, rather than what is the same for all of them</summary>
    public override void Describe(ReportRequest request, ReportScope scope, ReportResultLayout layout)
    {
        if (IsOneTime(request)) return;
        var columns = layout.Columns.Where(c => c.Value.DisplayIndex >= 0).OrderBy(c => Array.IndexOf(FirstOverTime, c.Key) is >= 0 and var first ? first : FirstOverTime.Length + c.Value.DisplayIndex).Select(c => c.Value).ToList();
        for (var i = 0; i < columns.Count; i++) columns[i].DisplayIndex = i;
    }

    public override string? Note(ReportRequest request, ReportScope scope, int rows)
    {
        if (rows > 0 || IsOneTime(request) || request.Values.GetValueOrDefault("@SnapshotDateFrom") is not DateTime from || request.Values.GetValueOrDefault("@SnapshotDateTo") is not DateTime to) return null;
        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope.Zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return $"Session {request.Values["@SessionID"]} isn't in any of the snapshots from {Local(from)} to {Local(to)}.  They are taken at intervals, so a query can start and finish between two of them, and they are only kept for so long.";
    }

    public override DateTime? SnapshotOf(ReportRequest request) => request.Values.GetValueOrDefault("@SnapshotDate") as DateTime?;

    /// <summary>A session isn't in most of them</summary>
    public override bool HasNeighbours(ReportRequest request) => IsOneTime(request) && !IsSession(request);

    public override bool CanCollect(ReportRequest request) => IsOneTime(request);

    public override async Task<SnapshotMove> MoveAsync(Repository repository, ReportRequest request, SnapshotTo to, Func<DateTime, string> format, CancellationToken token)
    {
        var (instanceID, shown) = ((int)request.Values["@InstanceID"]!, (DateTime)request.Values["@SnapshotDate"]!);
        if (IsSession(request))
        {
            var session = Convert.ToInt32(request.Values["@SessionID"]);
            var (seen, latest) = await repository.GetLatestSnapshotsAsync(instanceID, session, token);
            if (seen == null) return new SnapshotMove(null, $"Session {session} isn't in any of the snapshots that are kept.");
            return new SnapshotMove(seen == shown ? null : request.With("@SnapshotDate", seen),
                seen < latest ? $"Session {session} isn't in the latest snapshot, {format(latest.Value)}.  This is the last one that it was in." : seen == shown ? "This is the latest snapshot." : null);
        }
        return await repository.GetSnapshotAsync(instanceID, shown, to, token) is { } other && other != shown
            ? new SnapshotMove(request.With("@SnapshotDate", other))
            : new SnapshotMove(null, to == SnapshotTo.Previous ? "There are no snapshots before this one." : "This is the latest snapshot.");
    }

    private static readonly string[] FirstOverTime = ["SnapshotDateUTC", "session_id", "Duration", "status", "Plan", "wait_type", "wait_time", "wait_resource", "TopSessionWaits", "blocking_session_id", "text", "batch_text", "cpu_time", "logical_reads", "reads", "writes"];

    /// <summary>Is it of one session in one snapshot?</summary>
    internal static bool IsOneSession(ReportRequest request) => IsOneTime(request) && IsSession(request);

    private static bool IsOneTime(ReportRequest request) => request.Values.GetValueOrDefault("@SnapshotDate") is DateTime;

    private static bool IsSession(ReportRequest request) => request.Values.GetValueOrDefault("@SessionID") is not (null or DBNull);
}
