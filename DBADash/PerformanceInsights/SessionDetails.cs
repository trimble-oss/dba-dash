using Humanizer;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.PerformanceInsights
{
    /// <param name="Name">The column's name, to show</param>
    public sealed record SessionDetail(string Column, string Name, object Value);

    public sealed record SessionDetailSection(string Title, IReadOnlyList<SessionDetail> Details);

    /// <summary>
    /// How the row of a session in a running queries snapshot is set out, and what finds the sessions that it blocks and is blocked by.
    /// For the session windows of the Windows app and the web app.
    /// </summary>
    public static class SessionDetails
    {
        // Columns not listed here go in an "Other" section, except for those that are left out: internal keys, raw duplicates and so on.
        private static readonly (string Title, string[] Columns)[] Sections =
        [
            ("General", ["InstanceDisplayName", "SnapshotDate"]),
            ("Query", ["text", "batch_text", "cursor_text", "command", "status", "percent_complete"]),
            ("Resource Usage", ["Duration", "Duration (ms)", "logical_reads", "reads", "writes", "granted_query_memory_kb", "tempdb_current_mb", "tempdb_allocations_mb", "transaction_duration_ms", "total_elapsed_time", "cpu_time", "dop"]),
            ("Object", ["database_name", "database_names", "SchemaName", "ObjectName", "object_name", "object_id"]),
            ("Blocking", ["blocking_session_id", "IsRootBlocker", "BlockCount", "BlockCountRecursive", "BlockWaitTime", "BlockWaitTimeRecursive", "BlockingHierarchy"]),
            ("Waits", ["wait_type", "wait_time", "TopSessionWaits", "TaskWaits", "wait_resource", "wait_resource_type", "wait_db", "wait_object", "wait_file", "page_type", "wait_database_id", "wait_file_id", "wait_page_id", "wait_object_id", "wait_index_id", "wait_hobt", "wait_hash", "wait_slot"]),
            ("Transaction", ["open_transaction_count", "transaction_isolation_level", "transaction_duration", "is_implicit_transaction", "is_query_store_on"]),
            ("Session / Client", ["session_id", "login_name", "host_name", "program_name", "client_interface_name", "login_time", "start_time", "last_request_start_time", "last_request_end_time", "last_request_duration", "sleeping_session_idle_time", "sleeping_session_idle_time_sec", "workload_group", "resource_pool", "job_name", "context_info"]),
            ("Identifiers", ["sql_handle", "plan_handle", "query_hash", "query_plan_hash", "statement_start_offset", "statement_end_offset"])
        ];

        private static readonly HashSet<string> LeftOut = new(StringComparer.OrdinalIgnoreCase)
        {
            "query_plan_text", "InstanceID", "job_id", "BlockWaitTimeMs", "BlockWaitTimeRecursiveMs", "context_info_bin", "DBADashObjectID", "has_plan", "has_live_profile", "wait_is_compile", "database_id"
        };

        /// <summary>What is known about what a session is waiting for</summary>
        public static readonly IReadOnlyList<string> WaitResourceColumns =
        [
            "wait_type", "wait_time", "wait_resource", "wait_resource_type", "wait_database_id", "wait_db", "wait_file_id", "wait_file", "wait_page_id", "wait_object_id", "wait_object", "wait_index_id",
            "wait_hobt", "wait_hash", "wait_slot", "wait_is_compile", "page_type"
        ];

        /// <summary>All of a session's row that has a value, in sections</summary>
        /// <param name="except">Columns that aren't about the session</param>
        public static List<SessionDetailSection> GetSections(DataRow row, IEnumerable<string> except = null)
        {
            var placed = new HashSet<string>(LeftOut.Concat(except ?? []), StringComparer.OrdinalIgnoreCase);
            var sections = new List<SessionDetailSection>();
            foreach (var (title, columns) in Sections) Add(title, columns);
            // So nothing is lost without anyone knowing
            Add("Other", row.Table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Where(c => !placed.Contains(c)).ToList());
            return sections;

            void Add(string title, IEnumerable<string> columns)
            {
                var details = new List<SessionDetail>();
                foreach (var name in columns)
                {
                    if (FindColumn(row.Table, name) is not { } column) continue;
                    placed.Add(column);
                    if (HasValue(row, column)) details.Add(new SessionDetail(column, name.Titleize(), row[column]));
                }
                if (details.Count > 0) sections.Add(new SessionDetailSection(title, details));
            }
        }

        /// <summary>The columns named that have a value</summary>
        public static List<SessionDetail> Get(DataRow row, IEnumerable<string> columns) =>
            columns.Where(c => HasValue(row, c)).Select(c => new SessionDetail(c, c.Titleize(), row[c])).ToList();

        /// <summary>A filter for the sessions of a snapshot that are blocked by a session, or by one that it blocks</summary>
        public static string BlockedByFilter(int sessionID) =>
            $"(blocking_session_id = {sessionID} OR BlockingHierarchy LIKE '{sessionID} \\%' OR BlockingHierarchy LIKE '%\\ {sessionID}' OR BlockingHierarchy LIKE '%\\ {sessionID} \\%')";

        /// <summary>A filter for a session and those that block it, up to the root blocker</summary>
        /// <param name="blockingHierarchy">Its BlockingHierarchy, such as 72 \ 60 \ 53</param>
        public static string BlockingChainFilter(int sessionID, string blockingHierarchy) =>
            "session_id IN (" + string.Join(",", (blockingHierarchy ?? string.Empty).Split([' ', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out var id) ? id : (int?)null).OfType<int>().Append(sessionID).Distinct()) + ")";

        // The Windows app changes the names of the dates as it converts them from UTC
        private static string FindColumn(DataTable table, string name) =>
            new[] { name, name + "_utc", name + "UTC" }.FirstOrDefault(table.Columns.Contains);

        private static bool HasValue(DataRow row, string column) =>
            row.Table.Columns.Contains(column) && row[column] != DBNull.Value && !string.IsNullOrEmpty(Convert.ToString(row[column]));
    }
}
