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
        /// Removes the databases the filter leaves out, with their rows, and the rows that haven't changed since the previous
        /// collection: an index not used since then has nothing to add, and most of an instance's indexes aren't used in an
        /// hour.  A database the previous collection didn't send - new, or newly included - has all its rows sent, so the
        /// repository knows its usage from the start.  Returns what to pass as <paramref name="previous"/> next time, once
        /// this collection has been written.
        /// </summary>
        /// <param name="previous">What the previous collection sent, or null to send every row - the first since the service started</param>
        public static IndexUsageSent Apply(DataTable collection, DataTable databases, DataTable usage, DatabaseNameFilter filter, IndexUsageSent? previous)
        {
            var collectedLocal = Convert.ToDateTime(collection.Rows[0]["collected_local"]);
            if (previous != null)
            {
                collection.Rows[0]["since_local"] = previous.SinceLocal;
            }

            var partial = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in databases.Rows.Cast<DataRow>().ToList())
            {
                var name = (string)row[DatabaseNameColumn];
                if (!filter.IsMatch(name))
                {
                    databases.Rows.Remove(row);
                }
                else if (previous != null && previous.Databases.Contains(name))
                {
                    row["all_rows"] = false;
                    partial.Add(name);
                }
            }

            var sent = databases.Rows.Cast<DataRow>().Select(r => (string)r[DatabaseNameColumn]).ToHashSet(StringComparer.Ordinal);
            foreach (var row in usage.Rows.Cast<DataRow>().ToList())
            {
                var name = (string)row[DatabaseNameColumn];
                if (!sent.Contains(name) || (partial.Contains(name) && !IsUsedSince(row, previous!.SinceLocal)))
                {
                    usage.Rows.Remove(row);
                }
            }

            return new IndexUsageSent(collectedLocal - ChangedSinceMargin, sent);
        }

        private static bool IsUsedSince(DataRow row, DateTime sinceLocal) =>
            LastUsedColumns.Any(c => row[c] is DateTime d && d >= sinceLocal);
    }

    /// <summary>
    /// What the IndexUsage collection last sent: rows changed since <paramref name="SinceLocal"/> (the instance's clock) are
    /// sent next time, all rows of a database not in <paramref name="Databases"/>.  Held by the service between runs, and
    /// only replaced once the collection is written.
    /// </summary>
    public sealed record IndexUsageSent(DateTime SinceLocal, IReadOnlySet<string> Databases);
}
