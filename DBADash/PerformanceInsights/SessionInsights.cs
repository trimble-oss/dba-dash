using Humanizer;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using static DBADash.PerformanceInsights.QueryInsights;

namespace DBADash.PerformanceInsights
{
    /// <summary>What the other sessions of a running queries snapshot say about one of them</summary>
    /// <param name="MemoryGrantWaiters">Others that are queued for a memory grant</param>
    /// <param name="AllocationContention">Others waiting on allocation pages (PFS/GAM/SGAM) in the same database, so it isn't an isolated blip</param>
    /// <param name="BlockedReaders">Sessions it blocks directly that are reading under Read Committed, which RCSI could unblock</param>
    /// <param name="IsBlockedByReader">
    /// It is blocked by a session reading under Read Committed, which wouldn't take shared locks under RCSI - so RCSI helps even if this one is a writer
    /// </param>
    public sealed record SessionPeers(int MemoryGrantWaiters, int AllocationContention, int BlockedReaders, bool IsBlockedByReader)
    {
        /// <summary>Where there is only the session itself</summary>
        public static readonly SessionPeers None = new(0, 0, 0, false);

        /// <param name="snapshot">All of the sessions at the time</param>
        /// <param name="session">The one it is about, which can be from another table</param>
        public static SessionPeers In(DataTable snapshot, DataRow session)
        {
            var sessionId = Int(session, "session_id");
            var (waitDatabaseId, waitDb, blockedBy) = (Int(session, "wait_database_id"), Str(session, "wait_db"), Int(session, "blocking_session_id"));
            var rows = snapshot.AsEnumerable().ToList();
            var others = rows.Where(r => Int(r, "session_id") != sessionId).ToList();
            return new SessionPeers(
                others.Count(r => string.Equals(Str(r, "wait_type"), "RESOURCE_SEMAPHORE", StringComparison.OrdinalIgnoreCase)),
                others.Count(r => IsAllocationContention(Str(r, "page_type"), Str(r, "wait_type")) && IsSameDatabase(r)),
                rows.Count(r => Int(r, "blocking_session_id") == sessionId && IsReader(r)),
                blockedBy != 0 && rows.Any(r => Int(r, "session_id") == blockedBy && IsReader(r)));

            bool IsSameDatabase(DataRow row) => waitDatabaseId > 0 && snapshot.Columns.Contains("wait_database_id")
                ? Int(row, "wait_database_id") == waitDatabaseId
                : waitDb.Length > 0 && string.Equals(Str(row, "wait_db"), waitDb, StringComparison.OrdinalIgnoreCase);

            // Without the isolation level it could be Read Committed, which SQL Server reports even when RCSI is on
            bool IsReader(DataRow row) => IsReadCommand(Str(row, "command")) &&
                (!snapshot.Columns.Contains("transaction_isolation_level") || IsReadCommittedIsolation(Str(row, "transaction_isolation_level")));
        }
    }

