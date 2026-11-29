using DBADash.QueryPlan.Model;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// Finds an index in a table's script, so the Tables tab can show the one the operator it was opened from uses.  SMO
    /// writes a nonclustered index as CREATE ... INDEX [name] ON ..., and a primary key or unique constraint inside the
    /// CREATE TABLE as CONSTRAINT [name] PRIMARY KEY / UNIQUE ...; a name with a ] in it is escaped as ]].
    /// </summary>
    public static class TableScriptIndex
    {
        /// <summary>The line naming the index, as an offset and length into <paramref name="script"/>, or null when it isn't there.</summary>
        public static (int Offset, int Length)? Find(string script, string index)
        {
            if (string.IsNullOrEmpty(script) || string.IsNullOrEmpty(index)) return null;

            var name = Regex.Escape("[" + index.Replace("]", "]]") + "]");
            // Not in a commented-out line: a missing index suggestion (AppendMissingIndexes) isn't one the table has.
            foreach (Match match in Regex.Matches(script, @"\b(?:INDEX|CONSTRAINT)\s+" + name, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var start = script.LastIndexOf('\n', match.Index) + 1;
                if (script.AsSpan(start, match.Index - start).TrimStart().StartsWith("--")) continue;

                var end = script.IndexOf('\n', match.Index);
                if (end < 0) end = script.Length;
                if (end > start && script[end - 1] == '\r') end--;
                return (start, end - start);
            }

            return null;
        }

        /// <summary>The heading of the section <see cref="AppendMissingIndexes"/> adds.</summary>
        public const string MissingIndexesHeading = "-- Missing Indexes";

        /// <summary>
        /// <paramref name="script"/> with the plan's missing index suggestions for the table after it, commented out so
        /// the script still runs as it is.  Put beside the table's own indexes so one that is nearly there already - a
        /// column short of a suggestion - is easy to see, rather than adding a second index that is nearly the same.
        /// </summary>
        public static string AppendMissingIndexes(string script, IReadOnlyList<PlanMissingIndex> missingIndexes)
        {
            if (missingIndexes == null || missingIndexes.Count == 0) return script ?? string.Empty;

            var text = new StringBuilder();
            if (!string.IsNullOrEmpty(script)) text.Append(script.TrimEnd()).Append(NewLine).Append(NewLine);

            text.Append(MissingIndexesHeading).Append(NewLine)
                .Append("-- Suggested by the optimizer for this plan.  Check them against the indexes the table already has before creating one.")
                .Append(NewLine);

            foreach (var index in missingIndexes)
            {
                text.Append("--").Append(NewLine)
                    .Append("-- Impact ").Append(index.Impact.ToString("0.#", CultureInfo.CurrentCulture)).Append('%').Append(NewLine);
                foreach (var line in index.CreateStatement.Split('\n'))
                {
                    text.Append("-- ").Append(line.TrimEnd('\r')).Append(NewLine);
                }
            }

            return text.ToString();
        }

        /// <summary>The <see cref="MissingIndexesHeading"/> line in <paramref name="script"/>, or null when it has none.</summary>
        public static (int Offset, int Length)? FindMissingIndexes(string script)
        {
            if (string.IsNullOrEmpty(script)) return null;

            var match = Regex.Match(script, "^" + Regex.Escape(MissingIndexesHeading) + @"\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            return match.Success ? (match.Index, MissingIndexesHeading.Length) : null;
        }

        private const string NewLine = "\r\n";
    }
}
