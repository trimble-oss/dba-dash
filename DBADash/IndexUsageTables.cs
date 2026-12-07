#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash
{
    /// <summary>
    /// DataSet table names for the IndexUsage collection, in the order SQLIndexUsage.sql returns them.  DBImporter keys off
    /// <see cref="CollectionTableName"/>, so these are also the wire contract.
    ///
    /// <para>The tables are sent to dbo.IndexUsage_Upd together as table-valued parameters, which bind by ordinal rather than
    /// by name - a column added to the collection query must be added in the same position in the matching CREATE TYPE.</para>
    /// </summary>
    public static class IndexUsageTables
    {
        /// <summary>One row: when the collection ran, by the instance's clock, and when the instance started.</summary>
        public const string CollectionTableName = "IndexUsageCollection";

        /// <summary>The databases whose usage is collected, and whether all their rows were sent.</summary>
        public const string DatabasesTableName = "IndexUsageDatabases";

        /// <summary>The usage of each index, from sys.dm_db_index_usage_stats.</summary>
        public const string UsageTableName = "IndexUsage";

        /// <summary>Result sets of SQLIndexUsage.sql, in order.</summary>
        public static readonly string[] TableNames = [CollectionTableName, DatabasesTableName, UsageTableName];

        public const string DatabaseNameColumn = "database_name";

        private static readonly string[] LastUsedColumns = ["last_user_seek", "last_user_scan", "last_user_lookup", "last_user_update"];

        /// <summary>
        /// Rows used no later than this before the collection ran are sent again: the instance records a use as it happens,
        /// so one recorded as the previous collection read the DMV could be missed by both.  Sending one twice changes
        /// nothing - the repository diffs it against what it has.
        /// </summary>
        public static readonly TimeSpan ChangedSinceMargin = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Every row is sent at least this often, changed or not.  Sending only the changed rows relies on every collection
        /// reaching the repository in order: one written to a destination but never imported - or imported after a newer
        /// one, which the repository then ignores - takes with it the use of the indexes used only in its interval, as does
        /// the hour repeated when the instance's clock goes back.  Such an index would look unread until it is read again.
        /// The cumulative counters of a full send put that right, so what can be lost is never more than a day.
        ///
        /// <para>A few hours short of a day, so a daily schedule - the likely one - sends every row every time, rather than
        /// every row or only the changed ones depending on a run's timing or the clocks changing.  Sending only the changed
        /// rows is for a more frequent schedule, where most indexes aren't used between runs.</para>
        /// </summary>
        public static readonly TimeSpan FullSendInterval = TimeSpan.FromHours(20);

        /// <summary>
        /// Removes the databases the filter leaves out, with their rows, and the rows that haven't changed since the previous
        /// collection: an index not used since then has nothing to add, and most of an instance's indexes aren't used in an
        /// hour.  A database the previous collection didn't send - new, or newly included - has all its rows sent, so the
        /// repository knows its usage from the start, and every row is sent once every <see cref="FullSendInterval"/>.
        /// Returns what to pass as <paramref name="previous"/> next time, once this collection has been written.
        /// </summary>
        /// <param name="previous">What the previous collection sent, or null to send every row - the first since the service started</param>
        public static IndexUsageSent Apply(DataTable collection, DataTable databases, DataTable usage, DatabaseNameFilter filter, IndexUsageSent? previous)
        {
            var collectedLocal = Convert.ToDateTime(collection.Rows[0]["collected_local"]);
            var isFullSend = previous == null || IsFullSendDue(previous.FullSentLocal, collectedLocal);
            // Every row, as the first collection sends them, when a full send is due
            var changedSince = isFullSend ? null : previous;
            if (changedSince != null)
            {
                collection.Rows[0]["since_local"] = changedSince.SinceLocal;
            }

            var partial = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in databases.Rows.Cast<DataRow>().ToList())
            {
                var name = (string)row[DatabaseNameColumn];
                if (!filter.IsMatch(name))
                {
                    databases.Rows.Remove(row);
                }
                else if (changedSince != null && changedSince.Databases.Contains(name))
                {
                    row["all_rows"] = false;
                    partial.Add(name);
                }
            }

            var sent = databases.Rows.Cast<DataRow>().Select(r => (string)r[DatabaseNameColumn]).ToHashSet(StringComparer.Ordinal);
            foreach (var row in usage.Rows.Cast<DataRow>().ToList())
            {
                var name = (string)row[DatabaseNameColumn];
                if (!sent.Contains(name) || (partial.Contains(name) && !IsUsedSince(row, changedSince!.SinceLocal)))
                {
                    usage.Rows.Remove(row);
                }
            }

            return new IndexUsageSent(collectedLocal - ChangedSinceMargin, sent, isFullSend ? collectedLocal : previous!.FullSentLocal);
        }

        /// <summary>
        /// A full send is due once <see cref="FullSendInterval"/> has passed on the instance's clock - or if that clock is now
        /// well before the last one, set back or another instance answering, so the times can't be compared.  Not for the
        /// hour the clocks go back, which is caught up by the next full send.
        /// </summary>
        private static bool IsFullSendDue(DateTime fullSentLocal, DateTime collectedLocal)
        {
            var elapsed = collectedLocal - fullSentLocal;
            return elapsed >= FullSendInterval || elapsed < TimeSpan.FromHours(-2);
        }

        private static bool IsUsedSince(DataRow row, DateTime sinceLocal) =>
            LastUsedColumns.Any(c => row[c] is DateTime d && d >= sinceLocal);
    }

    /// <summary>
    /// What the IndexUsage collection last sent: rows changed since <paramref name="SinceLocal"/> (the instance's clock) are
    /// sent next time, all rows of a database not in <paramref name="Databases"/>, and every row once
    /// <see cref="IndexUsageTables.FullSendInterval"/> has passed since <paramref name="FullSentLocal"/>, when every row was
    /// last sent.  Held by the service between runs, and only replaced once the collection is written.
    /// </summary>
    public sealed record IndexUsageSent(DateTime SinceLocal, IReadOnlySet<string> Databases, DateTime FullSentLocal);
}