    /// <summary>
    /// Insights for one session in a running queries snapshot: blocking, open transactions, waits and memory grants.  See
    /// <see cref="SnapshotInsights"/> for the snapshot as a whole.
    /// </summary>
    public static class SessionInsights
    {
        /// <summary>Inspect the row and surface any notable issues (blocking, sleeping open transactions, memory waits, etc.).</summary>
        /// <param name="row">The session, in a running queries snapshot</param>
        /// <param name="peers">What the rest of the snapshot says about it</param>
        /// <param name="rcsiEnabled">Whether its database has read committed snapshot isolation.  Null if that isn't known</param>
        /// <param name="idle">When a sleeping session with an open transaction is a problem</param>
        /// <returns>Always at least one: how the session is, if there is nothing wrong with it</returns>
        public static List<PerformanceInsightItem> Build(DataRow row, SessionPeers peers, bool? rcsiEnabled, IdleTransactionThresholds idle)
        {
            var list = new List<PerformanceInsightItem>();

            var blockingSessionId = Int(row, "blocking_session_id");
            var blockCount = Int(row, "BlockCount");
            var blockCountRecursive = Math.Max(Int(row, "BlockCountRecursive"), blockCount);
            var openTran = Int(row, "open_transaction_count");
            var isSleeping = string.Equals(Str(row, "status"), "sleeping", StringComparison.OrdinalIgnoreCase);
            var isSleepingBlocking = isSleeping && openTran > 0 && blockCountRecursive > 0;
            var waitType = Str(row, "wait_type").ToUpperInvariant();

            // Allocation-page (PFS/GAM/SGAM) latch contention. Detected early because RCSI advice doesn't apply to it -
            // RCSI only helps reader/writer lock blocking, not allocation-page latch contention.
            var pageType = Str(row, "page_type");
            var isAllocationPage = IsAllocationContention(pageType, waitType);

            // Cases where the RCSI recommendation shouldn't be shown even when there is reader/writer blocking:
            //  - allocation-page latch contention (see above) - RCSI only relieves row/key lock blocking
            //  - system databases (master/model/msdb/tempdb) - RCSI there is managed by SQL Server and shouldn't be changed
            //  - the blocking is a compile lock (serialized plan compilation) - RCSI has no effect on it
            var rcsiNotApplicable = isAllocationPage || IsSystemDatabase(row) || Bool(row, "wait_is_compile");

            // The current wait time for this query.  A longer wait is a stronger signal, so it feeds both the wording and the severity.
            // The point at which a wait becomes "critical" depends on the wait type (see WaitSeverity thresholds).
            var waitMs = Dbl(row, "wait_time");
            var waited = WaitedSuffix(waitMs);

            // This query is blocked by a transaction that has no session (orphaned DTC / deferred recovery).
            // -4/-5 are page latch waits where the latch owner isn't known/tracked - not blocking, so not reported here.
            var specialBlocker = SpecialBlockerDescription(blockingSessionId);
            if (specialBlocker != null)
            {
                list.Add(Item(InsightLevel.Critical, $"This query is blocked by {specialBlocker}{waited}."));
            }

            // This query is blocked by another session
            if (blockingSessionId > 0)
            {
                var blocked = Item(InsightLevel.Critical, $"This query is blocked by session [{blockingSessionId}](action:open-blocker){waited}.");
                blocked.Links.Add(new InsightLink { Key = "open-blocker", SessionID = blockingSessionId });
                list.Add(blocked);
                // RCSI helps in both directions: when this query is a reader blocked by a writer (this query is a
                // Read Committed read), and when this query is blocked by a reader (the blocker is a Read Committed
                // read that under RCSI wouldn't take shared locks) - so a writer blocked by a SELECT/CONDITIONAL qualifies too.
                // RCSI only changes the default Read Committed isolation level.  Higher levels, Snapshot and locking hints aren't helped by it.
                var thisQueryIsBlockedReader = IsReadCommand(Str(row, "command")) && IsReadCommittedIsolation(Str(row, "transaction_isolation_level"));
                if ((thisQueryIsBlockedReader || peers.IsBlockedByReader) && rcsiEnabled != true && !rcsiNotApplicable)
                {
                    list.Add(RcsiInsight());
                }
            }

            // This query is blocking others (the sleeping + blocking case is described in the sleeping section below)
            if (blockCountRecursive > 0)
            {
                var blockWait = BlockWaitSuffix(row);
                if (!isSleepingBlocking)
                {
                    var rootNote = Bool(row, "IsRootBlocker")
                        ? " This query is the root blocker (it is not itself blocked)."
                        : string.Empty;
                    list.Add(Item(InsightLevel.Critical,
                        $"This query is blocking {Pluralize(blockCountRecursive, "query", "queries")}{blockWait}.{rootNote}"));
                }

                // The RCSI advice depends on the blocked victims being readers
                if (peers.BlockedReaders > 0 && rcsiEnabled != true && !rcsiNotApplicable)
                {
                    list.Add(RcsiInsight());
                }
            }

            // Sleeping session - always report how long it's been sleeping, escalating emphasis the longer it has been idle
            if (isSleeping)
            {
                var idleSec = Dbl(row, "sleeping_session_idle_time_sec");
                var idleText = Str(row, "sleeping_session_idle_time");
                if (string.IsNullOrEmpty(idleText))
                {
                    idleText = TimeSpan.FromSeconds(idleSec).Humanize(precision: 2, maxUnit: TimeUnit.Day);
                }

                var idleSeverity = idle.LevelFor(idleSec);

                if (isSleepingBlocking)
                {
                    list.Add(Item(InsightLevel.Critical,
                        $"This session is sleeping (idle for {idleText}) and blocking {Pluralize(blockCountRecursive, "query", "queries")}{BlockWaitSuffix(row)}. SQL Server is waiting for the application to submit more work while a transaction has been left open, causing blocking for other queries."));
                }
                else if (openTran > 0)
                {
                    // Idle + open transaction is a risk regardless, but emphasise when it's been idle a long time
                    var severity = idleSeverity == InsightLevel.Info ? InsightLevel.Warning : idleSeverity;
                    list.Add(Item(severity,
                        $"This session is sleeping with an open transaction and has been idle for {idleText}. This can cause blocking or prevent transaction log truncation. Sleeping sessions with open transactions usually indicate an application issue."));
                }
                else
                {
                    list.Add(Item(idleSeverity,
                        $"This session is sleeping and has been idle for {idleText}."));
                }
            }

            // Wait resource: tempdb / allocation page contention
            if (isAllocationPage)
            {
                var isTempDb = IsTempDbWait(row);
                var db = isTempDb ? "tempdb" : string.IsNullOrEmpty(Str(row, "wait_db")) ? "a database" : Str(row, "wait_db");
                // Allocation contention happens in user databases too (heavy concurrent inserts), so the remediation differs from tempdb.
                var remedy = isTempDb
                    ? " Common solutions include ensuring tempdb has multiple, evenly-sized data files, tuning the workload to write less data to tempdb, and updating to a later CU / version of SQL Server."
                    : " Common solutions include adding more, evenly-sized data files to the filegroup, spreading the inserts across multiple objects, and avoiding sequential/hotspot inserts into a single heap or clustered index.";

                // Judge how significant this looks. A single allocation-page hit with no actual wait time and no other
                // sessions hitting allocation contention in the same database is most likely a transient blip.
                var widespread = peers.AllocationContention >= AllocationContentionWaiterThreshold;
                var otherWaitersNote = peers.AllocationContention > 0
                    ? $" {(peers.AllocationContention == 1 ? "1 other query in this snapshot is" : $"{peers.AllocationContention} other queries in this snapshot are")} also waiting on allocation pages in {db}."
                    : $" No other queries in this snapshot are waiting on allocation pages in {db}.";

                if (waitMs <= 0 && !widespread)
                {
                    // Not actually waiting and not widespread - surface for awareness only.
                    list.Add(Item(InsightLevel.Info,
                        $"This query is on a {pageType} allocation page in {db} but has no recorded wait time.{otherWaitersNote} This looks like a transient blip rather than sustained allocation contention and can probably be ignored."));
                }
                else
                {
                    // Escalate to critical for a long wait; otherwise warn (widespread or a measurable wait).
                    var severity = waitMs >= AllocationCriticalMs ? InsightLevel.Critical : InsightLevel.Warning;
                    list.Add(Item(severity,
                        $"This query is waiting on a {pageType} allocation page in {db}{waited}, which looks like allocation contention.{otherWaitersNote}{remedy}"));
                }
            }
            else if (IsTempDbWait(row) && IsPageLatchWait(waitType))
            {
                // Lock waits on tempdb objects are blocking (covered above) and PAGEIOLATCH is I/O - neither is tempdb contention.
                list.Add(Item(WaitSeverity(waitMs, TempDbCriticalMs),
                    $"This query is waiting on a page latch in tempdb ({WaitTypeLink(waitType)}){waited}. {TempDbPageLatchExplanation} See Wait Resource for the exact resource."));
            }

            // Compilation waits
            if (Bool(row, "wait_is_compile"))
            {
                list.Add(Item(WaitSeverity(waitMs, CompileLockCriticalMs),
                    $"This query is blocked waiting on a compile lock{waited}. {CompileLockExplanation}"));
            }
            if (waitType == "RESOURCE_SEMAPHORE_QUERY_COMPILE")
            {
                list.Add(Item(WaitSeverity(waitMs, CompileMemoryCriticalMs),
                    $"This query is waiting for memory to compile its plan ({WaitTypeLink(waitType)}){waited}. {CompileMemoryExplanation}"));
            }

            // Waiting for a memory grant to run
            if (waitType == "RESOURCE_SEMAPHORE")
            {
                list.Add(Item(WaitSeverity(waitMs, MemoryGrantCriticalMs),
                    $"This query is in a queue waiting for a memory grant before it can run ({WaitTypeLink(waitType)}){waited}. Look for queries running with large memory grants and reduce them (e.g. eliminate unnecessary sorts) or consider adding more memory."));
            }

            // Running with a large memory grant - a common cause of RESOURCE_SEMAPHORE waits for other queries.
            // This is only a warning unless other queries are actually queued waiting for memory (RESOURCE_SEMAPHORE).
            if (Dbl(row, "granted_query_memory_kb") >= LargeMemoryGrantKB)
            {
                var grantKb = Dbl(row, "granted_query_memory_kb");
                var grantText = HumanizeKb(grantKb);
                var waiterNote = peers.MemoryGrantWaiters > 0
                    ? $" {(peers.MemoryGrantWaiters == 1 ? "1 other query is" : $"{peers.MemoryGrantWaiters} other queries are")} currently queued waiting for a memory grant ({WaitTypeLink("RESOURCE_SEMAPHORE")}), so this grant may be contributing to memory pressure."
                    : string.Empty;
                list.Add(Item(peers.MemoryGrantWaiters > 0 ? InsightLevel.Critical : InsightLevel.Warning,
                    $"This query has a large memory grant of {grantText}.{waiterNote} Right-sizing a memory grant is a balance: too small a grant can slow this query (sorts and hashes spill to tempdb), while too large a grant reserves memory that other queries can't use and can lead to RESOURCE_SEMAPHORE waits. If the grant is over-sized, consider reducing it by removing unnecessary sorts (an appropriate index can allow SQL Server to return rows in order without a sort operator), improving cardinality estimates, or adding more memory. As a last resort, query hints (e.g. MAX_GRANT_PERCENT) or Resource Governor can be used to cap memory grants."));
            }

            // Client not consuming results fast enough
            if (waitType == "ASYNC_NETWORK_IO")
            {
                list.Add(Item(WaitSeverity(waitMs, AsyncNetworkIoCriticalMs),
                    $"This query is waiting on {WaitTypeLink(waitType)}{waited}. This usually means the client application isn't consuming the results fast enough (for example processing rows one at a time, or a slow/overloaded client) rather than a SQL Server problem. Review how the application reads results and consider returning less data."));
            }

            // Service Broker RECEIVE waiting on an empty queue - expected idle behaviour, not a problem
            if (waitType == "BROKER_RECEIVE_WAITFOR")
            {
                list.Add(Item(InsightLevel.Info,
                    $"This is a Service Broker query waiting for a message to arrive on the queue ({WaitTypeLink(waitType)}){waited}. It occurs when the queue is empty and the RECEIVE is waiting for the next message - this is normal idle behaviour and doesn't indicate a problem that needs fixing."));
            }

            // WAITFOR - a deliberate, user-initiated delay in the query itself
            if (waitType == "WAITFOR")
            {
                list.Add(Item(InsightLevel.Info,
                    $"This query is executing a WAITFOR statement ({WaitTypeLink(waitType)}){waited} - a deliberate, user-initiated delay coded into the query (WAITFOR DELAY / WAITFOR TIME). It isn't consuming CPU while it waits and is usually intentional, so it often needs no action. However, it could be worth reviewing whether the wait is needed."));
            }

            // Implicit transactions
            if (Bool(row, "is_implicit_transaction"))
            {
                list.Add(Item(InsightLevel.Warning,
                    "This session is using implicit transactions, which are best avoided. Transactions can be started without an explicit BEGIN TRAN and may be left open unintentionally, causing blocking or log growth."));
            }

            // When nothing notable was detected, describe the current state of the query instead of a generic
            // "no issues" message so the user still gets useful context about what the session is doing.
            if (list.Count == 0)
            {
                list.Add(BuildStatusInsight(row, waitType, waited));
            }

            return list;
        }

