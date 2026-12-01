using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
            // Not in a comment: a missing index suggestion (AppendMissingIndexes) isn't one the table has.
            List<TSqlParserToken> comments = null;
            foreach (Match match in Regex.Matches(script, @"\b(?:INDEX|CONSTRAINT)\s+" + name, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                comments ??= Comments(script);
                if (comments.Any(c => c.Offset <= match.Index && match.Index < c.Offset + c.Text.Length)) continue;

                var start = script.LastIndexOf('\n', match.Index) + 1;
                var end = script.IndexOf('\n', match.Index);
                if (end < 0) end = script.Length;
                if (end > start && script[end - 1] == '\r') end--;
                return (start, end - start);
            }

            return null;
        }

        /// <summary>The heading of the section <see cref="AppendMissingIndexes(string, TableIndexAdvice, PlanIndexAdvice, string)"/> adds.</summary>
        public const string MissingIndexesHeading = "/* Missing Indexes";

        /// <summary>The suggestions alone, compared with each other but not with the table's indexes - for want of a definition.</summary>
        public static string AppendMissingIndexes(string script, IReadOnlyList<PlanMissingIndex> missingIndexes) =>
            AppendMissingIndexes(script, TableIndexAdvisor.Advise(missingIndexes ?? [], null));

        /// <summary>
        /// <paramref name="script"/> with the plan's missing index suggestions for the table after it, best first, each
        /// written as the Missing Indexes tab writes it (<see cref="PlanScripts.AppendMissingIndex"/>): its notes, what
        /// <see cref="TableIndexAdvisor"/> found, its CREATE INDEX and the statements to run instead.  Statements are
        /// in block comments like the notes, so the script still runs as it is and
        /// <see cref="Find"/> doesn't take a suggestion for an index the table has.
        /// </summary>
        /// <param name="context">The advice on the statements the suggestions are from: the reads each would replace.</param>
        /// <param name="ofStatement">The statement the impact is for, as the reader knows it.</param>
        public static string AppendMissingIndexes(string script, TableIndexAdvice advice, PlanIndexAdvice context = null,
            string ofStatement = "this statement")
        {
            if (advice == null || advice.Suggestions.Count == 0) return script ?? string.Empty;

            var text = new StringBuilder();
            if (!string.IsNullOrEmpty(script)) text.Append(script.TrimEnd()).Append(NewLine).Append(NewLine);

            var intro = new List<string>
            {
                advice.HasDefinition
                    ? "Suggested by the optimizer for this plan, best first, and checked against the indexes above and the plan's reads - ! marks a warning."
                    : "Suggested by the optimizer for this plan, best first, and checked against the plan's reads - ! marks a warning.  Without the table's definition they can't be checked against the indexes it has - check them before creating one.",
                "Equality columns are listed in the table's column order, not by selectivity: for this query any order of them seeks as well, so order them to suit other queries, or to match an index the table already has."
            };
            if (advice.EstimatedRows is { } rows)
            {
                intro.Add($"The table had about {rows.ToString("N0", CultureInfo.CurrentCulture)} rows when the plan was compiled.");
            }

            AppendBlock(text, intro, MissingIndexesHeading);

            foreach (var suggestion in advice.Suggestions)
            {
                PlanScripts.AppendMissingIndex(text, suggestion.Index, suggestion.Number, context?.ReaderOf(suggestion.Index), suggestion,
                    commentOut: true, ofStatement, context?.AccessOf(suggestion.Index));
            }

            // One line ending, whichever the shared part wrote with.
            return text.ToString().Replace("\r\n", "\n").Replace("\n", NewLine);
        }

        /// <summary>Prose in a block comment, each paragraph wrapped, a finding's later lines indented under its first.</summary>
        private static void AppendBlock(StringBuilder text, IEnumerable<string> paragraphs, string opening = "/*")
        {
            text.Append(opening).Append(NewLine);
            foreach (var paragraph in paragraphs)
            {
                var indent = paragraph.StartsWith("- ", StringComparison.Ordinal) ? "  " : string.Empty;
                var first = true;
                foreach (var line in Wrap(paragraph.Replace("*/", "* /"), WrapWidth))
                {
                    text.Append(first ? string.Empty : indent).Append(line).Append(NewLine);
                    first = false;
                }
            }

            text.Append("*/").Append(NewLine);
        }

        private const int WrapWidth = 120;

        private static IEnumerable<string> Wrap(string paragraph, int width)
        {
            var line = new StringBuilder();
            foreach (var word in paragraph.Split(' '))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > width)
                {
                    yield return line.ToString().TrimEnd();
                    line.Clear();
                }

                if (line.Length > 0) line.Append(' ');
                line.Append(word);
            }

            if (line.Length > 0) yield return line.ToString().TrimEnd();
        }

        /// <summary>The <see cref="MissingIndexesHeading"/> line in <paramref name="script"/>, or null when it has none.</summary>
        public static (int Offset, int Length)? FindMissingIndexes(string script)
        {
            if (string.IsNullOrEmpty(script)) return null;

            var match = Regex.Match(script, "^" + Regex.Escape(MissingIndexesHeading) + @"\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            return match.Success ? (match.Index, MissingIndexesHeading.Length) : null;
        }

        /// <summary>The script's comments, as T-SQL reads them: a /* in a string or a name - DEFAULT ('/*') - doesn't start one.</summary>
        private static List<TSqlParserToken> Comments(string script) =>
            new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(script), out _)
                .Where(t => t.TokenType is TSqlTokenType.MultilineComment or TSqlTokenType.SingleLineComment && t.Text != null)
                .ToList();

        private const string NewLine = "\r\n";
    }
}
