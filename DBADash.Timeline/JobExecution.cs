using System;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DBADash.Timeline
{
    /// <summary>One execution of a job, from dbo.JobExecution_Get with its dates converted: what the Windows app and the web app say about it.</summary>
    public static class JobExecution
    {
        /// <summary>Adds the columns worked out from the others: Status, Duration, Typical (duration) and IsSlow</summary>
        public static void Describe(DataTable dt)
        {
            dt.Columns.Add("Status", typeof(string));
            dt.Columns.Add("Duration", typeof(string));
            dt.Columns.Add("Typical", typeof(string));
            dt.Columns.Add("IsSlow", typeof(bool));
            foreach (DataRow r in dt.Rows)
            {
                var status = (RunStatus)(int)r["run_status"];
                var duration = (int)r["RunDurationSec"];
                r["Status"] = status == RunStatus.InProgress ? "In Progress" : status.ToString();
                r["Duration"] = TimelineView.FormatDuration(TimeSpan.FromSeconds(duration), true);
                if (r["TypicalDurationSec"] is long typical)
                {
                    r["Typical"] = TimelineView.FormatDuration(TimeSpan.FromSeconds(typical), true);
                    r["IsSlow"] = IsSlow(duration, typical);
                }
                else
                {
                    r["IsSlow"] = false;
                }
            }
        }

        /// <summary>
        /// The row to start on: the step that failed - that's usually why someone is looking - then any other step that didn't
        /// succeed, then a step that ran long, else the outcome.  Null if there are none.
        /// </summary>
        public static DataRow StartRow(DataTable dt)
        {
            var rows = dt.AsEnumerable().ToList();
            var steps = rows.Where(r => (int)r["step_id"] != 0).ToList();
            return steps.FirstOrDefault(r => (int)r["run_status"] == (int)RunStatus.Failed)
                   ?? steps.FirstOrDefault(r => (int)r["run_status"] != (int)RunStatus.Succeeded)
                   ?? steps.FirstOrDefault(r => (bool)r["IsSlow"])
                   ?? rows.FirstOrDefault(r => (int)r["step_id"] == 0);
        }

        /// <summary>At least twice the typical duration, and a minute longer - so a 2 second step taking 5 isn't flagged.</summary>
        private static bool IsSlow(long durationSec, long typicalSec) => durationSec >= typicalSec * 2 && durationSec - typicalSec >= 60;

        /// <summary>The span of the execution, with a little room either side so the bars aren't against the edges.</summary>
        public static (DateTime From, DateTime To) Period(DataTable dt)
        {
            if (dt.Rows.Count == 0) return (DateTime.Now.AddMinutes(-1), DateTime.Now);
            var start = dt.AsEnumerable().Min(r => (DateTime)r["RunDateTime"]);
            var end = dt.AsEnumerable().Max(r => (DateTime)r["FinishDateTime"]);
            var margin = TimeSpan.FromTicks(Math.Max((end - start).Ticks / 40, TimeSpan.TicksPerSecond));
            return (start - margin, end + margin);
        }

        public static string Summary(DataTable dt, string jobName)
        {
            if (dt.Rows.Count == 0) return $"{jobName}{Environment.NewLine}No history found for this execution.  It may have been purged from the repository.";
            var outcome = dt.AsEnumerable().FirstOrDefault(r => (int)r["step_id"] == 0);
            var steps = dt.AsEnumerable().Where(r => (int)r["step_id"] != 0).ToList();
            var sb = new StringBuilder(jobName).AppendLine();
            if (outcome != null)
            {
                sb.Append((string)outcome["Status"]);
                sb.Append($"  ·  Started {(DateTime)outcome["RunDateTime"]:G}");
                sb.Append((int)outcome["run_status"] == (int)RunStatus.InProgress ? $"  ·  Elapsed {outcome["Duration"]}" : $"  ·  Finished {(DateTime)outcome["FinishDateTime"]:G}  ·  Duration {outcome["Duration"]}");
                if (outcome["Typical"] is string typical) sb.Append($" (typical {typical})");
            }
            else
            {
                sb.Append("No job outcome recorded");
            }
            sb.Append($"  ·  {steps.Select(r => (int)r["step_id"]).Distinct().Count()} steps run");
            var retries = steps.Count(r => (int)r["run_status"] == (int)RunStatus.Retry);
            if (retries > 0) sb.Append($"  ·  {retries} {(retries == 1 ? "retry" : "retries")}");
            var failed = steps.Count(r => (int)r["run_status"] == (int)RunStatus.Failed);
            if (failed > 0) sb.Append($"  ·  {failed} failed");
            var slow = steps.Count(r => (bool)r["IsSlow"]);
            if (slow > 0) sb.Append($"  ·  {slow} ran long");
            return sb.ToString();
        }

        /// <summary>All there is about a step, for reading its message</summary>
        public static string StepDetails(DataRow r, bool format)
        {
            var sb = new StringBuilder();
            var stepId = (int)r["step_id"];
            sb.AppendLine(stepId == 0 ? "Job outcome" : $"Step {stepId}: {r["step_name"]}");
            sb.Append($"Status: {r["Status"]}    Start: {(DateTime)r["RunDateTime"]:G}    Duration: {r["Duration"]}");
            if (r["Typical"] is string typical) sb.Append($" (typical {typical})");
            if (r["retries_attempted"] is int retries && retries > 0) sb.Append($"    Retries: {retries}");
            if (r["sql_message_id"] is int msgId && msgId != 0) sb.Append($"    Message ID: {msgId}");
            if (r["sql_severity"] is int severity && severity != 0) sb.Append($"    Severity: {severity}");
            sb.AppendLine().AppendLine();
            var message = Convert.ToString(r["message"]);
            sb.Append(format ? FormatAgentMessage(message) : message);
            return sb.ToString().Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }

        /// <summary>
        /// Agent stores a step's output as one line.  For a T-SQL step each message printed ends with its SQLSTATE and
        /// number, e.g. "Done [SQLSTATE 01000] (Message 50000)", and Agent's own sentences are separated by two spaces
        /// ("Executed as user: X.  The step failed.").  Break the text at those points.
        /// </summary>
        public static string FormatAgentMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return string.Empty;
            // Keep a full stop that follows the last message on its line: "(Message 50000).  The step succeeded."
            var text = Regex.Replace(message, @"(\[SQLSTATE \w{5}\]\s*\((?:Message|Error) -?\d+\)\.?)\s*", "$1\n");
            text = Regex.Replace(text, @"\.\s{2,}(?=\S)", ".\n");
            return text.Trim();
        }
    }
}