        /// <summary>
        /// Describe the current execution state of the session (running / runnable / suspended / etc.) as an
        /// informational insight. Used when no specific issue was detected so the user still gets context.
        /// See https://dba.stackexchange.com/questions/211034 for the meaning of these statuses.
        /// </summary>
        private static PerformanceInsightItem BuildStatusInsight(DataRow row, string waitType, string waited)
        {
            var status = Str(row, "status").ToLowerInvariant();
            switch (status)
            {
                case "running":
                    return Item(InsightLevel.Info,
                        "The query is currently running - it is actively executing on a scheduler (CPU).");

                case "runnable":
                    return Item(InsightLevel.Info,
                        "The query is currently in a runnable state. It has everything it needs to run and is briefly waiting in the runnable queue for its turn (a quantum) on the scheduler (CPU). This is a normal part of query execution.");

                case "suspended":
                    if (!string.IsNullOrEmpty(waitType))
                    {
                        return Item(InsightLevel.Info,
                            $"The query is currently suspended, waiting on {WaitTypeLink(waitType)}{waited}.");
                    }
                    return Item(InsightLevel.Info,
                        $"The query is currently suspended{waited}. It is waiting for a resource to become available before it can continue.");

                case "background":
                    return Item(InsightLevel.Info,
                        "This is a background task run by SQL Server itself rather than a user query.");

                default:
                    return Item(InsightLevel.Info, "No issues were automatically detected for this query.");
            }
        }

