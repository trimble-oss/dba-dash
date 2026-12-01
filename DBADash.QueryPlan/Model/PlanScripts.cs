using DBADash.QueryPlan.Indexes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DBADash.QueryPlan.Model
{
    /// <summary>Which of a parameter's two values a script uses.</summary>
    public enum PlanParameterValues
    {
        /// <summary>The value this execution ran with.  Only on an actual plan.</summary>
        Runtime,

        /// <summary>The value the plan was compiled for.</summary>
        Compiled
    }

    /// <summary>
    /// T-SQL written from a plan, for the reader to run or adapt: the missing indexes it asked for,
    /// and its parameters as variables, to re-run the statement the way this execution ran.
    /// </summary>
    public static class PlanScripts
    {
        /// <summary>
        /// Every missing index for the statement as a CREATE INDEX statement, best first, each with
        /// what the optimiser expected of it.  Empty when there are none.
        /// </summary>
        public static string MissingIndexes(PlanStatement statement, PlanIndexAdvice? advice = null)
        {
            if (statement.MissingIndexes.Count == 0) return string.Empty;

            var script = new StringBuilder();
            AppendPreamble(script, one: false, advice?.HasDefinitions == true);

            var number = 0;
            foreach (var index in statement.MissingIndexes.OrderByDescending(i => i.Impact))
            {
                AppendMissingIndex(script, index, ++number, ReaderOf(statement, index), advice?.For(index), commentOut: false, access: advice?.AccessOf(index));
            }

            return script.ToString();
        }

        /// <summary>
        /// One missing index written the way the Missing Indexes tab writes it - the same notes, the same findings and
        /// the same CREATE INDEX.
        ///
        /// What a grid row's link and an insight card's View T-SQL open, rather than the bare
        /// statement: the notes are the part that says what the index would cost and, on a temp table,
        /// that creating it this way costs the table its caching, and a reader who reached the script
        /// from a card has seen none of that.  Numbered as the tab numbers it when the statement has
        /// others, as a finding can refer to another by its number.
        /// </summary>
        public static string MissingIndex(PlanStatement statement, PlanMissingIndex index, PlanIndexAdvice? advice = null)
        {
            var script = new StringBuilder();
            var found = advice?.For(index);
            AppendPreamble(script, one: true, found is not null && advice!.HasDefinitions);
            AppendMissingIndex(script, index, statement.MissingIndexes.Count > 1 ? found?.Number : null, ReaderOf(statement, index), found, commentOut: false,
                access: advice?.AccessOf(index));
            return script.ToString();
        }

        /// <summary>
        /// One table's missing index suggestions from a workload - the plans of a window of query stats rather than one
        /// plan - written as the plan viewer writes a suggestion (<see cref="AppendMissingIndex"/>), with what
        /// <see cref="TableIndexAdvisor"/> found weighing them against the table's indexes and each other.  The first is
        /// the one asked about, its CREATE INDEX ready to run; the table's others follow in block comments, for the
        /// findings to refer to - "suggestions 1 and 3 can be one index".  No plan's reads: the suggestions come from many.
        ///
        /// With <paramref name="definition"/>, the table's script with the suggestions after it, as the plan viewer's
        /// Tables tab shows a table: every one of them in block comments, so the script still runs as it is.
        /// </summary>
        /// <param name="advice">The advice on the table's suggestions, the one asked about first.</param>
        /// <param name="source">
        /// Where the table's definition came from - "the schema snapshot taken 2026-12-01 06:00" - or, without one, why there
        /// is none.  Said in the heading, so the reader knows what the suggestions were checked against.
        /// </param>
        /// <param name="rowsAsOf">When the table had <see cref="TableIndexAdvice.EstimatedRows"/> rows, where it's known.</param>
        /// <param name="definition">
        /// The table's script, to put first - empty when it isn't to hand.  Null for the suggestions alone, as a script to run.
        /// </param>
        public static string WorkloadMissingIndexes(TableIndexAdvice advice, string? source, string? rowsAsOf = null, string? definition = null)
        {
            ArgumentNullException.ThrowIfNull(advice);
            if (advice.Suggestions.Count == 0) return string.Empty;

            var table = advice.Suggestions[0].Index.QualifiedTableName;
            var others = advice.Suggestions.Count - 1;
            var afterDefinition = definition is not null;
            var paragraphs = new List<string>
            {
                "Missing indexes the plans in this window wanted on " + table +
                (others == 0 || afterDefinition ? "." : others == 1 ? ": the one chosen first, then the table's other one." : $": the one chosen first, then the table's {others.ToString(CultureInfo.InvariantCulture)} others.") +
                "  Each impact is the highest a plan that wanted it gave - for that plan's statement alone, as of its capture - so " +
                "Est. Benefit in the grid, which weighs it by the work, ranks them rather than impact.",
                advice.HasDefinition
                    ? $"Checked against the {(afterDefinition ? "indexes above" : "table's indexes")}{(string.IsNullOrEmpty(source) ? string.Empty : ", from " + source)} - ! marks a warning.  " +
                      "Weigh the cost of maintaining another index too."
                    : "Not checked against the table's indexes: review against those, and the cost of maintaining another index, before " +
                      "creating one.  ! marks a warning." +
                      (string.IsNullOrEmpty(source) ? string.Empty : "  " + char.ToUpperInvariant(source[0]) + source[1..].TrimEnd('.') + "."),
                "Equality columns are listed in table order, not by selectivity: any order of them seeks as well, so order them to " +
                "suit other queries, or to match an index the table already has."
            };
            if (advice.EstimatedRows is { } rows)
            {
                paragraphs.Add($"The table had about {rows.ToString("N0", CultureInfo.InvariantCulture)} rows" +
                               (string.IsNullOrEmpty(rowsAsOf) ? "." : " " + rowsAsOf + "."));
            }

            var script = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(definition))
            {
                script.AppendLine(TableDefinition(definition, advice.Suggestions[0].Index.Database).TrimEnd()).AppendLine();
            }

            var first = true;
            foreach (var paragraph in paragraphs)
            {
                var lineStart = true;
                foreach (var line in Wrap(Commented(paragraph), FindingWidth))
                {
                    // The heading the Tables tab's section has, so the two read alike.
                    var opening = afterDefinition ? "/* Missing Indexes\n   " : "/* ";
                    script.Append(first ? opening : lineStart ? "\n   " : "   ").AppendLine(line);
                    first = false;
                    lineStart = false;
                }
            }

            script.AppendLine("*/");

            foreach (var suggestion in advice.Suggestions)
            {
                AppendMissingIndex(script, suggestion.Index, advice.Suggestions.Count > 1 ? suggestion.Number : null, null, suggestion,
                    commentOut: afterDefinition || suggestion != advice.Suggestions[0], ofStatement: "a statement");
            }

            return script.ToString().Replace("\r\n", "\n");
        }

        /// <summary>
        /// A table's script under a USE for its database, as SSMS scripts one - in a batch of its own, as the script may
        /// start with a statement that has to be the first in its batch.  Empty when there is no script.
        /// </summary>
        public static string TableDefinition(string? definition, string? database)
        {
            if (string.IsNullOrWhiteSpace(definition) || string.IsNullOrEmpty(database)) return definition ?? string.Empty;

            var newLine = definition.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            return "USE " + PlanObjectReference.Quote(database) + ";" + newLine + "GO" + newLine + definition;
        }

        private static PlanOperator? ReaderOf(PlanStatement statement, PlanMissingIndex index) =>
            statement.Operators.FirstOrDefault(op => statement.MissingIndexesFor(op).Contains(index));

        /// <summary>
        /// The suggestions are the optimiser's view of one statement, made without looking at the
        /// indexes the table already has or what another index costs to maintain - worth saying above
        /// a script that is one keypress from being run.
        /// </summary>
        private static void AppendPreamble(StringBuilder script, bool one, bool checkedAgainstTable)
        {
            // What the reader is asked to do before running one: weighed against the table's indexes here already, where
            // its definition was to hand, and otherwise left to them.
            script.AppendLine(one
                    ? "/* A missing index the optimizer suggested for this statement.  Its impact is for this statement alone."
                    : "/* Missing indexes the optimizer suggested for this statement, best first.  Each impact is for this statement alone.")
                .AppendLine(checkedAgainstTable
                    ? "   Checked below against the table's indexes and the plan's reads - ! marks a warning.  Weigh the cost of"
                    : "   Checked below against the plan's reads - ! marks a warning - but not the table's indexes.  Review against")
                .AppendLine(checkedAgainstTable
                    ? "   maintaining another index too.  Equality columns are listed in table order, not by selectivity: for"
                    : "   those, and the cost of maintaining another index.  Equality columns are listed in table order, not by")
                .AppendLine(checkedAgainstTable
                    ? "   this query any order of them seeks as well."
                    : "   selectivity: for this query any order of them seeks as well.")
                .AppendLine("*/");
        }

        /// <summary>
        /// One recommendation, as every place that shows one writes it: what the optimiser expected of it, where it would
        /// be read, what <see cref="TableIndexAdvisor"/> found when it was weighed against the table's indexes and the
        /// plan's figures, the statement that creates it, and the statements to run instead where there are any.
        /// Numbered only where there is more than one to tell apart.
        /// </summary>
        /// <param name="commentOut">
        /// True to put the CREATE INDEX in a block comment too - for a section added to the end of a table's script, which
        /// has to run as it is.  The statements to run instead are always in block comments: they are alternatives to it.
        /// </param>
        /// <param name="ofStatement">The statement the impact is for, as the reader knows it - "this statement" by default.</param>
        /// <param name="access">
        /// The reads the suggestion would replace, where the plan says - listed with their predicates in place of
        /// <paramref name="reader"/>, the first operator to read the table.
        /// </param>
        public static void AppendMissingIndex(StringBuilder script, PlanMissingIndex index, int? number, PlanOperator? reader,
            MissingIndexAdvice? advice, bool commentOut, string ofStatement = "this statement", PlanAccessMatch? access = null)
        {
            ArgumentNullException.ThrowIfNull(script);
            ArgumentNullException.ThrowIfNull(index);

            // Built on its own and wrapped afterwards, so that everything the plan supplied passes
            // through Commented on its way into the comment - see there for why that matters.
            var notes = new StringBuilder();
            if (number is { } position) notes.Append(position.ToString(CultureInfo.InvariantCulture)).Append(". ");

            notes.Append(index.QualifiedTableName)
                .Append(": estimated to reduce ").Append(ofStatement).Append("'s cost by ")
                .Append(index.Impact.ToString("0.#", CultureInfo.InvariantCulture)).AppendLine("%");

            AppendColumns(notes, "Equality", index.EqualityColumns);
            AppendColumns(notes, "Inequality", index.InequalityColumns);
            AppendColumns(notes, "Include", index.IncludedColumns);

            if (access?.Path is { } path)
            {
                // The reads it would replace, each with its predicates - the plan's own text, values and all, as this
                // script stays on the reader's machine.
                var replaced = path.Intersection is { } intersection ? path.Reads.Append(intersection) : path.Reads;
                notes.Append("   Would replace: ").AppendLine(string.Join(", ", replaced.OrderBy(op => op.NodeId).Select(PlanAccessPath.Describe)));
                foreach (var read in path.Reads)
                {
                    var node = read.NodeId.ToString(CultureInfo.InvariantCulture);

                    // A lookup's seek is on the row locator it was handed - the same every time, and nothing to read.
                    if (!string.IsNullOrWhiteSpace(read.SeekPredicate) && !path.Lookups.Contains(read))
                    {
                        notes.Append("     node ").Append(node).Append(" seek: ")
                            .AppendLine(PlanFormat.SingleLine(ShortNames(read.SeekPredicate!, path.Instance), MaxPredicateLength));
                    }

                    if (!string.IsNullOrWhiteSpace(read.Predicate))
                    {
                        notes.Append("     node ").Append(node).Append(" predicate: ")
                            .AppendLine(PlanFormat.SingleLine(ShortNames(read.Predicate!, path.Instance), MaxPredicateLength));
                    }
                }
            }
            else if (access is { IsAmbiguous: true } ambiguous)
            {
                notes.Append("   Read by one of: ").AppendLine(string.Join(", ", ambiguous.Candidates.Select(p => PlanAccessPath.Describe(p.Driver))));
            }
            else if (reader is not null)
            {
                notes.Append("   Read by ").Append(reader.DisplayName).Append(" (node ")
                    .Append(reader.NodeId.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            }

            AppendTempTableNote(notes, index);

            // The reads it would replace are listed above with their predicates, so not again among the findings.
            var findings = advice?.Findings.Where(f => !(f.Kind == IndexAdviceKind.Replaces && access?.Path is not null)).ToList() ?? [];
            if (findings.Count > 0)
            {
                notes.AppendLine();
                foreach (var finding in findings)
                {
                    var first = true;
                    foreach (var line in Wrap(finding.Line, FindingWidth))
                    {
                        notes.Append(first ? "   " : "     ").AppendLine(line);
                        first = false;
                    }
                }
            }

            script.AppendLine().Append("/* ").Append(Commented(notes.ToString())).AppendLine("*/");
            AppendStatement(script, index.CreateStatement, commentOut);

            foreach (var finding in advice?.Findings.Where(f => f.Script is not null) ?? [])
            {
                AppendStatement(script, finding.Script!, commentOut: true, finding.ScriptHeading);
            }
        }

        /// <summary>
        /// A statement as it is, or in a block comment of its own under <paramref name="heading"/> - an alternative to the
        /// suggestion, or the suggestion itself at the end of a table's script, which has to run as it is.
        /// </summary>
        private static void AppendStatement(StringBuilder script, string statement, bool commentOut, string? heading = null)
        {
            statement = WithCompressionChoice(statement);
            if (!commentOut)
            {
                script.AppendLine(statement);
                return;
            }

            script.AppendLine(heading is null ? "/*" : "/* " + Commented(heading));
            foreach (var line in Commented(statement).Replace("\r\n", "\n").Split('\n')) script.AppendLine(line);
            script.AppendLine("*/");
        }

        /// <summary>The compression line a new index's script carries, for the reader to choose - the ? won't run until they do.</summary>
        internal const string CompressionChoice = "    --WITH (DATA_COMPRESSION = ?) -- NONE, ROW or PAGE";

        /// <summary>
        /// A new index's CREATE INDEX with a commented-out compression line before its semicolon: whether to compress is the
        /// reader's call, but one worth making when the index is created rather than found later.  Line comments, so one
        /// keystroke in SSMS uncomments it, and so it reads the same inside an alternative's block comment.  Not a re-created
        /// index's, whose WITH keeps the compression it has, nor a temp table's, which lives too briefly to be worth it.
        /// </summary>
        internal static string WithCompressionChoice(string statement)
        {
            var trimmed = statement.TrimEnd();
            var create = trimmed.StartsWith("USE [", StringComparison.Ordinal) ? trimmed.IndexOf('\n') + 1 : 0; // See PlanMissingIndex.InDatabase
            if (!trimmed.AsSpan(create).StartsWith("CREATE ", StringComparison.OrdinalIgnoreCase) || !trimmed.EndsWith(';') ||
                trimmed.Contains("\n    WITH (", StringComparison.Ordinal) || trimmed.Contains("\n    ON [#", StringComparison.Ordinal))
            {
                return statement;
            }

            return trimmed[..^1] + "\n" + CompressionChoice + "\n;";
        }

        /// <summary>A predicate past this is cut - an IN list can run to kilobytes, and the node has it in full.</summary>
        private const int MaxPredicateLength = 300;

        /// <summary>How wide a finding's lines run in a script's notes.</summary>
        private const int FindingWidth = 110;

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

        /// <summary>
        /// One expression written out for reading: where it is worked out and used, the definition
        /// itself, and - when it is built from other expressions - the whole thing with those written
        /// out in place.
        ///
        /// Laid out with <see cref="PlanFormat.ForReading"/> rather than left on one line, because a
        /// generated expression is nested several deep and a reader following one is reading it, not
        /// glancing at it.  Not runnable T-SQL and not meant to be: it is shown in the code viewer
        /// because that is where the rest of a plan's text is shown, and the highlighting helps.
        /// </summary>
        public static string Expression(PlanExpression expression)
        {
            var notes = new StringBuilder(expression.DisplayName).AppendLine();

            if (expression.DefinedBy is { } definedBy)
            {
                notes.Append("   Worked out by ").AppendLine(Describe(definedBy));
            }

            if (expression.UsedBy.Count > 0)
            {
                notes.Append("   Used by ")
                    .AppendLine(string.Join(", ", expression.UsedBy.Select(Describe)));
            }

            if (expression.References.Count > 0)
            {
                notes.Append("   Built from ").AppendLine(string.Join(", ", expression.References));
            }

            var script = new StringBuilder()
                .Append("/* ").Append(Commented(notes.ToString())).AppendLine("*/")
                .AppendLine(PlanFormat.ForReading(expression.Definition));

            if (expression.IsNested)
            {
                script.AppendLine()
                    .AppendLine("/* The same thing with every expression it refers to written out in place. */")
                    .AppendLine(PlanFormat.ForReading(expression.Expanded));
            }

            return script.ToString();
        }

        /// <summary>
        /// A predicate laid out for reading - each AND and OR on its own line - with the plan's own
        /// values it refers to written out underneath, as the properties panel opens one.  Empty for
        /// no predicate.
        /// </summary>
        public static string Predicate(PlanStatement? statement, string? predicate) =>
            string.IsNullOrWhiteSpace(predicate)
                ? string.Empty
                : PlanFormat.ForReading(predicate) + ExpressionsUsedIn(statement, predicate);

        /// <summary>
        /// The plan's own values that <paramref name="text"/> refers to, as a note to go under it -
        /// or nothing when it refers to none.
        ///
        /// A predicate reading Expr1011 &gt; Expr1013 says nothing on its own, and the properties
        /// panel shows a value in full without the room, or the hit testing, for a link on each name:
        /// so whatever the text refers to is written underneath it instead.  Bracketed or bare, so
        /// the sort keys and group by lists are covered as well as the predicates.
        /// </summary>
        public static string ExpressionsUsedIn(PlanStatement? statement, string? text)
        {
            var used = ExpressionsIn(statement, text);
            if (used.Count == 0) return string.Empty;

            var notes = new StringBuilder("The values the plan works out that the text above refers to.").AppendLine();

            foreach (var expression in used)
            {
                notes.Append("   ").Append(expression.Name).Append(" = ").AppendLine(expression.DefinitionOneLine);

                if (expression.IsNested) notes.Append("      in full: ").AppendLine(expression.ExpandedOneLine);
            }

            return Environment.NewLine + "/* " + Commented(notes.ToString()) + "*/" + Environment.NewLine;
        }

        /// <summary>
        /// The plan's own values that <paramref name="text"/> refers to, each once, in the order they
        /// first appear - what <see cref="ExpressionsUsedIn"/> writes out, for a caller that lays
        /// them out itself.
        /// </summary>
        public static IReadOnlyList<PlanExpression> ExpressionsIn(PlanStatement? statement, string? text)
        {
            if (statement is null || string.IsNullOrEmpty(text)) return [];

            return PlanExpressions.NamesIn(text)
                .Select(statement.ExpressionNamed)
                .OfType<PlanExpression>()
                .Distinct()
                .ToList();
        }

        /// <summary>An operator as a note names it: what it is, and which node, since a plan has several of each.</summary>
        private static string Describe(PlanOperator op) =>
            op.DisplayName + " (node " + op.NodeId.ToString(CultureInfo.InvariantCulture) + ")";

        /// <summary>
        /// Text made safe to sit inside a block comment.
        ///
        /// The table and column names in these notes are whatever the plan carried, and a delimited
        /// identifier can hold anything - including the two characters that end a comment.  A table
        /// named so that its name ends one would leave the rest of the note running as T-SQL in the
        /// window of whoever copied the script, which is a long way from what they asked for.  The
        /// delimiters are the only thing a comment gives meaning to, so a space between the two
        /// characters is all it takes: nested comments mean an opening one is worth the same care.
        /// </summary>
        private static string Commented(string text) =>
            text.Replace("*/", "* /").Replace("/*", "/ *");

        /// <summary>True when the plan recorded the values this execution ran with - an actual plan.</summary>
        public static bool HasRuntimeValues(PlanStatement statement) =>
            statement.Parameters.Any(p => p.RuntimeValue is not null);

        /// <summary>True when any parameter ran with a different value than the plan was compiled for.</summary>
        public static bool RuntimeValuesDiffer(PlanStatement statement) =>
            statement.Parameters.Any(p => p.CompiledValueDiffers);

        /// <summary>
        /// The parameters as DECLARE statements, for the Parameters tab: the values this execution
        /// ran with - or, on an estimated plan, those it was compiled for.  Where the two differ, both
        /// sets, each explained, since which one reproduces a problem depends on the problem: the
        /// runtime values are what ran slowly, the compiled values are what the plan was built for.
        /// Empty when the plan has no parameters.
        /// </summary>
        public static string DeclareParameters(PlanStatement statement)
        {
            if (statement.Parameters.Count == 0) return string.Empty;
            if (!HasRuntimeValues(statement)) return DeclareParameters(statement, PlanParameterValues.Compiled);
            if (!RuntimeValuesDiffer(statement)) return DeclareParameters(statement, PlanParameterValues.Runtime);

            return new StringBuilder()
                .AppendLine("/* This execution ran with different parameter values from those the plan was compiled for.")
                .AppendLine("   Both sets follow. Use one or the other: they declare the same variables.")
                .AppendLine("*/")
                .AppendLine()
                .Append(DeclareParameters(statement, PlanParameterValues.Runtime))
                .AppendLine()
                .Append(DeclareParameters(statement, PlanParameterValues.Compiled))
                .ToString();
        }

        /// <summary>
        /// The parameters as DECLARE statements holding one set of values, with the other beside any
        /// that differ.  Empty when the plan has no parameters.
        /// </summary>
        public static string DeclareParameters(PlanStatement statement, PlanParameterValues values)
        {
            if (statement.Parameters.Count == 0) return string.Empty;

            var runtime = values == PlanParameterValues.Runtime;

            var script = new StringBuilder();
            if (runtime)
            {
                script.AppendLine("/* Runtime values: the parameter values this execution ran with. */");
            }
            else
            {
                script.AppendLine("/* Compiled values: the parameter values the plan was compiled for.")
                    .AppendLine("   The optimizer built the plan, and made its estimates, for these values.")
                    .AppendLine("*/");
            }

            foreach (var parameter in statement.Parameters)
            {
                var value = runtime ? parameter.RuntimeValue : parameter.CompiledValue;
                var notes = new System.Collections.Generic.List<string>();

                // Showplan records the type from SQL Server 2017.  Without it the variable still has to
                // be declared as something for the script to run.
                var type = parameter.DataType;
                if (string.IsNullOrEmpty(type))
                {
                    type = "sql_variant";
                    notes.Add("the plan does not record its type: change sql_variant to it");
                }

                if (value is null) notes.Add("no value recorded in the plan");

                if (parameter.CompiledValueDiffers)
                {
                    // On one line: the note is a -- comment, and a value with a line break in it
                    // would put the rest of the note back in the reader's batch as T-SQL.
                    notes.Add(runtime
                        ? "compiled for " + PlanFormat.SingleLine(Literal(parameter.CompiledValue!), 200)
                        : "ran with " + PlanFormat.SingleLine(Literal(parameter.RuntimeValue!), 200));
                }

                script.Append("DECLARE ").Append(parameter.Name).Append(' ').Append(type);
                if (value is not null) script.Append(" = ").Append(Literal(value));
                script.Append(';');
                if (notes.Count > 0) script.Append(" -- ").Append(string.Join("; ", notes));
                script.AppendLine();
            }

            return script.ToString();
        }

        // The options showplan reports on StatementSetOptions that are also SET statements, in the order
        // SSMS lists them.  A whitelist rather than whatever attributes the plan carries: the names go
        // into T-SQL the reader runs, and one that is not a SET option would only make the script fail.
        private static readonly string[] SetOptionNames =
        [
            "ANSI_NULLS", "ANSI_PADDING", "ANSI_WARNINGS", "ARITHABORT",
            "CONCAT_NULL_YIELDS_NULL", "NUMERIC_ROUNDABORT", "QUOTED_IDENTIFIER"
        ];

        /// <summary>
        /// The SET options the statement was compiled with as SET statements, to run in front of the
        /// query in SSMS so it compiles under the same settings as the application did.  Options
        /// differ between SSMS and most applications (ARITHABORT above all), plans are cached per
        /// combination, and so a query that is slow from the application but fast in SSMS is often
        /// just a different plan.  Empty when the plan records none.
        /// </summary>
        public static string SetOptions(PlanStatement statement)
        {
            var settings = SetOptionNames
                .Select(name => statement.SetOptions.FirstOrDefault(o => string.Equals(o.Key, name, StringComparison.OrdinalIgnoreCase)))
                .Where(o => o.Key is not null)
                .ToList();

            if (settings.Count == 0) return string.Empty;

            var script = new StringBuilder()
                .AppendLine("/*").AppendLine("   The SET options this statement was compiled with.");
            script.AppendLine("*/");

            foreach (var (name, value) in settings)
            {
                script.Append("SET ").Append(name.ToUpperInvariant()).Append(IsOn(value) ? " ON;" : " OFF;").AppendLine();
            }

            return script.ToString();

            static bool IsOn(string value) =>
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
        }

        /// <summary>
        /// Why an index on a temp table is better declared on the CREATE TABLE, and the line to paste
        /// there.  The CREATE INDEX below it still runs, because the reader cannot always reach the
        /// CREATE TABLE - it may be in a procedure they do not own - but it should not be the first
        /// thing they reach for.
        /// </summary>
        private static void AppendTempTableNote(StringBuilder script, PlanMissingIndex index)
        {
            if (!index.IsTempTable) return;

            script.AppendLine()
                .Append("   ").Append(index.Table).AppendLine(" is a temp table.")
                .AppendLine("   Adding an index after the table exists stops SQL Server reusing a cached temp table")
                .AppendLine("   definition between executions of the procedure that creates it.  At high volume execution")
                .AppendLine("   this can cause contention.  Declared on the CREATE TABLE the caching is kept ")
                .AppendLine("   (SQL Server 2014 and later; 2016 and later for INCLUDE columns):")
                .AppendLine()
                .Append("     CREATE TABLE [").Append(index.Table).Append("] (<columns>, ")
                .Append(index.InlineIndexDefinition).AppendLine(");");
        }

        private static void AppendColumns(StringBuilder script, string usage, System.Collections.Generic.IReadOnlyList<string> columns)
        {
            if (columns.Count == 0) return;
            script.Append("   ").Append(usage).Append(": ").AppendLine(TableIndexAdvisor.ColumnList(columns));
        }

        /// <summary>
        /// A predicate's column names without what the reader knows already: [db].[dbo].[Orders].[Status] as [o].[Status] is
        /// [o].[Status], one of the table's own is [Status], and another table's is [Customers].[CustomerID].
        /// </summary>
        internal static string ShortNames(string predicate, PlanTableInstance instance)
        {
            const string part = @"\[(?:[^\]]|\]\])+\]";
            var text = System.Text.RegularExpressions.Regex.Replace(predicate, $@"(?:{part}\.){{3}}{part} as ({part}\.{part})", "$1");
            text = text.Replace(PlanObjectReference.Quote(instance.Database) + "." + PlanObjectReference.Quote(instance.Schema) + "." + PlanObjectReference.Quote(instance.Table) + ".", string.Empty, StringComparison.Ordinal);
            return System.Text.RegularExpressions.Regex.Replace(text, $@"(?:{part}\.){{2}}({part}\.{part})", "$1");
        }

        /// <summary>
        /// A value as showplan wrote it, without the brackets it puts round numbers - (42) is 42.  It
        /// writes every value as a T-SQL literal already, strings quoted and prefixed, so nothing else
        /// needs changing.  Only a single pair enclosing the whole value is taken off: (1)+(2) keeps
        /// both of its.
        /// </summary>
        internal static string Literal(string value)
        {
            if (value.Length < 2 || value[0] != '(' || value[^1] != ')') return value;

            var depth = 0;
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '(') depth++;
                else if (value[i] == ')') depth--;

                // Closed before the end: the first bracket does not enclose the whole value.
                if (depth == 0 && i < value.Length - 1) return value;
            }

            return value[1..^1];
        }
    }
}
