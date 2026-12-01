using System.Text;
using DBADashAI.Models;

namespace DBADashAI.Services
{
    /// <summary>
    /// Turns a query plan into the prompt the model answers.  The query plan counterpart of
    /// <see cref="AiDeadlockPromptBuilder"/>, built on the same principle.
    ///
    /// The insights the caller already established go in ahead of the plan deliberately.  They cost
    /// nothing, they come from rules over the parsed plan, and putting them first means the model
    /// spends its reasoning on what they imply for this query rather than rediscovering them.  It also
    /// stops it contradicting the Warnings tab the user is looking at while they read the answer,
    /// which would leave them trusting neither.
    ///
    /// The operator summary goes in for a reason the deadlock prompt has no equivalent of: showplan
    /// reports subtree costs, which put 100% on the root of every plan, so a model reading the XML
    /// alone has to do the subtraction itself to find the expensive operator.  The caller has already
    /// done it.
    /// </summary>
    public class AiPlanPromptBuilder
    {
        public string Build(AiPlanAnalysisRequest request)
        {
            var prompt = new StringBuilder();

            prompt.AppendLine(
                "You are analysing a SQL Server execution plan for one statement, for a DBA who is looking at it right now.");
            prompt.AppendLine();
            prompt.AppendLine(
                "Answer in Markdown, using these four sections as level 2 headings, in this order.  " +
                "Keep to short paragraphs and lists; the answer is rendered and read on screen, not " +
                "parsed.  Use code formatting for object names, statements and settings.");
            foreach (var section in AnswerSections)
            {
                prompt.AppendLine(section);
            }
            prompt.AppendLine();
            prompt.AppendLine(
                request.IsActualPlan
                    ? "This is an actual plan, so the row counts and times are what happened, not what was expected.  " +
                      "Where an estimate and an actual disagree, that gap is usually the story."
                    : "This is an estimated plan.  There are no measurements in it, so anything about what actually " +
                      "happened would be inference - say so where it matters rather than asserting it.");
            prompt.AppendLine(
                "Do not restate the findings below - they are already on screen; build on them, and say so if you " +
                "disagree with one.  Do not invent object, index or column names that are not present.  A missing " +
                "index the optimizer asked for is a suggestion from a cost model that saw one statement, not a " +
                "recommendation - treat it as one, and say what it would cost elsewhere.");
            prompt.AppendLine();
            prompt.AppendLine(
                "The reader can ask follow-up questions after this answer.  Answer those directly and as briefly " +
                "as the question allows, without the four headings and without repeating what you have already " +
                "said - the whole conversation stays on their screen.  Everything above is still all you know " +
                "about this plan, so where a follow-up asks for something it does not contain, say what would " +
                "answer it rather than guessing.");

            prompt.Append(Data(request));

            return prompt.ToString();
        }

        /// <summary>The four headings an analysis is answered under - also what the MCP analyse-query-plan prompt asks for.</summary>
        public static readonly IReadOnlyList<string> AnswerSections =
        [
            "1. What this plan does - two or three sentences, in plain terms.",
            "2. Where the time goes - the operators that account for the cost, and why they cost it.",
            "3. What to do - ranked, cheapest and safest first, each with its trade-off.",
            "4. What to check next - what you cannot tell from the plan alone."
        ];

        /// <summary>
        /// The plan itself, without the instructions: what the model is asked about.  The MCP get-query-plan
        /// tool returns this, so a client's model is shown the same statement the AI service's would be.
        /// </summary>
        public static string Data(AiPlanAnalysisRequest request)
        {
            var prompt = new StringBuilder();

            Section(prompt, "Query identity (groups this statement across the plans it has had)", request.Signature);
            Section(prompt, "Plan identity (this shape of plan for it)", request.PlanHash);
            Section(prompt, "Instance", request.Instance);

            prompt.AppendLine();
            prompt.AppendLine("Statement:");
            prompt.AppendLine(request.StatementText);
            if (request.StatementTruncated) prompt.AppendLine("... (the statement was cut short)");

            Section(prompt, "Plan context", request.Context);
            Section(prompt, "Statement statistics", request.Statistics);
            Section(prompt, "Findings already established locally", request.Insights);
            Section(prompt, "Missing indexes the optimizer asked for", request.MissingIndexes);
            Section(prompt, "Operators by their own cost (cost of the operator itself, not its subtree)", request.Operators);
            Section(prompt, "Waits", request.Waits);
            Section(prompt, "Parameters", request.Parameters);
            Section(prompt, "Objects touched", request.Objects);

            AppendTableDefinitions(prompt, request);
            AppendPlanXml(prompt, request);

            return prompt.ToString();
        }