        // Shared RCSI recommendation, used both when this query is a blocked reader and when it is a writer blocking
        // readers. Kept in one place so the wording stays consistent. The message carries a clickable footnote link
        // that discloses the cases the gating logic can't detect (e.g. SELECTs with locking hints such as
        // HOLDLOCK/UPDLOCK/XLOCK, which still block under RCSI) - detecting those reliably would require parsing the
        // query text, so we disclose instead of over-engineering the detection.
        private const string RcsiRecommendation =
            "Read Committed Snapshot Isolation level (RCSI) can eliminate reader/writer blocking. It's not enabled for this database and it could prevent blocking occurrences similar to this one.\u207D[\u00B9](action:rcsi-caveat)\u207E Although RCSI is beneficial for most workloads, it does have a cost associated with it and for existing databases it will require careful evaluation.";

        private const string RcsiCaveat =
            "The detection logic for this recommendation isn't accurate in all scenarios. In particular, RCSI won't relieve blocking where a query uses locking hints (e.g. HOLDLOCK, UPDLOCK, XLOCK), as these aren't visible to the detection logic.";

        /// <summary>The RCSI insight and its footnote, for both directions of blocking</summary>
        private static PerformanceInsightItem RcsiInsight()
        {
            var item = Item(InsightLevel.Warning, RcsiRecommendation);
            item.Links.Add(new InsightLink { Key = "rcsi-caveat", Tooltip = RcsiCaveat });
            return item;
        }

