using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using DBADash.QueryPlan.Model;

namespace DBADash.QueryPlan
{
    /// <summary>
    /// Parses SQL Server showplan XML into an <see cref="ExecutionPlan"/>.
    ///
    /// Deliberately tolerant about the shape of the input, because plan XML reaches DBA Dash by
    /// several routes that wrap it differently:
    ///
    ///   * A bare ShowPlanXML document - what a .sqlplan file holds, and what
    ///     sys.dm_exec_query_plan and Query Store hand back.
    ///   * The same document nested inside something else - an extended events envelope, a
    ///     query_plan column inside a results element, an sp_BlitzCache row.
    ///
    /// Element names are matched on local name only, so a plan that arrives without its namespace
    /// declaration - which happens when one has been assembled by string concatenation somewhere
    /// upstream - still parses.  Missing attributes yield nulls rather than exceptions: showplan
    /// gains attributes with every release and drops them for operators they do not apply to, and a
    /// plan missing a figure is still worth drawing.
    /// </summary>
    public static class PlanParser
    {
        /// <summary>
        /// The most operators, or conditional statements, that can be inside one another.  Reading and drawing a plan
        /// call themselves for each level, and running out of stack ends the program, which for the web app and the
        /// MCP server is everyone's.  Expressions can be nested to any depth: adding a few hundred values together is enough
        /// for more levels than this, so they are read without calling anything again.
        /// </summary>
        public const int MaxDepth = 500;

        /// <summary>
        /// Children of a RelOp that describe the operator rather than being the operator's own body.
        /// Everything else is the body element - Sort, Hash, IndexScan, and the other hundred - and
        /// the body is where the nested operators and the type specific detail live.
        ///
        /// Matching by exclusion rather than keeping a list of body names: there are far more body
        /// elements than meta ones, they change between releases, and an unrecognised body still
        /// yields its attributes and its nested operators.
        /// </summary>
        private static readonly HashSet<string> RelOpMetaElements = new(StringComparer.Ordinal)
        {
            "OutputList",
            "Warnings",
            "RunTimeInformation",
            "RunTimePartitionSummary",
            "MemoryFractions",
            "InternalInfo",
            "DisplayEstimate"
        };

        /// <summary>
        /// Body attributes already surfaced as first class properties, so the catch-all list of
        /// remaining attributes does not repeat them.
        /// </summary>
        private static readonly HashSet<string> HandledBodyAttributes = new(StringComparer.Ordinal)
        {
            "Lookup",
            "Ordered",
            "StartupExpression"
        };

        /// <summary>
        /// Parse a showplan document.
        /// </summary>
        /// <exception cref="PlanParseException">
        /// The input is null, empty, not well formed XML, or contains no ShowPlanXML element.
        /// </exception>
        public static ExecutionPlan Parse(string? xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                throw new PlanParseException("The query plan is empty.");
            }

            XDocument document;
            try
            {
                // XDocument.Parse prohibits DTD processing by default on modern .NET, so external
                // entities in a plan from an untrusted source are not resolved.
                document = XDocument.Parse(StripLeadingByteOrderMark(xml));
            }
            catch (XmlException ex)
            {
                throw new PlanParseException($"The query plan is not well formed XML: {ex.Message}", ex);
            }

            var root = document.Root ?? throw new PlanParseException("The query plan is empty.");

            var showPlan = IsNamed(root, "ShowPlanXML")
                ? root
                : root.Descendants().FirstOrDefault(e => IsNamed(e, "ShowPlanXML"));

            if (showPlan is null)
            {
                throw new PlanParseException(
                    $"No ShowPlanXML element was found.  The root element is '{root.Name.LocalName}'.");
            }

            var statements = new List<PlanStatement>();

            // Every Statements element in the document, rather than walking BatchSequence and Batch
            // explicitly: a plan can arrive with either wrapper, with both, or with neither, and the
            // wrappers carry nothing we use.
            foreach (var statementsElement in ChildElements(showPlan, "BatchSequence")
                         .SelectMany(sequence => ChildElements(sequence, "Batch"))
                         .SelectMany(batch => ChildElements(batch, "Statements")))
            {
                CollectStatements(statementsElement, 0, statements);
            }

            // A plan that skipped the batch wrappers altogether - some tools emit Statements directly
            // under ShowPlanXML.
            if (statements.Count == 0)
            {
                foreach (var statementsElement in ChildElements(showPlan, "Statements"))
                {
                    CollectStatements(statementsElement, 0, statements);
                }
            }

            if (statements.Count == 0)
            {
                throw new PlanParseException("The query plan contains no statements.");
            }

            return new ExecutionPlan
            {
                Version = Attribute(showPlan, "Version"),
                Build = Attribute(showPlan, "Build"),
                Statements = statements
            };
        }

        /// <summary>
        /// Parse without throwing.  Returns false when the input is not a query plan.
        /// </summary>
        public static bool TryParse(string? xml, out ExecutionPlan? plan)
        {
            try
            {
                plan = Parse(xml);
                return true;
            }
            catch (PlanParseException)
            {
                plan = null;
                return false;
            }
        }

        /// <summary>
        /// The ShowPlanXML element of a document, on its own, as the .sqlplan every other tool
        /// expects.  A plan that arrived inside an extended events envelope or a query_plan column
        /// opens in this viewer as it stands, but SSMS and Plan Explorer want the bare document, so
        /// the envelope is dropped on the way out rather than the plan being refused.
        ///
        /// Returns the input unchanged when it is already a bare plan, so a .sqlplan handed straight
        /// back is byte for byte what arrived.
        /// </summary>
        /// <returns>False when the input is not well formed XML or holds no ShowPlanXML element.</returns>
        public static bool TryExtractShowPlanXml(string? xml, out string? showPlanXml)
        {
            showPlanXml = null;
            if (string.IsNullOrWhiteSpace(xml)) return false;

            XDocument document;
            try
            {
                document = XDocument.Parse(StripLeadingByteOrderMark(xml));
            }
            catch (XmlException)
            {
                return false;
            }

            var root = document.Root;
            if (root is null) return false;

            if (IsNamed(root, "ShowPlanXML"))
            {
                showPlanXml = xml;
                return true;
            }

            var showPlan = root.Descendants().FirstOrDefault(e => IsNamed(e, "ShowPlanXML"));
            if (showPlan is null) return false;

            // ToString carries the namespace declarations the element needs down from the envelope
            // it is being lifted out of, so the result stands on its own.
            showPlanXml = showPlan.ToString();
            return true;
        }

        /// <summary>
        /// A showplan document holding only <paramref name="statement"/>: the source's own
        /// ShowPlanXML element, version and build included, around just that statement.  For saving
        /// the one statement of a large batch that is being looked at as a plan of its own.
        ///
        /// The statement is taken from <see cref="PlanStatement.Xml"/>, which is what it was parsed
        /// from, so this holds exactly what the viewer shows.  A statement that contains others - a
        /// conditional, holding the statements of its branches - keeps them, since they are part of
        /// it.  When the source cannot be read the document is built without its version and build
        /// rather than refused, since the statement itself is in hand.
        /// </summary>
        /// <exception cref="ArgumentException">The statement was not parsed from a document, so has no XML.</exception>
        public static string ExtractStatementXml(string? sourceXml, PlanStatement statement)
        {
            ArgumentNullException.ThrowIfNull(statement);

            if (string.IsNullOrEmpty(statement.Xml))
            {
                throw new ArgumentException("The statement has no XML of its own.", nameof(statement));
            }

            var element = XElement.Parse(statement.Xml);

            XElement? source = null;
            if (TryExtractShowPlanXml(sourceXml, out var showPlanXml) && showPlanXml is not null)
            {
                source = XDocument.Parse(StripLeadingByteOrderMark(showPlanXml)).Root;
            }

            // Wrappers in the namespace the statement itself is in, so the document is consistent
            // whether it arrived with the showplan namespace declared or without.
            var ns = element.Name.Namespace;

            var root = new XElement(
                ns + "ShowPlanXML",
                source?.Attributes().Where(a => a.IsNamespaceDeclaration || a.Name.LocalName is "Version" or "Build") ?? [],
                new XElement(ns + "BatchSequence",
                    new XElement(ns + "Batch",
                        new XElement(ns + "Statements", element))));

            // A comment on the source plan — the live-plan mark — is not part of the statement element, so it has to
            // be copied on or a statement saved out of a live plan would open as an ordinary one.
            var comments = source?.Nodes().OfType<XComment>().Select(comment => new XComment(comment.Value)).ToList();
            if (comments is { Count: > 0 }) root.AddFirst(comments);

            return root.ToString();
        }

        /// <summary>
        /// The RelOp element of one operator, as it appears in the statement's XML, for reading what
        /// the viewer does not parse.  The operators below it are each replaced by a comment naming
        /// them: they have their own fragment, and left in, the root's would be the whole plan.
        /// Null when the statement has no XML or no RelOp with that node id.
        /// </summary>
        public static string? ExtractOperatorXml(PlanStatement statement, int nodeId)
        {
            ArgumentNullException.ThrowIfNull(statement);
            if (string.IsNullOrEmpty(statement.Xml)) return null;

            var id = nodeId.ToString(CultureInfo.InvariantCulture);
            var relOp = XElement.Parse(statement.Xml)
                .Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("NodeId") == id);
            if (relOp is null) return null;

            // Outermost RelOps below this one only - ToList first, since replacing them edits the tree.
            var children = relOp.Descendants()
                .Where(e => e.Name.LocalName == "RelOp" && e.Ancestors().First(a => a.Name.LocalName == "RelOp") == relOp)
                .ToList();
            foreach (var child in children)
            {
                child.ReplaceWith(new XComment(
                    $" RelOp NodeId=\"{(string?)child.Attribute("NodeId")}\" PhysicalOp=\"{(string?)child.Attribute("PhysicalOp")}\" omitted "));
            }

