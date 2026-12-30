using DBADash.Deadlock.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Deadlock
{
    /// <summary>
    /// The processes and resources of a deadlock as tables, for whichever front end shows them.  The columns are named as they are headed,
    /// apart from the constants here, which are for finding things and not for showing.
    /// </summary>
    public static class DeadlockGrids
    {
        public const string PlansColumn = "Plans";
        public const string ProcedureColumn = "Procedure";
        public const string SqlHandleColumn = "SqlHandle";
        public const string StatementStartColumn = "StatementStart";
        public const string ModuleObjectColumn = "ModuleObject";
        public const string PlanDatabaseColumn = "PlanDatabase";

        /// <summary>The row's place in <see cref="DeadlockGraph.Processes"/>, as the grids can be sorted</summary>
        public const string ProcessIndexColumn = "ProcessIndex";

        /// <summary>The row's place in <see cref="DeadlockGraph.Resources"/></summary>
        public const string ResourceIndexColumn = "ResourceIndex";

        /// <summary>One line about the deadlock: how many of what, and who lost.</summary>
        /// <param name="cycle">How many nodes are in the cycle the layout found</param>
        public static string Summarise(DeadlockGraph graph, int cycle)
        {
            var parts = new List<string>
            {
                $"{graph.Processes.Count} process{(graph.Processes.Count == 1 ? string.Empty : "es")}",
                $"{graph.Resources.Count} resource{(graph.Resources.Count == 1 ? string.Empty : "s")}"
            };

            parts.Add(graph.Victims.Count switch
            {
                0 => "no victim named",
                1 => $"victim {graph.Victims[0].DisplayName}",
                _ => $"{graph.Victims.Count} victims"
            });

            if (graph.IsParallel) parts.Add("parallel (intra-query) deadlock");

            // A graph with no traceable cycle is usually a truncated capture, which is worth saying
            // rather than leaving the reader to wonder why the picture does not close.
            parts.Add(cycle > 0
                ? $"cycle of {cycle}"
                : "no complete cycle - the capture may be truncated");

            return string.Join("   |   ", parts);
        }

        /// <summary>A row for each process: who it was, what it was running and what it waited for.</summary>
        /// <param name="plansText">
        /// The text of the link to a statement's plans, or null if there is no way to get them.  The cells are left empty then - a link
        /// that can only ever report that is worse than no link.
        /// </param>
        public static DataTable Processes(DeadlockGraph graph, string? plansText = null)
        {
            var table = new DataTable();
            table.Columns.Add("Victim", typeof(bool));
            table.Columns.Add("SPID", typeof(int));
            table.Columns.Add("Ecid", typeof(int));
            table.Columns.Add(PlansColumn, typeof(string));
            table.Columns.Add(ProcedureColumn, typeof(string));
            table.Columns.Add("Status", typeof(string));
            table.Columns.Add("Login", typeof(string));
            table.Columns.Add("Host", typeof(string));
            table.Columns.Add("Application", typeof(string));
            table.Columns.Add("Database", typeof(string));
            table.Columns.Add("Isolation Level", typeof(string));
            table.Columns.Add("Lock Mode", typeof(string));
            table.Columns.Add("Wait Resource", typeof(string));
            table.Columns.Add("Wait (ms)", typeof(long));
            table.Columns.Add("Tran Count", typeof(int));
            table.Columns.Add("Log Used", typeof(long));
            table.Columns.Add("Transaction", typeof(string));
            table.Columns.Add("Statement", typeof(string));

            // Hidden columns carrying what the two link actions need.  They live on the row rather than in a
            // side table because the grid is sortable, so a row index is not a stable key.
            table.Columns.Add(SqlHandleColumn, typeof(string));
            table.Columns.Add(StatementStartColumn, typeof(int));
            table.Columns.Add(ModuleObjectColumn, typeof(string));
            table.Columns.Add(PlanDatabaseColumn, typeof(string));
            table.Columns.Add(ProcessIndexColumn, typeof(int));

            for (var processIndex = 0; processIndex < graph.Processes.Count; processIndex++)
            {
                var p = graph.Processes[processIndex];
                var row = table.NewRow();
                row[ProcessIndexColumn] = processIndex;
                row["Victim"] = p.IsVictim;
                row["SPID"] = (object?)p.Spid ?? DBNull.Value;
                row["Ecid"] = (object?)p.Ecid ?? DBNull.Value;
                row["Status"] = (object?)p.Status ?? DBNull.Value;
                row["Login"] = (object?)p.LoginName ?? DBNull.Value;
                row["Host"] = (object?)p.HostName ?? DBNull.Value;
                row["Application"] = (object?)p.ClientApp ?? DBNull.Value;
                row["Database"] = (object?)p.CurrentDatabaseName ?? DBNull.Value;
                row["Isolation Level"] = (object?)p.IsolationLevel ?? DBNull.Value;
                row["Lock Mode"] = (object?)p.LockMode ?? DBNull.Value;
                row["Wait Resource"] = (object?)p.WaitResource ?? DBNull.Value;
                row["Wait (ms)"] = p.WaitTime is { } w ? (long)w.TotalMilliseconds : (object)DBNull.Value;
                row["Tran Count"] = (object?)p.TransactionCount ?? DBNull.Value;
                row["Log Used"] = (object?)p.LogUsed ?? DBNull.Value;
                row["Transaction"] = (object?)p.TransactionName ?? DBNull.Value;
                row["Statement"] = (object?)p.PrimaryStatement ?? DBNull.Value;

                var frame = p.PrimaryFrame;

                // A module's own database beats the process's current database: an EXEC across databases
                // leaves currentdbname on the caller, but Query Store lives with the module.
                var database = frame?.ModuleDatabaseName ?? p.CurrentDatabaseName;

                row[SqlHandleColumn] = (object?)frame?.SqlHandle ?? DBNull.Value;
                row[StatementStartColumn] = frame?.StatementStart ?? 0;
                row[ModuleObjectColumn] = (object?)frame?.ModuleObjectName ?? DBNull.Value;
                row[PlanDatabaseColumn] = (object?)database ?? DBNull.Value;
                row[PlansColumn] = string.IsNullOrWhiteSpace(frame?.SqlHandle) ? string.Empty : plansText ?? string.Empty;

                // Only a real module goes in the Procedure column: it is a Query Store link, and the
                // "adhoc" / "unknown" placeholders have nothing to look up.  That the statement was ad-hoc
                // is already clear from the statement text.
                row[ProcedureColumn] =
                    frame is { IsModule: true } ? (object?)frame.ProcedureName ?? DBNull.Value : DBNull.Value;

                table.Rows.Add(row);
            }

            return table;
        }

        /// <summary>A row for each thing that was locked, with who had it and who wanted it.</summary>
        public static DataTable Resources(DeadlockGraph graph)
        {
            var table = new DataTable();
            table.Columns.Add("Type", typeof(string));

            // The database gets its own column rather than sitting in front of every object name,
            // where a long one leaves the table name off the end of the visible width.
            table.Columns.Add("Database", typeof(string));
            table.Columns.Add("Object", typeof(string));
            table.Columns.Add("Index", typeof(string));
            table.Columns.Add("Mode", typeof(string));

            // A parallel query deadlocking over one table gives every row the same type, object,
            // index, database and hobt id - the page is the only column that tells them apart, and
            // the lock id is what matches a row back to the raw XML.
            table.Columns.Add("Page", typeof(string));
            table.Columns.Add("Database ID", typeof(int));
            table.Columns.Add("Page ID", typeof(long));
            table.Columns.Add("HoBt ID", typeof(long));

            // Next to the hobt id because the pair is read together: they match on an ordinary table,
            // and differ where the lock is on a partition or a separate allocation unit - which is
            // the case where the graph is confusing without it.
            table.Columns.Add("Associated Object ID", typeof(long));
            table.Columns.Add("Lock ID", typeof(string));
            table.Columns.Add("Owners", typeof(string));
            table.Columns.Add("Waiters", typeof(string));
            table.Columns.Add(ResourceIndexColumn, typeof(int));

            for (var i = 0; i < graph.Resources.Count; i++)
            {
                var r = graph.Resources[i];
                var row = table.NewRow();
                row[ResourceIndexColumn] = i;
                row["Type"] = r.TypeName;
                row["Database"] = (object?)r.DatabaseName ?? DBNull.Value;
                row["Object"] = (object?)r.SchemaQualifiedName ?? DBNull.Value;
                row["Index"] = (object?)r.IndexName ?? DBNull.Value;
                row["Mode"] = (object?)r.Mode ?? DBNull.Value;
                row["Page"] = (object?)r.PageKey ?? DBNull.Value;
                row["Database ID"] = (object?)r.DatabaseId ?? DBNull.Value;
                row["Page ID"] = (object?)r.PageId ?? DBNull.Value;
                row["HoBt ID"] = (object?)r.HobtId ?? DBNull.Value;
                row["Associated Object ID"] = (object?)r.AssociatedObjectId ?? DBNull.Value;
                row["Lock ID"] = (object?)r.Id ?? DBNull.Value;
                row["Owners"] = Participants(r.Owners);
                row["Waiters"] = Participants(r.Waiters);
                table.Rows.Add(row);
            }

            return table;
        }

        /// <summary>
        /// An unresolved process id means the process is missing from the process-list, which happens
        /// with a truncated capture.  Showing the raw id beats showing a blank.
        /// </summary>
        private static string Participants(IReadOnlyList<DeadlockResourceParticipant> participants) =>
            string.Join(", ", participants.Select(p =>
            {
                var name = p.Process?.DisplayName ?? p.ProcessId;
                return string.IsNullOrWhiteSpace(p.Mode) ? name : $"{name} ({p.Mode})";
            }));
    }
}