        /// <summary>" for X" suffix describing the total wait time of the sessions blocked by this query.</summary>
        private static string BlockWaitSuffix(DataRow row)
        {
            var ms = Dbl(row, "BlockWaitTimeRecursiveMs");
            var human = HumanizeMs(ms);
            return human == null ? string.Empty : $" for a total of {human}";
        }

        private static readonly HashSet<string> SystemDatabaseNames =
            new(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb", "tempdb" };

        /// <summary>
        /// True when the session's database is a system database (master/model/msdb/tempdb). RCSI advice is
        /// suppressed for these - their isolation behaviour is managed by SQL Server and shouldn't be reconfigured.
        /// </summary>
        private static bool IsSystemDatabase(DataRow row)
        {
            var dbId = Int(row, "database_id");
            if (dbId is >= 1 and <= 4) return true; // master=1, tempdb=2, model=3, msdb=4
            return SystemDatabaseNames.Contains(Str(row, "database_name"));
        }

        private static bool IsTempDbWait(DataRow row) =>
            Int(row, "wait_database_id") == 2 ||
            string.Equals(Str(row, "wait_db"), "tempdb", StringComparison.OrdinalIgnoreCase);

        /// <summary>True when this session is involved in blocking (blocked and/or blocking others).</summary>
        public static bool IsBlocking(DataRow row) =>
            Int(row, "blocking_session_id") > 0 ||
            Int(row, "BlockCount") > 0 ||
            Int(row, "BlockCountRecursive") > 0;

        private static PerformanceInsightItem Item(InsightLevel level, string text) => new() { Level = level, Text = text };
    }
}