        /// <summary>
        /// The definitions of the tables the statement reads, where the caller had them.
        ///
        /// Their value is in what the plan cannot say: which indexes exist besides the one it used, what an index it
        /// scanned is keyed on, whether the table is a heap, which columns are nullable or computed, what a trigger does.
        /// Without them the commonest bad advice about a plan is an index that is already there.  Nothing is said when
        /// there are none, which is every plan from a file and every MCP client: the instructions already cover a model
        /// working from the plan alone.
        /// </summary>
        private static void AppendTableDefinitions(StringBuilder prompt, AiPlanAnalysisRequest request)
        {
            var definitions = request.TableDefinitions.Where(d => d is not null).ToList();
            if (definitions.Count == 0 && request.TableDefinitionsLeftOut.Count == 0) return;

            prompt.AppendLine();
            prompt.AppendLine(
                "Definitions of the tables the statement reads follow - columns, indexes, constraints, triggers and " +
                "statistics.  Use them: check an index you would suggest against the ones that exist, and prefer changing " +
                "an existing index to adding an overlapping one, saying which.  Each says where it came from - a schema " +
                "snapshot can be older than the plan, so an index the plan uses that is not in its table's definition was " +
                "probably added since, not invented.");

            foreach (var definition in definitions)
            {
                var details = new List<string>();
                if (!string.IsNullOrWhiteSpace(definition.ObjectType)) details.Add(definition.ObjectType!);
                if (!string.IsNullOrWhiteSpace(definition.Source)) details.Add(definition.Source!);
                if (definition.Truncated) details.Add("cut short");
                var name = string.IsNullOrWhiteSpace(definition.Database) ? definition.Name : $"{definition.Database}.{definition.Name}";

                prompt.AppendLine();
                prompt.AppendLine(details.Count == 0 ? $"-- {name}" : $"-- {name} ({string.Join(", ", details)})");

                if (string.IsNullOrWhiteSpace(definition.Ddl))
                {
                    prompt.AppendLine($"-- Not available: {definition.Note ?? "no definition was found."}");
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(definition.Note)) prompt.AppendLine($"-- {definition.Note}");
                prompt.AppendLine(definition.Ddl);

                var advice = definition.IndexAdvice?.Where(line => !string.IsNullOrWhiteSpace(line)).ToList() ?? new List<string>();
                if (advice.Count > 0)
                {
                    prompt.AppendLine();
                    prompt.AppendLine(
                        "The viewer checked the plan's missing index suggestions for this table against these indexes.  The " +
                        "suggestions are numbered for this table, best first; the findings are worked out from the " +
                        "definition and the plan's estimates, so build on them - confirm, qualify or overrule them, saying why - " +
                        "rather than repeating them.  Sizes are rough, from the column types; findings marked ! are warnings.");
                    foreach (var line in advice) prompt.AppendLine(line);
                }
            }

            if (request.TableDefinitionsLeftOut.Count > 0)
            {
                prompt.AppendLine();
                prompt.AppendLine(
                    "These tables' definitions were left out to keep the request a sensible size, so say so rather than " +
                    "assuming what indexes they have: " + string.Join(", ", request.TableDefinitionsLeftOut) + ".");
            }
        }

        /// <summary>
        /// The plan XML, where the caller sent it.
        ///
        /// It is optional in a way a deadlock graph is not: a plan can be hundreds of kilobytes, the
        /// reader can switch it off, and the summary above carries the figures an answer is mostly
        /// built from.  When it is absent the model is told so plainly, because the difference between
        /// "the plan does not say" and "I was not shown the plan" matters to whoever reads the answer.
        /// </summary>
        private static void AppendPlanXml(StringBuilder prompt, AiPlanAnalysisRequest request)
        {
            prompt.AppendLine();

            if (string.IsNullOrWhiteSpace(request.PlanXml))
            {
                prompt.AppendLine(
                    "The plan XML itself was not supplied - it was too large to send, or the reader chose not to " +
                    "send it.  Everything above is what you have.  Answer from it, and where something would need " +
                    "the XML - an individual operator's properties, the exact predicate on a scan - say that rather " +
                    "than inferring it.");
                return;
            }

            prompt.AppendLine("Showplan XML for this statement:");
            prompt.AppendLine(request.PlanXml);
        }

        private static void Section(StringBuilder prompt, string heading, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;

            prompt.AppendLine();
            prompt.AppendLine($"{heading}: {value}");
        }

        private static void Section(StringBuilder prompt, string heading, IReadOnlyList<string> values)
        {
            if (values.Count == 0) return;

            prompt.AppendLine();
            prompt.AppendLine($"{heading}:");
            foreach (var value in values)
            {
                prompt.AppendLine($"- {value}");
            }
        }
    }
}
