#nullable enable
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash
{
    /// <summary>
    /// DataSet table names for the MissingIndexes collection, in the order SQLMissingIndexes.sql returns them.
    /// DBImporter keys off <see cref="StatsTableName"/>, so these are also the wire contract.
    ///
    /// <para>The tables are sent to dbo.MissingIndexStats_Upd together as table-valued parameters, which bind by ordinal
    /// rather than by name - a column added to the collection query must be added in the same position in the matching
    /// CREATE TYPE.</para>
    /// </summary>
    public static class MissingIndexTables
    {
        /// <summary>The suggestions in sys.dm_db_missing_index_details, each with its group's statistics</summary>
        public const string StatsTableName = "MissingIndexStats";

        /// <summary>
        /// The queries that wanted each suggestion, from sys.dm_db_missing_index_group_stats_query - SQL Server 2019 and
        /// later, and Azure.  Empty on earlier versions.
        /// </summary>
        public const string QueriesTableName = "MissingIndexQueries";

        /// <summary>Result sets of SQLMissingIndexes.sql, in order.</summary>
        public static readonly string[] TableNames = [StatsTableName, QueriesTableName];

        public const string DatabaseNameColumn = "database_name";

        public const string IndexHandleColumn = "index_handle";

        /// <summary>
        /// Removes the suggestions on databases the filter leaves out, and the queries of those suggestions.  The DMVs are
        /// instance wide, so they are read whole and filtered here - see <see cref="DatabaseNameFilter"/>.
        /// </summary>
        public static void ApplyFilter(DataTable stats, DataTable? queries, DatabaseNameFilter filter)
        {
            if (filter.IsAll) return;
            var removed = new HashSet<int>();
            foreach (var row in stats.Rows.Cast<DataRow>().ToList())
            {
                if (filter.IsMatch(row[DatabaseNameColumn] as string)) continue;
                removed.Add(System.Convert.ToInt32(row[IndexHandleColumn]));
                stats.Rows.Remove(row);
            }

            if (removed.Count == 0 || queries == null) return;
            foreach (var row in queries.Rows.Cast<DataRow>().Where(r => removed.Contains(System.Convert.ToInt32(r[IndexHandleColumn]))).ToList())
            {
                queries.Rows.Remove(row);
            }
        }
    }
}