            return relOp.ToString();
        }

        /// <summary>
        /// A cheap check that a string looks like a plan, for deciding whether to offer the viewer at
        /// all.  Looks at the text rather than parsing, because this is asked about grid cells and
        /// clipboard contents where the answer is usually no.
        /// </summary>
        public static bool LooksLikeExecutionPlan(string? xml) =>
            !string.IsNullOrWhiteSpace(xml) &&
            xml.Contains("ShowPlanXML", StringComparison.Ordinal);

        // ---------------------------------------------------------------- statements

        /// <summary>
        /// Build a statement for every Stmt* element under <paramref name="statements"/>, then
        /// recurse into the branches of the ones that contain further statements.
        /// </summary>
        private static void CollectStatements(XElement statements, int level, List<PlanStatement> results)
        {
            if (level >= MaxDepth) throw new PlanParseException($"The query plan has statements nested more than {MaxDepth} levels deep.");

            foreach (var element in statements.Elements())
            {
                if (!element.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal)) continue;

                var statement = BuildStatement(element, level);

                // A cursor holds several plans - the population query, the fetch query - under
                // CursorPlan/Operation rather than one plan of its own.  Each is worth its own entry
                // in the selector, so the reader can see the fetch plan that is actually slow.
                var cursorPlans = ChildElements(element, "CursorPlan")
                    .SelectMany(cursor => ChildElements(cursor, "Operation"))
                    .ToList();

                if (statement.HasPlan || cursorPlans.Count == 0)
                {
                    results.Add(statement);
                }

                for (var i = 0; i < cursorPlans.Count; i++)
                {
                    var operation = cursorPlans[i];
                    var queryPlan = ChildElements(operation, "QueryPlan").FirstOrDefault();
                    if (queryPlan is null) continue;

                    var operationStatement = BuildStatement(element, level + 1);

                    // Its own XML is the cursor with only this operation left in it, so saving or
                    // analysing the statement shown gives that operation's plan and not all of them.
                    operationStatement.Xml = XmlForOperation(element, i);
                    operationStatement.StatementType = Attribute(operation, "OperationType") ?? "Cursor Operation";
                    ApplyQueryPlan(operationStatement, queryPlan);
                    results.Add(operationStatement);
                }

                // A conditional holds the statements of its branches, which are statements in their
                // own right and belong in the selector one level in.
                foreach (var branch in element.Elements())
                {
                    foreach (var nested in ChildElements(branch, "Statements"))
                    {
                        CollectStatements(nested, level + 1, results);
                    }
                }
            }
        }

        /// <summary>
        /// A cursor statement's element with every operation but the one at
        /// <paramref name="operationIndex"/> removed, in the order CollectStatements lists them.
        /// Read back it is the cursor with a single operation, which is listed as that operation's
        /// statement and nothing else.
        /// </summary>
        private static string XmlForOperation(XElement cursor, int operationIndex)
        {
            // Not new XElement(cursor), which calls itself for each level and can run out of stack
            using var reader = cursor.CreateReader();
            var copy = XElement.Load(reader, LoadOptions.PreserveWhitespace);

            var operations = ChildElements(copy, "CursorPlan")
                .SelectMany(plan => ChildElements(plan, "Operation"))
                .ToList();

            for (var i = 0; i < operations.Count; i++)
            {
                if (i != operationIndex) operations[i].Remove();
            }

            return copy.ToString(SaveOptions.DisableFormatting);
        }

        private static PlanStatement BuildStatement(XElement element, int level)
        {
            var statement = new PlanStatement
            {
                StatementId = Int(Attribute(element, "StatementId")),
                StatementText = Attribute(element, "StatementText"),
                StatementType = Attribute(element, "StatementType"),
                StatementSubTreeCost = Double(Attribute(element, "StatementSubTreeCost")) ?? 0,
                StatementEstRows = Double(Attribute(element, "StatementEstRows")),
                OptimisationLevel = Attribute(element, "StatementOptmLevel"),
                OptimisationEarlyAbortReason = Attribute(element, "StatementOptmEarlyAbortReason"),
                QueryHash = Attribute(element, "QueryHash"),
                QueryPlanHash = Attribute(element, "QueryPlanHash"),
                RetrievedFromCache = Bool(Attribute(element, "RetrievedFromCache")),
                CardinalityEstimationModelVersion = Attribute(element, "CardinalityEstimationModelVersion"),
                NestingLevel = level,
                // Kept because one statement of a batch is the unit anything reasoning about a plan
                // works on - an AI analysis sends this rather than the whole document.  Unformatted:
                // it is only ever read by a machine, and showplan indentation is most of its bulk.
                Xml = element.ToString(SaveOptions.DisableFormatting)
            };

            var queryPlan = ChildElements(element, "QueryPlan").FirstOrDefault();
            if (queryPlan is not null) ApplyQueryPlan(statement, queryPlan);

            return statement;
        }

        private static void ApplyQueryPlan(PlanStatement statement, XElement queryPlan)
        {
            statement.DegreeOfParallelism = Int(Attribute(queryPlan, "DegreeOfParallelism"));
            statement.CachedPlanSizeKb = Long(Attribute(queryPlan, "CachedPlanSize"));
            statement.CompileTimeMs = Long(Attribute(queryPlan, "CompileTime"));
            statement.CompileCpuMs = Long(Attribute(queryPlan, "CompileCPU"));
            statement.CompileMemoryKb = Long(Attribute(queryPlan, "CompileMemory"));
            statement.NonParallelPlanReason = Attribute(queryPlan, "NonParallelPlanReason");
            statement.ExclusiveProfileTimeActive = Bool(Attribute(queryPlan, "ExclusiveProfileTimeActive"));

            if (ChildElements(queryPlan, "MemoryGrantInfo").FirstOrDefault() is { } grant)
            {
                statement.MemoryGrant = new PlanMemoryGrantInfo
                {
                    SerialRequiredMemoryKb = Long(Attribute(grant, "SerialRequiredMemory")),
                    SerialDesiredMemoryKb = Long(Attribute(grant, "SerialDesiredMemory")),
                    RequiredMemoryKb = Long(Attribute(grant, "RequiredMemory")),
                    DesiredMemoryKb = Long(Attribute(grant, "DesiredMemory")),
                    RequestedMemoryKb = Long(Attribute(grant, "RequestedMemory")),
                    GrantedMemoryKb = Long(Attribute(grant, "GrantedMemory")),
                    MaxUsedMemoryKb = Long(Attribute(grant, "MaxUsedMemory")),
                    MaxQueryMemoryKb = Long(Attribute(grant, "MaxQueryMemory")),
                    GrantWaitTimeMs = Long(Attribute(grant, "GrantWaitTime")),
                    IsMemoryGrantFeedbackAdjusted = Attribute(grant, "IsMemoryGrantFeedbackAdjusted"),
                    LastRequestedMemoryKb = Long(Attribute(grant, "LastRequestedMemory"))
                };
            }

            if (ChildElements(queryPlan, "QueryTimeStats").FirstOrDefault() is { } times)
            {
                statement.QueryTimeStats = new PlanQueryTimeStats
                {
                    CpuMs = Long(Attribute(times, "CpuTime")),
                    ElapsedMs = Long(Attribute(times, "ElapsedTime")),
                    UdfCpuMs = Long(Attribute(times, "UdfCpuTime")),
                    UdfElapsedMs = Long(Attribute(times, "UdfElapsedTime"))
                };
            }

            if (ChildElements(queryPlan, "ThreadStat").FirstOrDefault() is { } threads)
            {
                statement.UsedThreads = Int(Attribute(threads, "UsedThreads"));
                statement.ReservedThreads = ChildElements(threads, "ThreadReservation")
                    .Select(r => Int(Attribute(r, "ReservedThreads")) ?? 0)
                    .DefaultIfEmpty(0)
                    .Sum();
            }

            statement.WaitStats = ChildElements(queryPlan, "WaitStats")
                .SelectMany(w => ChildElements(w, "Wait"))
                .Select(wait => new PlanWaitStat
                {
                    WaitType = Attribute(wait, "WaitType") ?? string.Empty,
                    WaitTimeMs = Long(Attribute(wait, "WaitTimeMs")) ?? 0,
                    WaitCount = Long(Attribute(wait, "WaitCount")) ?? 0
                })
                .OrderByDescending(w => w.WaitTimeMs)
                .ToList();

            statement.Parameters = ChildElements(queryPlan, "ParameterList")
                .SelectMany(list => ChildElements(list, "ColumnReference"))
                .Select(parameter => new PlanParameter
                {
                    Name = Attribute(parameter, "Column") ?? string.Empty,
                    DataType = Attribute(parameter, "ParameterDataType"),
                    CompiledValue = Attribute(parameter, "ParameterCompiledValue"),
                    RuntimeValue = Attribute(parameter, "ParameterRuntimeValue")
                })
                .ToList();

            statement.SetOptions = FindElement(queryPlan, "StatementSetOptions")?.Attributes()
                .Select(a => new KeyValuePair<string, string>(a.Name.LocalName, a.Value))
                .ToList() ?? [];

            statement.MissingIndexes = ParseMissingIndexes(queryPlan);
            statement.Warnings =ParseWarnings(ChildElements(queryPlan, "Warnings").FirstOrDefault());
            statement.Properties = BuildStatementProperties(statement, queryPlan);

            var rootRelOp = ChildElements(queryPlan, "RelOp").FirstOrDefault();
            if (rootRelOp is null) return;

            var elements = new List<(PlanOperator Node, XElement RelOp, XElement? Body)>();
            statement.RootOperator = ParseOperator(rootRelOp, null, 0, elements);

            // Costs are derived, not given: showplan only reports subtree costs, so every operator
            // looks to cost whatever its children cost until the subtraction is done.
            var total = Math.Max(statement.StatementSubTreeCost, statement.RootOperator.EstimatedTotalSubtreeCost);
            ApplyCosts(statement.RootOperator, total);

            // Own times are derived the same way, from the children's figures.
            PlanOperatorTiming.Apply(statement.RootOperator, statement.ExclusiveProfileTimeActive == true);

            // Before the properties, so that a property list can say what a name means - an output
            // list of Expr1033 says nothing without the expression beside it.
            foreach (var (node, _, body) in elements)
            {
                node.DefinedExpressions = ParseDefinedExpressions(node, body).ToList();
            }

            statement.Expressions = PlanExpressions.Resolve(
                elements.SelectMany(e => e.Node.DefinedExpressions).ToList());

            // The property lists are built last, because they show the derived cost and times - and
            // those can only be derived once the children have been parsed.  Built during the parse,
            // every operator reported a cost of zero.
            foreach (var (node, relOp, body) in elements)
            {
                node.Properties = BuildOperatorProperties(node, relOp, body, statement);
            }

            // And where each expression is used, after the properties, because that is what is
            // searched for the names - see PlanExpressions.
            PlanExpressions.ApplyUsage(statement.Expressions, statement.Operators);

            // Same again for the warnings showplan reported against the statement: which operator a
            // conversion happens in is in its properties, and nowhere else.
            PlanWarningLocator.Locate(statement);

            NameTempTablesAsTheQueryDoes(statement);
        }

        /// <summary>
        /// A missing index on a temp table names it as tempdb stores it - the query's name, padded
        /// with underscores, then a hex suffix - while the operator that reads it carries the name
        /// the query used.  Left that way the two are different tables: the recommendation reaches no
        /// operator, and the CREATE INDEX it writes names a table nobody can see.
        ///
        /// Put back from the operators rather than by trimming the padding off, because the padding
        /// and the last character of a name that ends in an underscore are the same character.  The
        /// longest name an operator in this statement reads is the one the recommendation is about;
        /// where no operator reads it, the stored name is left alone, because nothing in the plan
        /// says what the query called it.
        /// </summary>
        private static void NameTempTablesAsTheQueryDoes(PlanStatement statement)
        {
            if (statement.MissingIndexes.Count == 0) return;

            var names = statement.Operators
                .SelectMany(op => op.Objects)
                .Select(o => o.Table)
                .Where(table => !string.IsNullOrEmpty(table) && table![0] == '#')
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(table => table!.Length)
                .ToList();

            if (names.Count == 0) return;

            foreach (var index in statement.MissingIndexes)
            {
                if (names.FirstOrDefault(name => PlanObjectReference.IsStoredTempTableName(index.Table, name)) is { } match)
                {
                    index.Table = match;
                }
            }
        }

        private static IReadOnlyList<PlanMissingIndex> ParseMissingIndexes(XElement queryPlan)
        {
            var results = new List<PlanMissingIndex>();

            foreach (var group in ChildElements(queryPlan, "MissingIndexes")
                         .SelectMany(m => ChildElements(m, "MissingIndexGroup")))
            {
                var impact = Double(Attribute(group, "Impact")) ?? 0;

                foreach (var index in ChildElements(group, "MissingIndex"))
                {
                    results.Add(new PlanMissingIndex
                    {
                        Impact = impact,
                        Database = PlanObjectReference.Unquote(Attribute(index, "Database")),
                        Schema = PlanObjectReference.Unquote(Attribute(index, "Schema")),
                        Table = PlanObjectReference.Unquote(Attribute(index, "Table")),
                        EqualityColumns = MissingIndexColumns(index, "EQUALITY"),
                        InequalityColumns = MissingIndexColumns(index, "INEQUALITY"),
                        IncludedColumns = MissingIndexColumns(index, "INCLUDE")
                    });
                }
            }

            return results.OrderByDescending(i => i.Impact).ToList();
        }

        private static IReadOnlyList<string> MissingIndexColumns(XElement index, string usage) =>
            ChildElements(index, "ColumnGroup")
                .Where(g => string.Equals(Attribute(g, "Usage"), usage, StringComparison.OrdinalIgnoreCase))
                .SelectMany(g => ChildElements(g, "Column"))
                .Select(c => PlanObjectReference.Unquote(Attribute(c, "Name")))
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => name!)
                .ToList();

        // ---------------------------------------------------------------- operators

        /// <summary>
        /// Parse an operator and everything under it.  Each operator's elements are recorded in
        /// <paramref name="elements"/> so its property list can be built once the costs are known -
        /// see <see cref="ApplyQueryPlan"/>.
        /// </summary>
        private static PlanOperator ParseOperator(
            XElement relOp,
            PlanOperator? parent,
            int depth,
            List<(PlanOperator Node, XElement RelOp, XElement? Body)> elements)
        {
            if (depth >= MaxDepth) throw new PlanParseException($"The query plan has operators nested more than {MaxDepth} levels deep.");

            var (operatorNode, body) = ReadOperator(relOp, parent, depth);
            elements.Add((operatorNode, relOp, body));

            // Nested operators live inside the body element, not directly under the RelOp.
            var children = new List<PlanOperator>();
            if (body is not null)
            {
                foreach (var childRelOp in ChildRelOps(body))
                {
                    children.Add(ParseOperator(childRelOp, operatorNode, depth + 1, elements));
                }
            }

            operatorNode.Children = children;
            return operatorNode;
        }

        /// <summary>
        /// One operator, without its inputs.  Apart from <see cref="ParseOperator"/> because that calls itself for each
        /// level, and all that this uses would be kept on the stack for each of them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (PlanOperator Operator, XElement? Body) ReadOperator(XElement relOp, PlanOperator? parent, int depth)
        {
            var body = relOp.Elements().FirstOrDefault(e => !RelOpMetaElements.Contains(e.Name.LocalName));

            var physicalOp = Attribute(relOp, "PhysicalOp");
            var logicalOp = Attribute(relOp, "LogicalOp");
            var isLookup = body is not null && Bool(Attribute(body, "Lookup")) == true;
            var storage = body is null
                ? null
                : ChildElements(body, "Object").Select(o => Attribute(o, "Storage")).FirstOrDefault(s => s is not null);
            var memoryFractions = ChildElements(relOp, "MemoryFractions").FirstOrDefault();

            var operatorNode = new PlanOperator
            {
                NodeId = Int(Attribute(relOp, "NodeId")) ?? 0,
                PhysicalOp = physicalOp,
                LogicalOp = logicalOp,
                Kind = PlanOperatorClassifier.Classify(physicalOp, logicalOp, isLookup, storage),
                Parent = parent,
                Depth = depth,
                EstimateRows = Double(Attribute(relOp, "EstimateRows")) ?? 0,
                EstimateRowsWithoutRowGoal = Double(Attribute(relOp, "EstimateRowsWithoutRowGoal")),
                TableCardinality = Double(Attribute(relOp, "TableCardinality")),
                EstimateIO = Double(Attribute(relOp, "EstimateIO")) ?? 0,
                EstimateCPU = Double(Attribute(relOp, "EstimateCPU")) ?? 0,
                EstimateRebinds = Double(Attribute(relOp, "EstimateRebinds")),
                EstimateRewinds = Double(Attribute(relOp, "EstimateRewinds")),
                EstimatedExecutionMode = Attribute(relOp, "EstimatedExecutionMode"),
                EstimatedTotalSubtreeCost = Double(Attribute(relOp, "EstimatedTotalSubtreeCost")) ?? 0,
                AvgRowSize = Double(Attribute(relOp, "AvgRowSize")),
                IsParallel = Bool(Attribute(relOp, "Parallel")) ?? false,
                IsPartitioned = Bool(Attribute(relOp, "Partitioned")) ?? false,
                IsLookup = isLookup,
                IsOrdered = body is null ? null : Bool(Attribute(body, "Ordered")),
                MemoryFractionInput = memoryFractions is null ? null : Double(Attribute(memoryFractions, "Input")),
                MemoryFractionOutput = memoryFractions is null ? null : Double(Attribute(memoryFractions, "Output")),
                OutputList = ParseColumnReferences(ChildElements(relOp, "OutputList").FirstOrDefault()),
                Warnings = ParseWarnings(ChildElements(relOp, "Warnings").FirstOrDefault()),
                Runtime = ParseRuntime(ChildElements(relOp, "RunTimeInformation").FirstOrDefault())
            };

            if (body is not null)
            {
                operatorNode.Objects = ChildElements(body, "Object").Select(ParseObject).ToList();
                operatorNode.Predicate = ScalarString(ChildElements(body, "Predicate").FirstOrDefault());
                operatorNode.SeekPredicate = DescribeSeekPredicates(body);
                operatorNode.SetPredicate = DescribeSetPredicates(body);
                operatorNode.ColumnUses = ParseColumnUses(body, operatorNode.Kind);
            }

            if (operatorNode.IsPartitioned) operatorNode.Partitions = ParsePartitions(relOp, body);

            return (operatorNode, body);
        }

        /// <summary>
        /// The RelOp elements belonging to this operator: the ones reachable without passing through
        /// another RelOp on the way.  A depth first walk that stops at each RelOp rather than
        /// scanning every descendant and filtering, so a deep plan does not cost quadratic time.
        /// </summary>
        private static IEnumerable<XElement> ChildRelOps(XElement body)
        {
            var open = new Stack<IEnumerator<XElement>>();
            open.Push(body.Elements().GetEnumerator());
            while (open.TryPeek(out var elements))
            {
                if (!elements.MoveNext()) open.Pop();
                else if (IsNamed(elements.Current, "RelOp")) yield return elements.Current;
                else open.Push(elements.Current.Elements().GetEnumerator());
            }
        }

        private static PlanObjectReference ParseObject(XElement element) => new()
        {
            Database = PlanObjectReference.Unquote(Attribute(element, "Database")),
            Schema = PlanObjectReference.Unquote(Attribute(element, "Schema")),
            Table = PlanObjectReference.Unquote(Attribute(element, "Table")),
            Index = PlanObjectReference.Unquote(Attribute(element, "Index")),
            IndexKind = Attribute(element, "IndexKind"),
            Alias = PlanObjectReference.Unquote(Attribute(element, "Alias")),
            Storage = Attribute(element, "Storage")
        };

        private static IReadOnlyList<PlanColumnReference> ParseColumnReferences(XElement? parent)
        {
            if (parent is null) return [];

            return ChildElements(parent, "ColumnReference").Select(ParseColumnReference).ToList();
        }

        private static PlanColumnReference ParseColumnReference(XElement column) => new()
        {
            Database = PlanObjectReference.Unquote(Attribute(column, "Database")),
            Schema = PlanObjectReference.Unquote(Attribute(column, "Schema")),
            Table = PlanObjectReference.Unquote(Attribute(column, "Table")),
            Alias = PlanObjectReference.Unquote(Attribute(column, "Alias")),
            Column = Attribute(column, "Column"),
            ComputedColumn = Attribute(column, "ComputedColumn"),
            ParameterCompiledValue = Attribute(column, "ParameterCompiledValue")
        };

        /// <summary>The elements whose columns are what a join joins on, whatever the join.</summary>
        private static readonly HashSet<string> JoinColumnElements = new(StringComparer.Ordinal)
        {
            "HashKeysBuild", "HashKeysProbe", "ProbeResidual", "InnerSideJoinColumns", "OuterSideJoinColumns", "Residual"
        };

        /// <summary>Functions that return a value for a NULL argument, as showplan names them.  Most return NULL for one.</summary>
        private static readonly HashSet<string> NullTolerantFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "isnull", "concat", "concat_ws", "isnumeric", "isdate", "checksum", "binary_checksum", "greatest", "least"
        };

        /// <summary>An element whose children <see cref="ParseColumnUses"/> is reading, and what applies to them</summary>
        private sealed record ColumnUseElement(XElement Element, IEnumerator<XElement> Children, PlanColumnRole Role, string? WrappedIn, bool IsDefinedValue, string? Comparison, bool Alternative)
        {
            public int Operands { get; set; }
            public int RangeColumns { get; set; }
        }

        /// <summary>
        /// Every column the operator names in its own elements - not its children's, which are operators of their own -
        /// with what it does with each: seeks on it, filters on it, joins on it.  From the plan's ColumnReference
        /// elements, which say which table and alias each belongs to, where the predicate text says it only loosely.
        /// </summary>
        private static IReadOnlyList<PlanColumnUse> ParseColumnUses(XElement body, PlanOperatorKind kind)
        {
            var uses = new List<PlanColumnUse>();
            var isRead = PlanTableIndexAccess.AccessOf(kind) is PlanTableAccess.Seek or PlanTableAccess.Scan or PlanTableAccess.Lookup;
            var isJoin = kind is PlanOperatorKind.NestedLoops or PlanOperatorKind.HashMatchJoin or PlanOperatorKind.MergeJoin or PlanOperatorKind.AdaptiveJoin;
            // Expressions can be thousands of levels deep, so the elements being read are kept here rather than by calling Read for the ones inside.
            var open = new Stack<ColumnUseElement>();
            Enter(body, PlanColumnRole.Other, null, isDefinedValue: false, comparison: null, alternative: false);
            while (open.TryPeek(out var next))
            {
                if (next.Children.MoveNext()) Read(next, next.Children.Current);
                else open.Pop();
            }
            return uses;

            // alternative: under an OR or a NOT, where a comparison doesn't decide on its own whether a row is kept - so it
            // is recorded as no comparison: neither a range that bounds a seek nor a NULL that matches nothing.
            void Enter(XElement element, PlanColumnRole role, string? wrappedIn, bool isDefinedValue, string? comparison, bool alternative) =>
                open.Push(new ColumnUseElement(element, element.Elements().GetEnumerator(), role, wrappedIn, isDefinedValue, comparison, alternative));

            void Read(ColumnUseElement parent, XElement child)
            {
                var (element, _, role, wrappedIn, isDefinedValue, comparison, alternative) = parent;
                var name = child.Name.LocalName;
                if (name == "RelOp") return;

                var childRole = role;
                var childWrapped = wrappedIn;
                var childComparison = comparison;
                var childAlternative = alternative;
                // A comparison's second operand sees it the other way round: in "@from <= col", col is GE.
                if (element.Name.LocalName == "Compare" && name == "ScalarOperator" && parent.Operands++ == 1) childComparison = Reversed(comparison);

                switch (name)
                {
                    case "RangeColumns": childRole = PlanColumnRole.SeekKey; break;
                    case "RangeExpressions": childRole = PlanColumnRole.SeekValue; break;
                    // A seek's ranges: equal to its prefix, from its start, to its end.
                    case "Prefix":
                    case "StartRange":
                    case "EndRange":
                        childComparison = Attribute(child, "ScanType");
                        break;
                    // A seek for IS NOT NULL names its column straight.
                    case "IsNotNull":
                        childRole = PlanColumnRole.SeekKey;
                        childComparison = "IS NOT";
                        break;
                    case "OuterReferences": childRole = PlanColumnRole.OuterReference; break;
                    case "DefinedValues": childRole = PlanColumnRole.Defined; break;
                    case "Predicate" when element == body:
                        childRole = isRead ? PlanColumnRole.Residual : isJoin ? PlanColumnRole.Join : PlanColumnRole.Filter;
                        break;
                    case "Intrinsic" when string.Equals(Attribute(child, "FunctionName"), "PROBE", StringComparison.OrdinalIgnoreCase):
                        childRole = PlanColumnRole.Probe;
                        break;
                    case "Intrinsic" when string.Equals(Attribute(child, "FunctionName"), "like", StringComparison.OrdinalIgnoreCase):
                        childWrapped ??= "LIKE";
                        childComparison = "LIKE";
                        break;
                    // What ISNULL or CONCAT hands on for a NULL isn't NULL, so a NULL in it can still match.
                    case "Intrinsic" when Attribute(child, "FunctionName") is { } function && NullTolerantFunctions.Contains(function):
                        childWrapped ??= function.ToUpperInvariant();
                        childComparison = null;
                        break;
                    case "Intrinsic":
                        childWrapped ??= Attribute(child, "FunctionName")?.ToUpperInvariant();
                        break;
                    case "Convert":
                        childWrapped ??= Bool(Attribute(child, "Implicit")) == true
                            ? "CONVERT_IMPLICIT(" + Attribute(child, "DataType") + ")"
                            : "CONVERT";
                        break;
                    case "UserDefinedFunction":
                        childWrapped ??= PlanObjectReference.Unquote(Attribute(child, "FunctionName")) ?? "a function";
                        childComparison = null;
                        break;
                    case "Arithmetic":
                        childWrapped ??= "arithmetic";
                        break;
                    // CASE, IIF and COALESCE: which branch a value reaches the comparison through isn't known, and a
                    // condition that isn't met picks another branch rather than leaving the row out.
                    case "IF":
                        childComparison = null;
                        childAlternative = true;
                        break;
                    // A comparison's operands each start unwrapped.
                    case "Compare":
                        childWrapped = null;
                        childComparison = Attribute(child, "CompareOp");
                        break;
                    case "Logical":
                        childWrapped = null;
                        childComparison = null;
                        childAlternative |= !string.Equals(Attribute(child, "Operation"), "AND", StringComparison.OrdinalIgnoreCase);
                        break;
                    default:
                        if (JoinColumnElements.Contains(name) && element == body) childRole = PlanColumnRole.Join;
                        break;
                }

                // A seek for IS NULL is written as one equal to NULL.
                if (name == "ColumnReference" && element.Name.LocalName == "RangeColumns" && SeeksNull(element, parent.RangeColumns++) && comparison == "EQ")
                {
                    childComparison = "IS";
                }

                if (name == "ColumnReference")
                {
                    // A DefinedValue names the column it defines first; the expression after it uses columns.
                    var defines = role == PlanColumnRole.Defined && isDefinedValue;
                    uses.Add(new PlanColumnUse(ParseColumnReference(child),
                        defines ? PlanColumnRole.Defined : role == PlanColumnRole.Defined ? PlanColumnRole.Other : childRole, childWrapped,
                        defines || childAlternative ? null : childComparison));

                    // A constant expression's definition sits inside the reference that names it.
                    Enter(child, role == PlanColumnRole.Defined ? PlanColumnRole.Other : childRole, childWrapped, isDefinedValue: false, childComparison, childAlternative);
                    return;
                }

                // Inside a DefinedValue only its first ColumnReference is the one it defines; the rest is its expression.
                if (name == "DefinedValue")
                {
                    Enter(child, PlanColumnRole.Defined, childWrapped, isDefinedValue: true, comparison: null, alternative: false);
                    return;
                }

                if (role == PlanColumnRole.Defined && isDefinedValue && name == "ScalarOperator")
                {
                    Enter(child, PlanColumnRole.Other, childWrapped, isDefinedValue: false, comparison: null, alternative: false);
                    return;
                }

                Enter(child, childRole, childWrapped, isDefinedValue: false, childComparison, childAlternative);
            }

            // Whether what a seek seeks this column for - its range expressions go with its columns by position - is the constant NULL.
            static bool SeeksNull(XElement rangeColumns, int column) =>
                rangeColumns.Parent is { } range && ChildElements(range, "RangeExpressions").SelectMany(e => ChildElements(e, "ScalarOperator"))
                    .ElementAtOrDefault(column) is { } value &&
                ChildElements(value, "Const").Any(c => PlanAccessPath.IsNull(Attribute(c, "ConstValue")));

            static string? Reversed(string? comparison) => comparison switch
            {
                "GE" => "LE",
                "GT" => "LT",
                "LE" => "GE",
                "LT" => "GT",
                _ => comparison
            };
        }

        private static PlanRuntimeCounters? ParseRuntime(XElement? runTimeInformation)
        {
            if (runTimeInformation is null) return null;

            var threads = ChildElements(runTimeInformation, "RunTimeCountersPerThread")
                .Select(thread => new PlanThreadCounters
                {
                    Thread = Int(Attribute(thread, "Thread")) ?? 0,
                    ActualRows = Long(Attribute(thread, "ActualRows")) ?? 0,
                    ActualRowsRead = Long(Attribute(thread, "ActualRowsRead")),
                    ActualExecutions = Long(Attribute(thread, "ActualExecutions")) ?? 0,
                    ActualEndOfScans = Long(Attribute(thread, "ActualEndOfScans")),
                    ActualElapsedMs = Long(Attribute(thread, "ActualElapsedms")),
                    ActualCpuMs = Long(Attribute(thread, "ActualCPUms")),
                    ActualScans = Long(Attribute(thread, "ActualScans")),
                    ActualLogicalReads = Long(Attribute(thread, "ActualLogicalReads")),
                    ActualPhysicalReads = Long(Attribute(thread, "ActualPhysicalReads")),
                    ActualReadAheads = Long(Attribute(thread, "ActualReadAheads")),
                    ActualLobLogicalReads = Long(Attribute(thread, "ActualLobLogicalReads")),
                    ActualLobPhysicalReads = Long(Attribute(thread, "ActualLobPhysicalReads")),
                    ActualExecutionMode = Attribute(thread, "ActualExecutionMode"),
                    IsInterleavedExecuted = Bool(Attribute(thread, "IsInterleavedExecuted")) ?? false,
                    Batches = Long(Attribute(thread, "Batches")),
                    InputMemoryGrantKb = Long(Attribute(thread, "InputMemoryGrant")),
                    OutputMemoryGrantKb = Long(Attribute(thread, "OutputMemoryGrant")),
                    UsedMemoryGrantKb = Long(Attribute(thread, "UsedMemoryGrant"))
                })
                .ToList();

            // The element is present but empty on some plans.  Treating that as an estimated plan is
            // right: there are no measurements, and inventing zeroes would report a query that
            // returned rows as having returned none.
            return threads.Count == 0 ? null : new PlanRuntimeCounters(threads);
        }

        /// <summary>
        /// Fill in <see cref="PlanOperator.OperatorCost"/> and the two percentages, top down.
        /// </summary>
        private static void ApplyCosts(PlanOperator node, double statementCost)
        {
            var childCost = node.Children.Sum(c => c.EstimatedTotalSubtreeCost);

            // Rounding in the plan can make the subtraction very slightly negative, and a negative
            // cost would render as a negative bar.
            node.OperatorCost = Math.Max(0, node.EstimatedTotalSubtreeCost - childCost);

            if (statementCost > 0)
            {
                node.CostPercent = node.OperatorCost / statementCost;
                node.SubtreeCostPercent = node.EstimatedTotalSubtreeCost / statementCost;
            }

            foreach (var child in node.Children) ApplyCosts(child, statementCost);
        }

        // ---------------------------------------------------------------- warnings

        private static IReadOnlyList<PlanWarning> ParseWarnings(XElement? warnings)
        {
            if (warnings is null) return [];

            var results = new List<PlanWarning>();

            if (Bool(Attribute(warnings, "NoJoinPredicate")) == true)
            {
                results.Add(new PlanWarning(
                    PlanWarningKind.NoJoinPredicate,
                    "No join predicate",
                    "Every row of one input is matched against every row of the other.",
                    PlanWarningSeverity.Critical));
            }

            if (Bool(Attribute(warnings, "UnmatchedIndexes")) == true)
            {
                results.Add(new PlanWarning(
                    PlanWarningKind.UnmatchedIndexes,
                    "Unmatched index",
                    "A filtered index could not be used, usually because a predicate is parameterised.",
                    PlanWarningSeverity.Information));
            }

            if (Bool(Attribute(warnings, "SpatialGuess")) == true)
            {
                results.Add(new PlanWarning(
                    PlanWarningKind.SpatialGuess,
                    "Spatial guess",
                    "The optimiser guessed the selectivity of a spatial predicate.",
                    PlanWarningSeverity.Information));
            }

            if (Bool(Attribute(warnings, "FullUpdateForOnlineIndexBuild")) == true)
            {
                results.Add(new PlanWarning(
                    PlanWarningKind.FullUpdateForOnlineIndexBuild,
                    "Full update for online index build",
                    null,
                    PlanWarningSeverity.Information));
            }

            foreach (var element in warnings.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "SpillToTempDb":
                        results.Add(new PlanWarning(
                            PlanWarningKind.SpillToTempDb,
                            "Spill to tempdb",
                            Describe(
                                ("Spill level", Attribute(element, "SpillLevel")),
                                ("Threads", Attribute(element, "SpilledThreadCount"))),
                            PlanWarningSeverity.Critical));
                        break;

                    case "SortSpillDetails":
                        results.Add(new PlanWarning(
                            PlanWarningKind.SortSpill,
                            "Sort spilled to tempdb",
                            Describe(
                                ("Granted", Kb(Attribute(element, "GrantedMemoryKb"))),
                                ("Used", Kb(Attribute(element, "UsedMemoryKb"))),
                                ("Writes", Attribute(element, "WritesToTempDb")),
                                ("Reads", Attribute(element, "ReadsFromTempDb"))),
                            PlanWarningSeverity.Critical));
                        break;

                    case "HashSpillDetails":
                        results.Add(new PlanWarning(
                            PlanWarningKind.HashSpill,
                            "Hash spilled to tempdb",
                            Describe(
                                ("Granted", Kb(Attribute(element, "GrantedMemoryKb"))),
                                ("Used", Kb(Attribute(element, "UsedMemoryKb"))),
                                ("Writes", Attribute(element, "WritesToTempDb")),
                                ("Reads", Attribute(element, "ReadsFromTempDb"))),
                            PlanWarningSeverity.Critical));
                        break;

                    case "ExchangeSpillDetails":
                        results.Add(new PlanWarning(
                            PlanWarningKind.ExchangeSpill,
                            "Exchange spilled to tempdb",
                            Describe(("Writes", Attribute(element, "WritesToTempDb"))),
                            PlanWarningSeverity.Warning));
                        break;

                    case "ColumnsWithNoStatistics":
                        results.Add(new PlanWarning(
                            PlanWarningKind.ColumnsWithNoStatistics,
                            "Columns with no statistics",
                            PlanColumnReference.Describe(ParseColumnReferences(element), 8),
                            PlanWarningSeverity.Warning));
                        break;

                    case "ColumnsWithStaleStatistics":
                        results.Add(new PlanWarning(
                            PlanWarningKind.ColumnsWithStaleStatistics,
                            "Columns with stale statistics",
                            PlanColumnReference.Describe(ParseColumnReferences(element), 8),
                            PlanWarningSeverity.Warning));
                        break;

                    case "PlanAffectingConvert":
                        {
                            // ConvertIssue tells us what the implicit conversion cost.  "Seek Plan"
                            // means it stopped an index seek - the column, not a scalar, is the side
                            // being converted, so the predicate is no longer sargable - which is
                            // often the answer to "why is this slow".  "Cardinality Estimate"
                            // only skews the row estimate. 
                            var convertIssue = Attribute(element, "ConvertIssue");
                            var stopsSeek = string.Equals(
                                convertIssue?.Replace(" ", string.Empty),
                                "SeekPlan",
                                StringComparison.OrdinalIgnoreCase);

                            results.Add(new PlanWarning(
                                PlanWarningKind.PlanAffectingConvert,
                                stopsSeek
                                    ? "Implicit conversion might be preventing an index seek"
                                    : convertIssue ?? "Plan affecting conversion",
                                Attribute(element, "Expression"),
                                stopsSeek ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning));
                        }
                        break;

                    case "MemoryGrantWarning":
                        results.Add(new PlanWarning(
                            PlanWarningKind.MemoryGrantWarning,
                            Attribute(element, "GrantWarningKind") ?? "Memory grant warning",
                            Describe(
                                ("Requested", Kb(Attribute(element, "RequestedMemory"))),
                                ("Granted", Kb(Attribute(element, "GrantedMemory"))),
                                ("Used", Kb(Attribute(element, "MaxUsedMemory")))),
                            PlanWarningSeverity.Warning));
                        break;

                    case "Wait":
                        results.Add(new PlanWarning(
                            PlanWarningKind.Wait,
                            Attribute(element, "WaitType") ?? "Wait",
                            Describe(("Wait time", Ms(Attribute(element, "WaitTime")))),
                            PlanWarningSeverity.Information));
                        break;

                    default:
                        results.Add(new PlanWarning(
                            PlanWarningKind.Other,
                            SplitCamelCase(element.Name.LocalName),
                            DescribeAttributes(element),
                            PlanWarningSeverity.Information));
                        break;
                }
            }

            return results;
        }

        // ---------------------------------------------------------------- properties

        /// <summary>
        /// A statement level element by name.  Showplan puts the set options and hardware properties
        /// on the statement, beside the query plan, while some producers put them inside it; either
        /// is found.  Null when the query plan has no statement around it and the element is not in it.
        /// </summary>
        private static XElement? FindElement(XElement queryPlan, string name) =>
            queryPlan.Parent is null
                ? null
                : ChildElements(queryPlan.Parent, name).FirstOrDefault()
                  ?? ChildElements(queryPlan, name).FirstOrDefault();

        private static IReadOnlyList<PlanProperty> BuildStatementProperties(
            PlanStatement statement,
            XElement queryPlan)
        {
            var properties = new List<PlanProperty>();

            Add(properties, "Statement Type", statement.StatementType);
            Add(properties, "Optimisation Level", statement.OptimisationLevel);
            Add(properties, "Early Abort Reason", statement.OptimisationEarlyAbortReason);
            Add(properties, "Cardinality Estimation Model", statement.CardinalityEstimationModelVersion);
            Add(properties, "Estimated Subtree Cost", PlanFormat.Cost(statement.StatementSubTreeCost));

            if (statement.StatementEstRows is { } estRows) Add(properties, "Estimated Rows", PlanFormat.Rows(estRows));
            if (statement.DegreeOfParallelism is { } dop) Add(properties, "Degree of Parallelism", dop.ToString(CultureInfo.InvariantCulture));
            if (statement.NonParallelPlanReason is not null) Add(properties, "Non Parallel Plan Reason", SplitCamelCase(statement.NonParallelPlanReason));
            if (statement.UsedThreads is { } used) Add(properties, "Used Threads", used.ToString(CultureInfo.InvariantCulture));
            if (statement.ReservedThreads is { } reserved) Add(properties, "Reserved Threads", reserved.ToString(CultureInfo.InvariantCulture));
            if (statement.CompileTimeMs is { } compileTime) Add(properties, "Compile Time", PlanFormat.Duration(compileTime));
            if (statement.CompileCpuMs is { } compileCpu) Add(properties, "Compile CPU", PlanFormat.Duration(compileCpu));
            if (statement.CompileMemoryKb is { } compileMemory) Add(properties, "Compile Memory", PlanFormat.Kilobytes(compileMemory));
            if (statement.CachedPlanSizeKb is { } cached) Add(properties, "Cached Plan Size", PlanFormat.Kilobytes(cached));
            if (statement.RetrievedFromCache is { } fromCache) Add(properties, "Retrieved From Cache", PlanFormat.Boolean(fromCache));
            if (statement.ExclusiveProfileTimeActive is { } exclusive) Add(properties, "Exclusive Profile Time Active", PlanFormat.Boolean(exclusive));
            Add(properties, "Query Hash", statement.QueryHash);
            Add(properties, "Query Plan Hash", statement.QueryPlanHash);

            if (statement.QueryTimeStats is { } times)
            {
                var children = new List<PlanProperty>();
                if (times.ElapsedMs is { } elapsed) Add(children, "Elapsed Time", PlanFormat.Duration(elapsed));
                if (times.CpuMs is { } cpu) Add(children, "CPU Time", PlanFormat.Duration(cpu));
                if (times.UdfElapsedMs is { } udfElapsed) Add(children, "UDF Elapsed Time", PlanFormat.Duration(udfElapsed));
                if (times.UdfCpuMs is { } udfCpu) Add(children, "UDF CPU Time", PlanFormat.Duration(udfCpu));
                if (children.Count > 0) properties.Add(new PlanProperty("Query Time Stats", null, children));
            }

            if (statement.MemoryGrant is { } grant)
            {
                var children = new List<PlanProperty>();
                if (grant.RequestedMemoryKb is { } requested) Add(children, "Requested Memory", PlanFormat.Kilobytes(requested));
                if (grant.GrantedMemoryKb is { } granted) Add(children, "Granted Memory", PlanFormat.Kilobytes(granted));
                if (grant.MaxUsedMemoryKb is { } maxUsed) Add(children, "Max Used Memory", PlanFormat.Kilobytes(maxUsed));
                if (grant.GrantUsedFraction is { } usedFraction) Add(children, "Grant Used", PlanFormat.Percent(usedFraction));
                if (grant.RequiredMemoryKb is { } required) Add(children, "Required Memory", PlanFormat.Kilobytes(required));
                if (grant.DesiredMemoryKb is { } desired) Add(children, "Desired Memory", PlanFormat.Kilobytes(desired));
                if (grant.SerialRequiredMemoryKb is { } serialRequired) Add(children, "Serial Required Memory", PlanFormat.Kilobytes(serialRequired));
                if (grant.SerialDesiredMemoryKb is { } serialDesired) Add(children, "Serial Desired Memory", PlanFormat.Kilobytes(serialDesired));
                if (grant.MaxQueryMemoryKb is { } maxQuery) Add(children, "Max Query Memory", PlanFormat.Kilobytes(maxQuery));
                if (grant.GrantWaitTimeMs is { } wait) Add(children, "Grant Wait Time", PlanFormat.Duration(wait));
                Add(children, "Is Memory Grant Feedback Adjusted", grant.IsMemoryGrantFeedbackAdjusted);
                if (grant.LastRequestedMemoryKb is { } lastRequested) Add(children, "Last Requested Memory", PlanFormat.Kilobytes(lastRequested));
                if (children.Count > 0) properties.Add(new PlanProperty("Memory Grant", null, children));
            }

            // Where SSMS puts them, on the statement.  The compiled and runtime values side by side
            // are what shows a plan was built for a different value than the one it ran with.
            if (statement.Parameters.Count > 0)
            {
                var parameters = statement.Parameters
                    .Select(parameter =>
                    {
                        var children = new List<PlanProperty>();
                        Add(children, "Data Type", parameter.DataType);
                        Add(children, "Compiled Value", parameter.CompiledValue);
                        Add(children, "Runtime Value", parameter.RuntimeValue);
                        return new PlanProperty(parameter.Name, null, children);
                    })
                    .ToList();

                properties.Add(new PlanProperty(
                    "Parameter List",
                    statement.Parameters.Count.ToString(CultureInfo.InvariantCulture),
                    parameters));
            }

            if (statement.WaitStats.Count > 0)
            {
                var waits = statement.WaitStats
                    .Select(wait => new PlanProperty(
                        wait.WaitType,
                        PlanFormat.Duration(wait.WaitTimeMs) + "  (" +
                        wait.WaitCount.ToString("N0", CultureInfo.InvariantCulture) +
                        (wait.WaitCount == 1 ? " wait)" : " waits)")))
                    .ToList();

                properties.Add(new PlanProperty(
                    "Wait Stats",
                    PlanFormat.Duration(statement.WaitStats.Sum(w => w.WaitTimeMs)),
                    waits));
            }

            // Set options and trace flags are flat attribute bags; whichever ones the plan carries
            // are worth keeping, because a plan that behaves differently in one session than another
            // is very often explained by one of them.
            foreach (var name in new[] { "StatementSetOptions", "OptimizerHardwareDependentProperties" })
            {
                var element = FindElement(queryPlan, name);

                if (element is null) continue;

                var children = element.Attributes()
                    .Select(a => new PlanProperty(SplitCamelCase(a.Name.LocalName), FormatHardwareProperty(a)))
                    .ToList();

                if (children.Count == 0) continue;

                // The set options can be run in front of the query to compile it the way the
                // application did.
                var script = name == "StatementSetOptions" ? PlanScripts.SetOptions(statement) : string.Empty;
                properties.Add(new PlanProperty(SplitCamelCase(name), null, children, script: script.Length == 0 ? null : script));
            }

            var traceFlags = ChildElements(queryPlan, "TraceFlags")
                .SelectMany(t => ChildElements(t, "TraceFlag"))
                .Select(t => Attribute(t, "Value"))
                .Where(value => !string.IsNullOrEmpty(value))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (traceFlags.Count > 0)
            {
                properties.Add(new PlanProperty("Trace Flags", string.Join(", ", traceFlags)));
            }

            return properties;
        }

        private static IReadOnlyList<PlanProperty> BuildOperatorProperties(
            PlanOperator node,
            XElement relOp,
            XElement? body,
            PlanStatement statement)
        {
            var properties = new List<PlanProperty>
            {
                new("Physical Operation", node.PhysicalOp)
            };

            Add(properties, "Logical Operation", node.LogicalOp);
            Add(properties, "Node ID", node.NodeId.ToString(CultureInfo.InvariantCulture));

            // Estimates first, then actuals, then what the operator touches: the order a plan is
            // usually read in.
            Add(properties, "Estimated Operator Cost", PlanFormat.Cost(node.OperatorCost));
            Add(properties, "Estimated Subtree Cost", PlanFormat.Cost(node.EstimatedTotalSubtreeCost));
            Add(properties, "Estimated CPU Cost", PlanFormat.Cost(node.EstimateCPU));
            Add(properties, "Estimated I/O Cost", PlanFormat.Cost(node.EstimateIO));
            Add(properties, "Estimated Rows Per Execution", PlanFormat.Rows(node.EstimateRows));
            Add(properties, "Estimated Number of Executions", PlanFormat.Rows(node.EstimatedExecutions));

            if (Double(Attribute(relOp, "EstimatedRowsRead")) is { } estimatedRowsRead)
            {
                Add(properties, "Estimated Rows Read", PlanFormat.Rows(estimatedRowsRead));
            }

            if (node.EstimateRowsWithoutRowGoal is { } withoutRowGoal)
            {
                Add(properties, "Estimated Rows Without Row Goal", PlanFormat.Rows(withoutRowGoal));
            }

            if (node.TableCardinality is { } cardinality) Add(properties, "Table Cardinality", PlanFormat.Rows(cardinality));
            if (node.AvgRowSize is { } rowSize) Add(properties, "Estimated Row Size", rowSize.ToString("0", CultureInfo.InvariantCulture) + " B");
            if (node.EstimateRebinds is { } rebinds) Add(properties, "Estimated Rebinds", PlanFormat.Rows(rebinds));
            if (node.EstimateRewinds is { } rewinds) Add(properties, "Estimated Rewinds", PlanFormat.Rows(rewinds));
            Add(properties, "Estimated Execution Mode", node.EstimatedExecutionMode);
            Add(properties, "Parallel", PlanFormat.Boolean(node.IsParallel));
            if (node.IsOrdered is { } ordered) Add(properties, "Ordered", PlanFormat.Boolean(ordered));

            // The operator's share of the statement's grant, and on an actual plan what it was given
            // and used, together - the fractions say where the grant was meant to go, the figures
            // what happened to it.
            var memory = new List<PlanProperty>();
            if (node.MemoryFractionInput is { } input) Add(memory, "Input Fraction", PlanFormat.Percent(input));
            if (node.MemoryFractionOutput is { } output) Add(memory, "Output Fraction", PlanFormat.Percent(output));
            if (node.Runtime?.InputMemoryGrantKb is { } inputGrant) Add(memory, "Input Memory Grant", PlanFormat.Kilobytes(inputGrant));
            if (node.Runtime?.OutputMemoryGrantKb is { } outputGrant) Add(memory, "Output Memory Grant", PlanFormat.Kilobytes(outputGrant));
            if (node.Runtime?.UsedMemoryGrantKb is { } usedGrant) Add(memory, "Used Memory Grant", PlanFormat.Kilobytes(usedGrant));
            if (memory.Count > 0) properties.Add(new PlanProperty("Memory Grant", null, memory));

            if (node.Runtime is { } runtime)
            {
                var children = new List<PlanProperty>();
                Add(children, "Actual Rows", PlanFormat.Rows(runtime.ActualRows));
                if (runtime.ActualRowsRead is { } read) Add(children, "Actual Rows Read", PlanFormat.Rows(read));
                Add(children, "Number of Executions", PlanFormat.Rows(runtime.ActualExecutions));

                if (node.EstimateRowsAllExecutions is { } estimatedAll)
                {
                    Add(children, "Estimated Rows for All Executions", PlanFormat.Rows(estimatedAll));
                }

                if (node.RowEstimateRatio is { } ratio)
                {
                    Add(children, "Actual vs Estimated", PlanFormat.EstimateRatio(ratio));
                }

                // The figures as reported, which is what SSMS shows, then the operator's own where
                // that is different - on a row mode operator the reported figure includes its inputs.
                if (runtime.ActualElapsedMs is { } elapsed) Add(children, "Actual Elapsed Time", PlanFormat.Duration(elapsed));
                if (node.OwnElapsedMs is { } ownElapsed && ownElapsed != runtime.ActualElapsedMs)
                {
                    Add(children, "Own Elapsed Time", PlanFormat.Duration(ownElapsed));
                }

                if (runtime.ActualCpuMs is { } cpu) Add(children, "Actual CPU Time", PlanFormat.Duration(cpu));
                if (node.OwnCpuMs is { } ownCpu && ownCpu != runtime.ActualCpuMs)
                {
                    Add(children, "Own CPU Time", PlanFormat.Duration(ownCpu));
                }
                if (runtime.ActualLogicalReads is { } logical) Add(children, "Actual Logical Reads", PlanFormat.Rows(logical));
                if (runtime.ActualPhysicalReads is { } physical) Add(children, "Actual Physical Reads", PlanFormat.Rows(physical));
                if (runtime.ActualReadAheads is { } readAheads) Add(children, "Actual Read-Aheads", PlanFormat.Rows(readAheads));
                if (runtime.ActualScans is { } scans) Add(children, "Actual Scans", PlanFormat.Rows(scans));
                if (runtime.Batches is { } batches) Add(children, "Batches", PlanFormat.Rows(batches));
                Add(children, "Actual Execution Mode", runtime.ActualExecutionMode);
                if (runtime.IsInterleavedExecuted) Add(children, "Interleaved Execution", PlanFormat.Boolean(true));

                if (runtime.WorkerThreadCount > 0)
                {
                    Add(children, "Threads", runtime.WorkerThreadCount.ToString(CultureInfo.InvariantCulture));
                }

                if (runtime.ThreadSkew is { } skew)
                {
                    Add(children, "Thread Skew", skew.ToString("0.0", CultureInfo.InvariantCulture) + "x");
                }

                // Per thread rows, so an uneven parallel operator can be seen rather than inferred.
                if (runtime.Threads.Count > 1)
                {
                    var threadRows = runtime.Threads
                        .OrderBy(t => t.Thread)
                        .Select(t => new PlanProperty(
                            "Thread " + t.Thread.ToString(CultureInfo.InvariantCulture),
                            PlanFormat.Rows(t.ActualRows) + " rows"))
                        .ToList();

                    children.Add(new PlanProperty("Rows Per Thread", null, threadRows));
                }

                properties.Add(new PlanProperty("Actual Execution", null, children));
            }
            else if (node.ActualRows is { } inferred)
            {
                // A Compute Scalar SQL Server left unmeasured - see PlanOperator.ActualRows.
                Add(properties, "Actual Rows", PlanFormat.Rows(inferred) + " (from its input, not measured)");
            }

            if (node.Objects.Count > 0)
            {
                properties.Add(node.Objects.Count == 1
                    ? new PlanProperty("Object", node.Objects[0].ToString())
                    : new PlanProperty("Objects", null,
                        node.Objects.Select(o => new PlanProperty(o.ShortName, o.ToString())).ToList()));
            }

            AddExpression(properties, "Seek Predicates", node.SeekPredicate);
            AddExpression(properties, "Predicate", node.Predicate);
            AddExpression(properties, "Set Predicate", node.SetPredicate);

            // A startup filter tests its predicate once, before running its input at all, so a
            // branch under it with no executions was skipped rather than broken.
            if (body is not null && Bool(Attribute(body, "StartupExpression")) is { } startup)
            {
                Add(properties, "Startup Expression", PlanFormat.Boolean(startup));
            }

            if (body is not null)
            {
                AddExpression(properties, "Defined Values", DescribeDefinedValues(body));
                AddExpression(properties, "Order By", DescribeOrderBy(body));
                AddExpression(properties, "Group By", DescribeColumnList(body, "GroupBy"));
                AddExpression(properties, "Hash Keys Build", DescribeColumnList(body, "HashKeysBuild"));
                AddExpression(properties, "Hash Keys Probe", DescribeColumnList(body, "HashKeysProbe"));
                AddExpression(properties, "Partition Columns", DescribeColumnList(body, "PartitionColumns"));
                AddExpression(properties, "Probe Column", DescribeColumnList(body, "ProbeColumn"));

                // Whatever the body says that we have not already presented under a friendlier name.
                var remaining = body.Attributes()
                    .Where(a => !HandledBodyAttributes.Contains(a.Name.LocalName))
                    .Select(a => new PlanProperty(SplitCamelCase(a.Name.LocalName), a.Value))
                    .ToList();

                if (remaining.Count > 0)
                {
                    properties.Add(new PlanProperty(SplitCamelCase(body.Name.LocalName), null, remaining));
                }
            }

            if (node.OutputList.Count > 0)
            {
                // Each column with what it means beside it, where it is one of the plan's own names:
                // an output list reading Expr1033, Expr1034, Expr1035 is the commonest place a reader
                // meets a generated name, and on its own it says nothing at all.
                properties.Add(new PlanProperty(
                    PlanOperatorText.OutputList,
                    node.OutputList.Count.ToString(CultureInfo.InvariantCulture) + " columns",
                    node.OutputList
                        .Select(c => DefinitionOf(c, node, statement) is { } definition
                            ? new PlanProperty(c.ToString(), definition, isExpression: true)
                            : new PlanProperty(c.ToString(), null))
                        .ToList()));
            }

            if (node.Warnings.Count > 0)
            {
                properties.Add(new PlanProperty(
                    "Warnings",
                    node.Warnings.Count.ToString(CultureInfo.InvariantCulture),
                    node.Warnings.Select(w => new PlanProperty(w.Title, w.Detail)).ToList()));
            }

            // RelOp attributes we have not surfaced - rare ones, and ones added since this was
            // written.  Showing them beats silently dropping detail the reader came for.
            var unhandled = relOp.Attributes()
                .Where(a => !KnownRelOpAttributes.Contains(a.Name.LocalName))
                .Select(a => new PlanProperty(SplitCamelCase(a.Name.LocalName), ReadableNumber(a.Value)))
                .ToList();

            if (unhandled.Count > 0) properties.Add(new PlanProperty("Other", null, unhandled));

            return properties;
        }

        private static readonly HashSet<string> KnownRelOpAttributes = new(StringComparer.Ordinal)
        {
            "NodeId", "PhysicalOp", "LogicalOp", "EstimateRows", "EstimateRowsWithoutRowGoal", "EstimatedRowsRead", "TableCardinality",
            "EstimateIO", "EstimateCPU", "EstimateRebinds", "EstimateRewinds", "EstimatedExecutionMode",
            "EstimatedTotalSubtreeCost", "AvgRowSize", "Parallel", "Partitioned"
        };

        // ---------------------------------------------------------------- expression helpers

        /// <summary>
        /// The readable form of a predicate.  Showplan builds an expression tree but also writes the
        /// whole thing out as a string on each ScalarOperator, so the outermost one is the readable
        /// form and walking the tree is unnecessary.
        /// </summary>
        private static string? ScalarString(XElement? parent) =>
            parent is null
                ? null
                : ChildElements(parent, "ScalarOperator")
                    .Select(s => Attribute(s, "ScalarString"))
                    .FirstOrDefault(value => !string.IsNullOrEmpty(value));

        /// <summary>
        /// The names of the elements that actually hold a seek's column and range, whatever is
        /// wrapped around them.
        ///
        /// Showplan has nested these differently over the years - SeekPredicate holds them directly,
        /// SeekPredicateNew puts a SeekKeys in between, and SeekPredicatePart wraps several of
        /// those - so they are found by name at any depth rather than by walking a fixed path that
        /// is right for one version of the schema and silently yields nothing for the others.
        /// </summary>
        private static readonly HashSet<string> SeekRangeElements = new(StringComparer.Ordinal)
        {
            "Prefix", "StartRange", "EndRange", "IsNotNull"
        };

        /// <summary>
        /// The elements under an operator's body that hold its seek.  A seek or a lookup wraps them
        /// in SeekPredicates; a SimpleUpdate - the Clustered Index Delete or Update that a single
        /// table DML statement seeks with - holds its SeekPredicate or SeekPredicateNew directly.
        /// </summary>
        private static IEnumerable<XElement> SeekRanges(XElement body) =>
            body.Elements()
                .Where(e => e.Name.LocalName is "SeekPredicates" or "SeekPredicate" or "SeekPredicateNew")
                .SelectMany(p => p.Descendants())
                .Where(e => SeekRangeElements.Contains(e.Name.LocalName));

        /// <summary>
        /// The seek predicates, as the column-and-range pairs a reader thinks in.
        ///
        /// Worth the effort rather than dumping the XML: the difference between a seek predicate and
        /// a residual predicate is the difference between an index working and an index being read
        /// end to end, and the plan does not say which is which anywhere else.
        /// </summary>
        private static string? DescribeSeekPredicates(XElement body)
        {
            var parts = new List<string>();

            foreach (var range in SeekRanges(body))
            {
                var scanType = Attribute(range, "ScanType");

                var columns = ChildElements(range, "RangeColumns")
                    .SelectMany(c => ChildElements(c, "ColumnReference"))
                    .Select(c => Attribute(c, "Column"))
                    .Where(name => !string.IsNullOrEmpty(name))
                    .ToList();

                var expressions = ChildElements(range, "RangeExpressions")
                    .SelectMany(e => ChildElements(e, "ScalarOperator"))
                    .Select(s => Attribute(s, "ScalarString"))
                    .Where(value => !string.IsNullOrEmpty(value))
                    .ToList();

                if (columns.Count == 0 && expressions.Count == 0) continue;

                var op = OperatorFor(scanType);

                for (var i = 0; i < Math.Max(columns.Count, expressions.Count); i++)
                {
                    var column = i < columns.Count ? columns[i] : null;
                    var expression = i < expressions.Count ? expressions[i] : null;

                    parts.Add(column is null
                        ? expression!
                        : expression is null
                            ? column + " " + op
                            : column + " " + op + " " + expression);
                }
            }

            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        /// <summary>
        /// The assignments an insert, update or merge makes.  A SimpleUpdate has one SetPredicate; an
        /// Update can have several, and a MERGE has one per action, told apart by SetPredicateType -
        /// which is shown only where there is more than one, as it says nothing otherwise.
        /// </summary>
        private static string? DescribeSetPredicates(XElement body)
        {
            var predicates = ChildElements(body, "SetPredicate")
                .Select(p => (Type: Attribute(p, "SetPredicateType"), Text: ScalarString(p)))
                .Where(p => !string.IsNullOrEmpty(p.Text))
                .ToList();

            return predicates.Count switch
            {
                0 => null,
                1 => predicates[0].Text,
                _ => string.Join(Environment.NewLine, predicates.Select(p =>
                    string.IsNullOrEmpty(p.Type) ? p.Text : p.Type + ": " + p.Text))
            };
        }

        /// <summary>
        /// The partitions a partitioned operator reads - see <see cref="PlanPartitionAccess"/>: the
        /// seek on its partition id, which is a column showplan names PtnId1000 and the like with no
        /// table, and on an actual plan the partitions the run touched.
        /// </summary>
        private static PlanPartitionAccess ParsePartitions(XElement relOp, XElement? body)
        {
            var access = new PlanPartitionAccess();

            if (ChildElements(relOp, "RunTimePartitionSummary")
                    .SelectMany(s => ChildElements(s, "PartitionsAccessed"))
                    .FirstOrDefault() is { } accessed)
            {
                access.PartitionsAccessed = Int(Attribute(accessed, "PartitionCount"));
                access.AccessedRanges = ChildElements(accessed, "PartitionRange")
                    .Select(r => (Start: Int(Attribute(r, "Start")), End: Int(Attribute(r, "End"))))
                    .Where(r => r.Start is not null && r.End is not null)
                    .Select(r => new PlanPartitionRange(r.Start!.Value, r.End!.Value))
                    .ToList();
            }

            if (body is null) return access;

            int? start = null, end = null;

            foreach (var range in SeekRanges(body))
            {
                var columns = ChildElements(range, "RangeColumns").SelectMany(c => ChildElements(c, "ColumnReference")).ToList();
                var expressions = ChildElements(range, "RangeExpressions").SelectMany(e => ChildElements(e, "ScalarOperator")).ToList();

                for (var i = 0; i < columns.Count; i++)
                {
                    if (!IsPartitionId(columns[i])) continue;

                    access.HasPartitionSeek = true;

                    if (i >= expressions.Count || PartitionNumber(expressions[i]) is not { } number)
                    {
                        // RangePartitionNew(value, ...), or anything else that isn't a constant: the
                        // partition is worked out from a value when the query runs.
                        access.HasDynamicBound = true;
                        continue;
                    }

                    switch (range.Name.LocalName)
                    {
                        case "StartRange": start = number; break;
                        case "EndRange": end = number; break;
                        default: start = end = number; break;
                    }
                }
            }

            if (!access.HasDynamicBound && start is { } first && end is { } last)
            {
                access.ConstantRange = new PlanPartitionRange(first, last);
            }

            return access;
        }

        /// <summary>
        /// The partition id showplan seeks on to choose partitions: a column it makes up, PtnId
        /// followed by a number, belonging to no table.
        /// </summary>
        private static bool IsPartitionId(XElement column) =>
            Attribute(column, "Table") is null &&
            Attribute(column, "Column") is { } name &&
            name.StartsWith("PtnId", StringComparison.OrdinalIgnoreCase);

        /// <summary>A partition number written as a constant - (381) - or null for anything else.</summary>
        private static int? PartitionNumber(XElement scalarOperator) =>
            ChildElements(scalarOperator, "Const").FirstOrDefault() is { } constant
                ? Int(Attribute(constant, "ConstValue")?.Trim('(', ')'))
                : null;

        /// <summary>Showplan's scan types as the comparison a reader would write.</summary>
        private static string OperatorFor(string? scanType) => scanType switch
        {
            "EQ" => "=",
            "NE" => "<>",
            "GT" => ">",
            "GE" => ">=",
            "LT" => "<",
            "LE" => "<=",
            "PREFIX" => "=",
            _ => scanType ?? "="
        };

        /// <summary>
        /// What an output column means, where it is one of the plan's own names: this operator's own
        /// definition of it when it is the one that works it out, and otherwise the definition it was
        /// given further down - which for a name carried up through an aggregate is the expression
        /// rather than the ANY that carries it.  Null for a column of a table, which says what it is.
        /// </summary>
        private static string? DefinitionOf(PlanColumnReference column, PlanOperator node, PlanStatement statement)
        {
            if ((column.Column ?? column.ComputedColumn) is not { } name || !PlanExpressions.IsGeneratedName(name)) return null;

            var own = node.DefinedExpressions.FirstOrDefault(e =>
                e.IsGenerated && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

            return own?.Definition ?? statement.ExpressionNamed(name)?.Definition;
        }

        /// <summary>
        /// The values <paramref name="op"/> works out and names, as the things they are rather than
        /// as the text the properties panel shows.
        ///
        /// Only the ones with an expression behind them: a DefinedValue is also how showplan says an
        /// operator hands a column through untouched, and a column that is passed on unchanged is not
        /// something the plan computed.
        /// </summary>
        private static IEnumerable<PlanExpression> ParseDefinedExpressions(PlanOperator op, XElement? body)
        {
            if (body is null) yield break;

            foreach (var defined in ChildElements(body, "DefinedValues")
                         .SelectMany(d => ChildElements(d, "DefinedValue")))
            {
                // One column, or a ValueVector of several set by the one expression - the start, end
                // and flags a GetRangeWithMismatchedTypes works out for a seek.
                var columns = ChildElements(defined, "ColumnReference").Take(1)
                    .Concat(ChildElements(defined, "ValueVector").SelectMany(v => ChildElements(v, "ColumnReference")))
                    .ToList();
                if (columns.Count == 0) continue;
                if ((ScalarString(defined) ?? ConcatenationDefinition(body, defined)) is not { Length: > 0 } expression) continue;

                foreach (var column in columns)
                {
                    var name = Attribute(column, "Column") ?? Attribute(column, "ComputedColumn");
                    if (string.IsNullOrEmpty(name)) continue;

                    // The alias the query gave, or the table, for the defined values that are real
                    // columns - a computed column's definition, or the value an update writes.
                    var qualifier = PlanObjectReference.Unquote(Attribute(column, "Alias")) ??
                                    PlanObjectReference.Unquote(Attribute(column, "Table"));

                    yield return new PlanExpression(name!, qualifier, expression, op);
                }
            }
        }

        /// <summary>
        /// What a Concatenation's output column is: showplan gives it no expression, only the column
        /// followed by the column each input supplies it from, so it is written as what it is - the
        /// value from whichever input the row came from.
        ///
        /// Without this a range seek on a Merge Interval's output - CreatedByID &gt; [Expr1041] - has
        /// a name with no meaning, when the meaning is the two branches that were concatenated.  Null
        /// for anything else, where a DefinedValue with no expression is a column passed through.
        /// </summary>
        private static string? ConcatenationDefinition(XElement body, XElement defined)
        {
            if (body.Name.LocalName != "Concat") return null;

            var inputs = ChildElements(defined, "ColumnReference")
                .Skip(1)
                .Select(c => Attribute(c, "Column") ?? Attribute(c, "ComputedColumn"))
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => PlanExpressions.IsGeneratedName(name) ? "[" + name + "]" : name!)
                .ToList();

            return inputs.Count == 0 ? null : "Concatenation of " + string.Join(", ", inputs);
        }

        private static string? DescribeDefinedValues(XElement body)
        {
            var parts = new List<string>();

            foreach (var defined in ChildElements(body, "DefinedValues")
                         .SelectMany(d => ChildElements(d, "DefinedValue")))
            {
                var column = ChildElements(defined, "ColumnReference")
                    .Select(c => Attribute(c, "Column") ?? Attribute(c, "ComputedColumn"))
                    .FirstOrDefault(name => !string.IsNullOrEmpty(name));

                var expression = ScalarString(defined);

                if (column is null && expression is null) continue;
                parts.Add(column is null ? expression! : expression is null ? column : column + " = " + expression);
            }

            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        private static string? DescribeOrderBy(XElement body)
        {
            var parts = new List<string>();

            foreach (var column in ChildElements(body, "OrderBy")
                         .SelectMany(o => ChildElements(o, "OrderByColumn")))
            {
                var ascending = Bool(Attribute(column, "Ascending")) ?? true;
                var name = ChildElements(column, "ColumnReference")
                    .Select(c => Attribute(c, "Column"))
                    .FirstOrDefault(value => !string.IsNullOrEmpty(value));

                if (name is null) continue;
                parts.Add(name + (ascending ? " ASC" : " DESC"));
            }

            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        private static string? DescribeColumnList(XElement body, string elementName)
        {
            var columns = ChildElements(body, elementName)
                .SelectMany(e => ChildElements(e, "ColumnReference"))
                .Select(c => Attribute(c, "Column"))
                .Where(name => !string.IsNullOrEmpty(name))
                .ToList();

            return columns.Count == 0 ? null : string.Join(", ", columns);
        }

        // ---------------------------------------------------------------- primitives

        private static void Add(List<PlanProperty> properties, string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            properties.Add(new PlanProperty(name, value));
        }

        /// <summary>Like <see cref="Add"/>, for a value that is an expression - see <see cref="PlanProperty.IsExpression"/>.</summary>
        private static void AddExpression(List<PlanProperty> properties, string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            properties.Add(new PlanProperty(name, value, isExpression: true));
        }

        private static string? Describe(params (string Name, string? Value)[] parts)
        {
            var described = parts
                .Where(p => !string.IsNullOrEmpty(p.Value))
                .Select(p => p.Name + " " + p.Value)
                .ToList();

            return described.Count == 0 ? null : string.Join(", ", described);
        }

        private static string? DescribeAttributes(XElement element)
        {
            var parts = element.Attributes()
                .Select(a => SplitCamelCase(a.Name.LocalName) + " " + a.Value)
                .ToList();

            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        private static string? Kb(string? value) =>
            Long(value) is { } kilobytes ? PlanFormat.Kilobytes(kilobytes) : value;

        private static string? Ms(string? value) =>
            Long(value) is { } milliseconds ? PlanFormat.Duration(milliseconds) : value;

        /// <summary>
        /// The optimizer hardware memory attributes are in KB, so they get the same MB/GB formatting
        /// as the memory grant, and the 8 KB page count gets its size alongside.  Anything else is
        /// shown as the plan has it.
        /// </summary>
        private static string FormatHardwareProperty(XAttribute attribute)
        {
            if (!long.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return attribute.Value;

            return attribute.Name.LocalName switch
            {
                "EstimatedAvailableMemoryGrant" or "MaxCompileMemory" => PlanFormat.Kilobytes(value),
                "EstimatedPagesCached" => value.ToString("N0", CultureInfo.InvariantCulture) + " (" + PlanFormat.Kilobytes(value * 8) + ")",
                _ => attribute.Value
            };
        }

        /// <summary>
        /// Puts spaces into showplan's PascalCase names so they read as labels.  Runs of capitals -
        /// CPU, IO, UDF - are kept together rather than being split into single letters.
        /// </summary>
        private static string SplitCamelCase(string value)
        {
            if (value.Length < 2) return value;

            var text = new System.Text.StringBuilder(value.Length + 8);

            for (var i = 0; i < value.Length; i++)
            {
                var current = value[i];

                if (i > 0 && char.IsUpper(current))
                {
                    var previous = value[i - 1];
                    var startsNewWord = !char.IsUpper(previous) ||
                                        (i + 1 < value.Length && char.IsLower(value[i + 1]));

                    if (startsNewWord && previous != ' ') text.Append(' ');
                }

                text.Append(current);
            }

            return text.ToString();
        }

        private static bool IsNamed(XElement element, string localName) =>
            string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal);

        /// <summary>
        /// Child elements by local name, ignoring the namespace.  Showplan always declares its own,
        /// but plans reassembled by other tools sometimes arrive without it.
        /// </summary>
        private static IEnumerable<XElement> ChildElements(XElement parent, string localName) =>
            parent.Elements().Where(e => IsNamed(e, localName));

        private static string? Attribute(XElement element, string name) =>
            element.Attributes().FirstOrDefault(a =>
                string.Equals(a.Name.LocalName, name, StringComparison.Ordinal))?.Value;

        private static int? Int(string? value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : null;

        private static long? Long(string? value)
        {
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }

            // A few counters are written with a decimal point even though they are whole numbers.
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var asDouble)
                ? (long)asDouble
                : null;
        }

        private static double? Double(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
                ? result
                : null;

        /// <summary>
        /// A raw attribute shown as the plan gave it, except a large figure in scientific notation
        /// (3.36478e+07), which reads better grouped (33,647,800).  Any fraction is kept
        /// (1.25e+00 is 1.25), and small and non numeric values are left alone - there is no
        /// telling what unit an unrecognised attribute is in.
        /// </summary>
        private static string ReadableNumber(string value) =>
            value.Contains('e', StringComparison.OrdinalIgnoreCase)
            && Double(value) is { } number && Math.Abs(number) >= 1
                ? number.ToString("#,##0.######", CultureInfo.InvariantCulture)
                : value;

        private static bool? Bool(string? value) => value switch
        {
            null => null,
            "1" => true,
            "0" => false,
            _ => bool.TryParse(value, out var result) ? result : null
        };

        /// <summary>
        /// A plan read from a file or a nvarchar column often starts with a byte order mark, which
        /// XDocument.Parse rejects as content before the declaration.
        /// </summary>
        private static string StripLeadingByteOrderMark(string xml) =>
            xml.Length > 0 && xml[0] == '﻿' ? xml[1..] : xml;
    }
}
