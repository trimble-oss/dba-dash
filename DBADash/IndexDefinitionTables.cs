#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DBADash
{
    /// <summary>
    /// DataSet table names for the IndexDefinitions collection - see <see cref="IndexDefinitionCollector"/>.  DBImporter keys
    /// off <see cref="DatabasesTableName"/>, so these are also the wire contract.
    ///
    /// <para>The tables are sent to dbo.IndexDefinitions_Upd together as table-valued parameters, which bind by ordinal rather
    /// than by name - a column added to SQLIndexDefinitions.sql must be added in the same position in the matching CREATE
    /// TYPE, after the database_name the collector puts first.</para>
    /// </summary>
    public static class IndexDefinitionTables
    {
        /// <summary>One row for each database visited, with how it went - see <see cref="IndexDefinitionStatus"/>.</summary>
        public const string DatabasesTableName = "IndexDefinitionDatabases";

        /// <summary>The indexes of the databases whose definitions are sent.</summary>
        public const string IndexesTableName = "IndexDefinitions";

        /// <summary>The columns of those indexes.</summary>
        public const string ColumnsTableName = "IndexDefinitionColumns";

        public static readonly string[] TableNames = [DatabasesTableName, IndexesTableName, ColumnsTableName];

        public const string DatabaseNameColumn = "database_name";

        /// <summary>
        /// Unchanged definitions are sent again after this long anyway: the sizes are refreshed, and a repository that lost them
        /// - restored, or the instance removed and collected again - gets them back without waiting for an index to change.
        /// </summary>
        public const int RefreshMinutes = 1440;

        /// <summary>Size columns of the indexes table: they change all the time, so aren't part of the definition's hash.</summary>
        private static readonly HashSet<string> SizeColumns = new(StringComparer.OrdinalIgnoreCase) { "row_count", "used_pages", "reserved_pages" };

        /// <summary>
        /// A hash of a database's index definitions - everything collected but the sizes - so the collector can tell whether
        /// they have changed since they were last sent.  The rows are taken in key order, so the order the server returned
        /// them in doesn't matter.
        /// </summary>
        public static byte[] DefinitionHash(DataTable indexes, DataTable columns)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Append(hash, indexes, ["object_id", "index_id"]);
            Append(hash, columns, ["object_id", "index_id", "index_column_id"]);
            return hash.GetHashAndReset();
        }

        private static void Append(IncrementalHash hash, DataTable table, string[] key)
        {
            var columns = table.Columns.Cast<DataColumn>().Where(c => !SizeColumns.Contains(c.ColumnName) && c.ColumnName != DatabaseNameColumn).ToList();
            IEnumerable<DataRow> rows = table.Rows.Cast<DataRow>();
            IOrderedEnumerable<DataRow>? ordered = null;
            foreach (var k in key)
            {
                ordered = ordered == null ? rows.OrderBy(r => Convert.ToInt64(r[k], CultureInfo.InvariantCulture)) : ordered.ThenBy(r => Convert.ToInt64(r[k], CultureInfo.InvariantCulture));
            }

            var sb = new StringBuilder();
            sb.Append(table.TableName).Append('\u001D');
            foreach (var c in columns) sb.Append(c.ColumnName).Append('\u001F');
            foreach (var row in ordered ?? rows)
            {
                sb.Append('\u001E');
                foreach (var c in columns)
                {
                    sb.Append(row[c] is DBNull ? "\u0000" : Convert.ToString(row[c], CultureInfo.InvariantCulture)).Append('\u001F');
                }

                if (sb.Length > 8192)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
                    sb.Clear();
                }
            }

            hash.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        /// <summary>The status table, empty, with the columns of the dbo.IndexDefinitionDatabases type in order.</summary>
        public static DataTable NewDatabasesTable()
        {
            var dt = new DataTable(DatabasesTableName);
            dt.Columns.Add(DatabaseNameColumn, typeof(string));
            dt.Columns.Add("status", typeof(byte));
            dt.Columns.Add("status_message", typeof(string));
            dt.Columns.Add("index_count", typeof(int));
            dt.Columns.Add("definition_hash", typeof(byte[]));
            dt.Columns.Add("duration_ms", typeof(int));
            return dt;
        }
    }

    /// <summary>How the IndexDefinitions collection went for a database.  Stored in dbo.IndexDefinitionDatabases.</summary>
    public enum IndexDefinitionStatus : byte
    {
        /// <summary>Its definitions were read and sent.</summary>
        Collected = 0,

        /// <summary>Its definitions were read, and were the same as last sent - so weren't sent again.</summary>
        Unchanged = 1,

        /// <summary>It has more indexes than the collection reads from one database - see <see cref="IndexDefinitionLimits.MaxIndexesPerDatabase"/>.</summary>
        TooManyIndexes = 2,

        /// <summary>Reading it failed: a lock it waited too long for, a timeout, no access.</summary>
        Error = 3
    }

    /// <summary>
    /// What the IndexDefinitions collection last sent for a database, and when it last visited it.  Held by the service between
    /// runs, so unchanged definitions aren't sent again, and the databases visited least recently are visited first.
    /// </summary>
    public sealed record IndexDefinitionsSent(byte[]? Hash, DateTime? SentUtc, DateTime CheckedUtc)
    {
        /// <summary>True when these are the definitions last sent, recently enough not to send them again.</summary>
        public bool IsUnchanged(byte[] hash, DateTime nowUtc) =>
            Hash != null && SentUtc > nowUtc.AddMinutes(-IndexDefinitionTables.RefreshMinutes) && Hash.AsSpan().SequenceEqual(hash);
    }

    /// <summary>
    /// The IndexDefinitions collection's protections: it visits every database, and a database can hold tens of thousands of
    /// indexes - see <see cref="CollectionConfig.IndexDefinitionsMaxDatabases"/> and the settings after it.
    /// </summary>
    public sealed class IndexDefinitionLimits
    {
        /// <summary>Databases visited at most in a run, least recently visited first.  0 is no limit.</summary>
        public int MaxDatabases { get; init; } = CollectionConfig.DefaultIndexDefinitionsMaxDatabases;

        /// <summary>A database with more indexes than this is skipped, and reported as skipped.  0 is no limit.</summary>
        public int MaxIndexesPerDatabase { get; init; } = CollectionConfig.DefaultIndexDefinitionsMaxIndexesPerDatabase;

        /// <summary>No database is started after this long; the ones left are visited first next time.  0 is no limit.</summary>
        public int TimeLimitSeconds { get; init; } = CollectionConfig.DefaultIndexDefinitionsTimeLimitSeconds;

        /// <summary>Command timeout for one database.</summary>
        public int DatabaseCommandTimeoutSeconds { get; init; } = 60;

        /// <summary>How long to wait on a lock - a schema lock held by an index rebuild, say - before skipping the database.</summary>
        public int LockTimeoutMs { get; init; } = 5000;
    }
}
