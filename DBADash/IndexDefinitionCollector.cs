#nullable enable
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash
{
    /// <summary>
    /// The IndexDefinitions collection: the indexes of each database on an instance - SQLIndexDefinitions.sql, run in each.
    ///
    /// <para>The heaviest of the index collections, as it visits every database, so it is disabled by default and limited
    /// (<see cref="IndexDefinitionLimits"/>): the databases to visit (<see cref="DBADashSource.IndexDatabases"/>, checked here
    /// rather than on the instance), how many, for how long in all and for each, how many indexes one may have, and how long
    /// to wait on a lock.  A database that fails or is skipped is reported as such, and the next one visited.</para>
    ///
    /// <para>A database's definitions are only sent when they have changed since they were last sent, or a day has passed -
    /// see <see cref="IndexDefinitionsSent"/>, which the service holds between runs.  The databases visited least recently are
    /// visited first, so a run cut short by the time limit is carried on by the next.</para>
    /// </summary>
    public static class IndexDefinitionCollector
    {
        public sealed class Result
        {
            public required DataTable Databases { get; init; }

            public required DataTable Indexes { get; init; }

            public required DataTable Columns { get; init; }

            /// <summary>What was sent for each database, and when each was visited - for the next run.</summary>
            public required Dictionary<string, IndexDefinitionsSent> Sent { get; init; }

            /// <summary>Databases to visit that weren't: over <see cref="IndexDefinitionLimits.MaxDatabases"/>, or out of time.</summary>
            public int NotVisited { get; init; }

            public bool TimeLimitReached { get; init; }
        }

        /// <param name="cn">An open connection to the instance - or, for an Azure DB, to the database, which is the only one visited</param>
        /// <param name="previous">What was sent for each database by the previous run, or null to send them all</param>
        public static async Task<Result> CollectAsync(SqlConnection cn, bool isAzureDB, DatabaseNameFilter filter, IndexDefinitionLimits limits,
            IReadOnlyDictionary<string, IndexDefinitionsSent>? previous, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            previous ??= new Dictionary<string, IndexDefinitionsSent>();
            var databases = (await DatabasesAsync(cn, isAzureDB, cancellationToken)).Where(filter.IsMatch).ToList();
            // Least recently visited first - never visited before all - so a run cut short is carried on by the next
            var ordered = databases.OrderBy(d => previous.TryGetValue(d, out var p) ? p.CheckedUtc : DateTime.MinValue).ThenBy(d => d, StringComparer.Ordinal).ToList();
            var toVisit = limits.MaxDatabases > 0 ? ordered.Take(limits.MaxDatabases).ToList() : ordered;

            var status = IndexDefinitionTables.NewDatabasesTable();
            DataTable? indexes = null;
            DataTable? columns = null;
            // Kept for the databases there still are, whether visited this time or not
            var sent = previous.Where(p => databases.Contains(p.Key, StringComparer.Ordinal)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            var total = Stopwatch.StartNew();
            var visited = 0;
            var timeLimitReached = false;
            foreach (var database in toVisit)
            {
                if (limits.TimeLimitSeconds > 0 && total.Elapsed.TotalSeconds >= limits.TimeLimitSeconds)
                {
                    timeLimitReached = true;
                    break;
                }

                visited++;
                previous.TryGetValue(database, out var last);
                var sw = Stopwatch.StartNew();
                try
                {
                    if (cn.State != ConnectionState.Open)
                    {
                        // A failure that closed it - a command timeout can
                        await cn.OpenAsync(cancellationToken);
                    }

                    if (!isAzureDB)
                    {
                        await cn.ChangeDatabaseAsync(database, cancellationToken);
                    }

                    var ds = await ReadAsync(cn, limits, cancellationToken);
                    var indexCount = Convert.ToInt32(ds.Tables[0].Rows[0][0]);
                    if (ds.Tables.Count < 3)
                    {
                        status.Rows.Add(database, (byte)IndexDefinitionStatus.TooManyIndexes,
                            $"{indexCount:N0} indexes - more than the {limits.MaxIndexesPerDatabase:N0} the collection reads from one database.  Not collected.",
                            indexCount, DBNull.Value, (int)sw.ElapsedMilliseconds);
                        sent[database] = (last ?? new IndexDefinitionsSent(null, null, nowUtc)) with { CheckedUtc = nowUtc };
                        continue;
                    }

                    var dbIndexes = ds.Tables[1];
                    var dbColumns = ds.Tables[2];
                    var hash = IndexDefinitionTables.DefinitionHash(dbIndexes, dbColumns);
                    if (last != null && last.IsUnchanged(hash, nowUtc))
                    {
                        status.Rows.Add(database, (byte)IndexDefinitionStatus.Unchanged, DBNull.Value, indexCount, hash, (int)sw.ElapsedMilliseconds);
                        sent[database] = last with { CheckedUtc = nowUtc };
                        continue;
                    }

                    indexes = Append(indexes, dbIndexes, database, IndexDefinitionTables.IndexesTableName);
                    columns = Append(columns, dbColumns, database, IndexDefinitionTables.ColumnsTableName);
                    status.Rows.Add(database, (byte)IndexDefinitionStatus.Collected, DBNull.Value, indexCount, hash, (int)sw.ElapsedMilliseconds);
                    sent[database] = new IndexDefinitionsSent(hash, nowUtc, nowUtc);
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
                {
                    status.Rows.Add(database, (byte)IndexDefinitionStatus.Error, ex.Message, DBNull.Value, DBNull.Value, (int)sw.ElapsedMilliseconds);
                    sent[database] = (last ?? new IndexDefinitionsSent(null, null, nowUtc)) with { CheckedUtc = nowUtc };
                }
            }

            return new Result
            {
                Databases = status,
                Indexes = indexes ?? new DataTable(IndexDefinitionTables.IndexesTableName),
                Columns = columns ?? new DataTable(IndexDefinitionTables.ColumnsTableName),
                Sent = sent,
                NotVisited = databases.Count - visited,
                TimeLimitReached = timeLimitReached
            };
        }

        /// <summary>The online databases the login can use - user databases only - or for an Azure DB the one connected to.</summary>
        private static async Task<List<string>> DatabasesAsync(SqlConnection cn, bool isAzureDB, CancellationToken cancellationToken)
        {
            await using var cmd = new SqlCommand(isAzureDB
                ? "SELECT DB_NAME()"
                // Not snapshots, whose indexes are their source's
                : "SELECT name FROM sys.databases WHERE state = 0 AND database_id > 4 AND source_database_id IS NULL AND HAS_DBACCESS(name) = 1", cn);
            var names = new List<string>();
            await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await rdr.ReadAsync(cancellationToken))
            {
                names.Add(rdr.GetString(0));
            }
            return names;
        }

        private static async Task<DataSet> ReadAsync(SqlConnection cn, IndexDefinitionLimits limits, CancellationToken cancellationToken)
        {
            // LOCK_TIMEOUT takes a constant, not a parameter
            await using var cmd = new SqlCommand($"SET LOCK_TIMEOUT {Math.Max(0, limits.LockTimeoutMs)};\r\n" + SqlStrings.IndexDefinitions, cn)
            {
                CommandTimeout = limits.DatabaseCommandTimeoutSeconds
            };
            cmd.Parameters.AddWithValue("MaxIndexes", limits.MaxIndexesPerDatabase > 0 ? limits.MaxIndexesPerDatabase : int.MaxValue);
            var ds = new DataSet();
            await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
            do
            {
                var dt = new DataTable();
                dt.Load(rdr);
                ds.Tables.Add(dt);
            } while (!rdr.IsClosed);

            return ds;
        }

        /// <summary>The database's rows added to the collection's, with the database's name first - the types' column order.</summary>
        private static DataTable Append(DataTable? all, DataTable dbTable, string database, string tableName)
        {
            var name = new DataColumn(IndexDefinitionTables.DatabaseNameColumn, typeof(string)) { DefaultValue = database };
            dbTable.Columns.Add(name);
            name.SetOrdinal(0);
            if (all == null)
            {
                // Out of the database's DataSet, so the collection's can take it
                dbTable.DataSet?.Tables.Remove(dbTable);
                dbTable.TableName = tableName;
                return dbTable;
            }

            all.Merge(dbTable, false, MissingSchemaAction.Error);
            return all;
        }
    }
}
