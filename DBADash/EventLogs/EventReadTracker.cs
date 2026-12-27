using System;
using System.Collections.Concurrent;
using System.Linq;

namespace DBADash.EventLogs
{
    /// <summary>
    /// Keeps track of which servers' event logs have been read for the current SQL Server start, and when to try again after a failure.  Identified by the
    /// connection, and the computer that's read.  It's lost when the service restarts, so then only a start in the last <see cref="ReadAfterServiceStart"/> is read.
    /// </summary>
    internal sealed class EventReadTracker
    {
        /// <summary>How long to keep trying to read a server whose event logs can't be read, from the first failure</summary>
        public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

        /// <summary>
        /// Attempts that time out before giving up.  The server does as much work for each one, so it isn't repeated for as long.
        /// They're over about 15 minutes, as the server could have been slow because it had just started.
        /// </summary>
        public const int MaxAttemptsIfSlow = 4;

        /// <summary>
        /// After the service starts, a SQL Server start older than this is assumed to have been read before the service stopped.  One while the service was
        /// stopped is still read, if it was this recent.
        /// </summary>
        public static readonly TimeSpan ReadAfterServiceStart = TimeSpan.FromHours(24);

        /// <summary>The longest wait between attempts.  The wait doubles from 2 minutes after each failure.</summary>
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

        /// <summary>
        /// How early a server can be tried again.  Attempts are made by the scheduled collection, which doesn't start at exactly the same point each time.  Without
        /// this, a collection that starts a moment before the attempt is due leaves it for the next one.
        /// </summary>
        private static readonly TimeSpan RetryTolerance = TimeSpan.FromSeconds(30);

        /// <summary>How long before SQL Server started to look from, or before it was last seen running if that's earlier</summary>
        private static readonly TimeSpan BeforeStart = TimeSpan.FromMinutes(30);

        private static readonly TimeSpan BeforeLastSeen = TimeSpan.FromMinutes(5);

        /// <param name="IsSkipped">The start was before the service started, and too long ago to read</param>
        /// <param name="IsLastSeenKnown">From is based on when it was last seen before the start</param>
        private sealed record InstanceState(long StartTicks, DateTime From, DateTime LastSeen, bool IsSkipped, bool IsLastSeenKnown);

        /// <param name="IsRead">Read at least once.  It could still be read again, for updates</param>
        /// <param name="IsComplete">Doesn't need to be read again, or given up on</param>
        /// <param name="NextAttempt">When to try again after a failure, or to read it again</param>
        /// <param name="Timeouts">Failures where it connected, but reading took too long</param>
        private sealed record ComputerState(long StartTicks, bool IsRead, bool IsComplete, int Failures, DateTime FirstFailure, DateTime NextAttempt, int Timeouts = 0);

        private readonly ConcurrentDictionary<string, InstanceState> instances = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Connection and computer: the SQL Server process it has been read for, or the failed attempts so far</summary>
        private readonly ConcurrentDictionary<(string Key, string Computer), ComputerState> computers = new();

        private static string Key(string key) => key.ToUpperInvariant();

        /// <param name="readAgain">When to read it again, or null if it doesn't need to be</param>
        public void MarkComplete(string key, string computer, long startTicks, DateTime? readAgain = null) =>
            computers[(Key(key), computer)] = new ComputerState(startTicks, true, readAgain == null, 0, default, readAgain ?? default);

        public bool IsAlreadyRead(string key, string computer, long startTicks) =>
            computers.TryGetValue((Key(key), computer), out var state) && state.StartTicks == startTicks && state.IsRead;

        public bool IsReadRequired(string key, string computer, long startTicks, DateTime now) =>
            !(computers.TryGetValue((Key(key), computer), out var state) && state.StartTicks == startTicks && (state.IsComplete || now < state.NextAttempt - RetryTolerance));

        /// <summary>Attempts that have failed in a row for this start</summary>
        public int GetFailures(string key, string computer, long startTicks) =>
            computers.TryGetValue((Key(key), computer), out var state) && state.StartTicks == startTicks ? state.Failures : 0;

        /// <summary>2 minutes after the first failure, doubling each time up to <see cref="MaxRetryDelay"/></summary>
        public static TimeSpan RetryDelay(int failures) => TimeSpan.FromMinutes(Math.Min(2 * Math.Pow(2, Math.Min(failures, 10) - 1), MaxRetryDelay.TotalMinutes));

        /// <summary>Returns true once it's been failing for <see cref="GiveUpAfter"/>, or <see cref="MaxAttemptsIfSlow"/> times if it timed out, so it's time to give up</summary>
        /// <param name="isTimeout">It connected, but reading the logs took too long</param>
        public bool RecordFailure(string key, string computer, long startTicks, DateTime now, bool isTimeout = false)
        {
            var state = computers.AddOrUpdate((Key(key), computer),
                _ => new ComputerState(startTicks, false, false, 1, now, now + RetryDelay(1), isTimeout ? 1 : 0),
                (_, state) => state.StartTicks == startTicks && !state.IsComplete
                    ? state with { Failures = state.Failures + 1, FirstFailure = state.Failures == 0 ? now : state.FirstFailure, NextAttempt = now + RetryDelay(state.Failures + 1), Timeouts = state.Timeouts + (isTimeout ? 1 : 0) }
                    : new ComputerState(startTicks, false, false, 1, now, now + RetryDelay(1), isTimeout ? 1 : 0));
            return now - state.FirstFailure >= GiveUpAfter || state.Timeouts >= MaxAttemptsIfSlow;
        }

        public static string DescribeFailure(Exception error) =>
            "Gave up reading the event logs after trying " + (error is TimeoutException ? $"{MaxAttemptsIfSlow} times: " : $"for {GiveUpAfter.TotalHours} hours: ") +
            (error is AggregateException agg ? string.Join("  ", agg.InnerExceptions.Select(e => e.Message)) : error.Message);

        /// <summary>
        /// When to read from, or null if this start isn't to be read: it's too old to have happened since the service started.  Remembers when the instance
        /// was last seen, in case it took a long time to start.
        /// </summary>
        public DateTime? GetFrom(string key, long startTicks, DateTime startTime, DateTime now)
        {
            var state = instances.AddOrUpdate(key,
                _ => new InstanceState(startTicks, startTime - BeforeStart, now, now - startTime > ReadAfterServiceStart, false),
                (_, state) => state.StartTicks == startTicks
                    ? state with { LastSeen = now }
                    : new InstanceState(startTicks, new DateTime(Math.Min((startTime - BeforeStart).Ticks, (state.LastSeen - BeforeLastSeen).Ticks)), now, false, true));
            return state.IsSkipped ? null : state.From;
        }

        /// <summary>The instance was seen before its last start, so nothing before <see cref="GetFrom"/> is why it stopped.  Not if the service has started since.</summary>
        public bool IsLastSeenKnown(string key) => instances.TryGetValue(key, out var state) && state.IsLastSeenKnown;
    }
}
