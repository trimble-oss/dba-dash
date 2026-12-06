using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace DBADash.QueryStats
{
    /// <summary>
    /// What a query stats plan says about itself that the statistics can't: the indexes the optimizer wanted, and the
    /// things in a plan that commonly explain its cost - an implicit conversion that stopped a seek, a scalar UDF, a
    /// key lookup, an optimizer timeout.  Read in the collector, which already has each plan's XML in hand when it
    /// fetches it, and sent with the plan - see dbo.QueryStatsPlans_Upd.
    ///
    /// <para>One forward-only pass over the XML rather than the plan viewer's parser (DBADash.QueryPlan), which builds
    /// the whole plan in memory: the service does this unattended for every instance it monitors, and some plans run
    /// to megabytes.  Measured on the plan viewer's test plans and plans of 1.4 and 5.7 MB, the pass costs about 0.1 ms
    /// for a typical plan and 1 ms per MB - a tenth to a twentieth of the full parse, and around a hundredth of the
    /// same reading done with XQuery in the repository.</para>
    ///
    /// <para>Only what is reliable in a cached plan, which is compiled and never run: nothing that needs an actual
    /// plan's figures, and nothing the statistics already measure - spills, grants and parallelism.</para>
    /// </summary>
    public sealed class PlanAnalysis
    {
        /// <summary>
        /// Stored with each plan's analysis.  Raise it when what is read changes, and the repository replaces the plan
        /// and its reading the next time the collector sends the plan - which it does once a day for a plan shape that
        /// is still running.
        /// <para>2: the same reading as 1.  Raised so the repository replaces every plan read at 1 with the one its
        /// reading came from: a plan stored before plans were read kept its first plan and took a later compile's
        /// reading, whose estimates - a missing index's impact among them - can differ.</para>
        /// <para>3: the indexes the plan reads, and the hints naming them - see <see cref="Indexes"/>.</para>
        /// </summary>
        public const byte CurrentVersion = 3;

        /// <summary>The most indexes read from one plan.  A plan of a few hundred operators reads perhaps a few dozen;
        /// this only bounds what one pathological plan sends.</summary>
        public const int MaxIndexes = 200;

        public List<MissingIndexSuggestion> MissingIndexes { get; } = new();

        /// <summary>
        /// The indexes the plan seeks, scans or looks up rows in - each once, however many operators read it - and
        /// whether the query names it in a hint.  Not the indexes it only writes to: an insert, update or delete
        /// maintains every index on its table, which the usage statistics already count.  None on temp tables or
        /// table variables, and no heaps, which have no index to name.
        /// </summary>
        public List<PlanIndexUse> Indexes { get; } = new();

        /// <summary>An implicit conversion that stopped an index seek: a column converted to match a value of
        /// another type, so its index can't be sought on.  ConvertIssue="Seek Plan".</summary>
        public bool HasImplicitConvertSeek { get; private set; }

        /// <summary>A lookup into the clustered index or heap for columns a nonclustered index doesn't cover.</summary>
        public bool HasKeyLookup { get; private set; }

        /// <summary>A scalar user-defined function the optimizer did not inline, run once per row.</summary>
        public bool HasScalarUdf { get; private set; }

        /// <summary>A multi-statement table-valued function, which the optimizer can't see into.</summary>
        public bool HasMultiStatementTvf { get; private set; }

        /// <summary>A table variable, which has no statistics.</summary>
        public bool HasTableVariable { get; private set; }

        /// <summary>A join with no predicate: every row of one side against every row of the other.</summary>
        public bool HasNoJoinPredicate { get; private set; }

        /// <summary>Columns the optimizer wanted statistics on and found none.</summary>
        public bool HasColumnsWithNoStatistics { get; private set; }

        /// <summary>The plan says it was forced: UsePlan on the plan, which the USE PLAN hint sets.  A plan guide that
        /// only adds hints doesn't set it - see <see cref="PlanGuideName"/>, which is read separately.</summary>
        public bool IsForcedPlan { get; private set; }

        /// <summary>Why the optimizer stopped searching early: TimeOut or MemoryLimitExceeded.  Not GoodEnoughPlanFound,
        /// which is the optimizer working as intended.</summary>
        public string EarlyAbortReason { get; private set; }

        /// <summary>Why the plan can't run in parallel, as showplan gives it - MaxDOPSetToOne, TSQLUserDefinedFunctionsNotParallelizable.</summary>
        public string NonParallelPlanReason { get; private set; }

        public string PlanGuideName { get; private set; }

        public long? CompileCpuMs { get; private set; }

        public long? CompileTimeMs { get; private set; }

        public long? CompileMemoryKB { get; private set; }

        /// <summary>The optimizer's estimated cost - the figure compared with the cost threshold for parallelism.  The
        /// highest of the plan's statements, as a conditional has one per branch.</summary>
        public double? EstimatedCost { get; private set; }

        public int? CardinalityEstimationModelVersion { get; private set; }

        public double? MaxMissingIndexImpact => MissingIndexes.Count == 0 ? null : MissingIndexes.Max(i => i.Impact);

        private static readonly XmlReaderSettings ReaderSettings = new()
        {
            IgnoreWhitespace = true,
            IgnoreComments = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        /// <summary>
        /// Read a showplan document.  Null when it is empty or isn't well formed XML - the plan is still worth keeping,
        /// it just has nothing to say here.
        /// </summary>
        public static PlanAnalysis Analyse(string planXml)
        {
            if (string.IsNullOrWhiteSpace(planXml)) return null;
            try
            {
                return Read(planXml);
            }
            catch (XmlException)
            {
                return null;
            }
        }

        private static PlanAnalysis Read(string planXml)
        {
            var result = new PlanAnalysis();
            var sawStatement = false;

            // Where in the document the reader is, for the elements whose meaning depends on what they are inside
            MissingIndexSuggestion.Builder index = null;
            double groupImpact = 0;
            string columnUsage = null;
            var tvfDepth = -1;

            // The index operator being read: its RelOp's physical operator comes first, then the IndexScan element,
            // then the Object it reads, one level inside it
            string physicalOp = null;
            var indexScanDepth = -1;
            var lookup = false;
            var forcedIndex = false;
            var forceSeek = false;
            var forceScan = false;
            var indexes = new Dictionary<(string, string, string, string), PlanIndexUse>();

            using var reader = XmlReader.Create(new StringReader(planXml), ReaderSettings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    switch (reader.LocalName)
                    {
                        case "MissingIndex":
                            if (index != null && index.Build() is { } suggestion) result.MissingIndexes.Add(suggestion);
                            index = null;
                            break;
                        case "ColumnGroup":
                            columnUsage = null;
                            break;
                        case "TableValuedFunction":
                            tvfDepth = -1;
                            break;
                        case "IndexScan":
                            indexScanDepth = -1;
                            break;
                    }
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;

                switch (reader.LocalName)
                {
                    case "StmtSimple":
                    case "StmtCond":
                    case "StmtCursor":
                    case "StmtReceive":
                    case "StmtUseDb":
                        sawStatement = true;
                        ReadStatement(reader, result);
                        break;
                    case "QueryPlan":
                        ReadQueryPlan(reader, result);
                        break;
                    case "MissingIndexGroup":
                        groupImpact = Double(reader.GetAttribute("Impact")) ?? 0;
                        break;
                    case "MissingIndex":
                        index = new MissingIndexSuggestion.Builder(groupImpact, reader.GetAttribute("Database"),
                            reader.GetAttribute("Schema"), reader.GetAttribute("Table"));
                        if (reader.IsEmptyElement)
                        {
                            index = null; // no columns, so nothing to suggest
                        }
                        break;
                    case "ColumnGroup":
                        columnUsage = index == null ? null : reader.GetAttribute("Usage");
                        break;
                    case "Column":
                        // Only the columns of a missing index: elsewhere showplan names columns with ColumnReference
                        if (index != null && columnUsage != null)
                        {
                            index.Add(columnUsage, Int(reader.GetAttribute("ColumnId")) ?? int.MaxValue, reader.GetAttribute("Name"));
                        }
                        break;
                    case "PlanAffectingConvert":
                        if (string.Equals(reader.GetAttribute("ConvertIssue")?.Replace(" ", string.Empty), "SeekPlan", StringComparison.OrdinalIgnoreCase))
                        {
                            result.HasImplicitConvertSeek = true;
                        }
                        break;
                    case "Warnings":
                        if (Bool(reader.GetAttribute("NoJoinPredicate"))) result.HasNoJoinPredicate = true;
                        break;
                    case "ColumnsWithNoStatistics":
                        result.HasColumnsWithNoStatistics = true;
                        break;
                    case "RelOp":
                        physicalOp = reader.GetAttribute("PhysicalOp");
                        break;
                    case "IndexScan":
                        lookup = Bool(reader.GetAttribute("Lookup"));
                        if (lookup) result.HasKeyLookup = true;
                        forcedIndex = Bool(reader.GetAttribute("ForcedIndex"));
                        forceSeek = Bool(reader.GetAttribute("ForceSeek"));
                        forceScan = Bool(reader.GetAttribute("ForceScan"));
                        indexScanDepth = reader.IsEmptyElement ? -1 : reader.Depth;
                        break;
                    case "UserDefinedFunction":
                        result.HasScalarUdf = true;
                        break;
                    case "TableValuedFunction":
                        if (!reader.IsEmptyElement) tvfDepth = reader.Depth;
                        break;
                    case "Object":
                        var table = reader.GetAttribute("Table");
                        if (table != null && table.StartsWith("[@", StringComparison.Ordinal)) result.HasTableVariable = true;
                        // A function's own object: one in a database is a multi-statement TVF.  The built in ones -
                        // STRING_SPLIT, OPENJSON - name no database.  The same test the plan viewer makes.
                        if (tvfDepth >= 0 && reader.Depth == tvfDepth + 1 && !string.IsNullOrEmpty(reader.GetAttribute("Database")))
                        {
                            result.HasMultiStatementTvf = true;
                        }
                        if (indexScanDepth >= 0 && reader.Depth == indexScanDepth + 1)
                        {
                            AddIndex(reader, indexes, physicalOp, lookup, forcedIndex, forceSeek, forceScan);
                        }
                        break;
                }
            }

            result.Indexes.AddRange(indexes.Values);
            return sawStatement ? result : null;
        }

        /// <summary>
        /// An index an IndexScan operator reads - a seek, a scan or a lookup.  A lookup carries the hints of the seek
        /// it serves: a query that forces a nonclustered index shows ForcedIndex on the lookup into the clustered index
        /// too, though the hint doesn't name it, so a lookup takes none of them.
        /// </summary>
        private static void AddIndex(XmlReader reader, Dictionary<(string, string, string, string), PlanIndexUse> indexes,
            string physicalOp, bool lookup, bool forcedIndex, bool forceSeek, bool forceScan)
        {
            var database = MissingIndexSuggestion.Unquote(reader.GetAttribute("Database"));
            var schema = MissingIndexSuggestion.Unquote(reader.GetAttribute("Schema"));
            var table = MissingIndexSuggestion.Unquote(reader.GetAttribute("Table"));
            var index = MissingIndexSuggestion.Unquote(reader.GetAttribute("Index"));
            if (string.IsNullOrEmpty(database) || string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(table) ||
                string.IsNullOrEmpty(index) || table[0] is '#' or '@')
            {
                return;
            }

            var key = (database, schema, table, index);
            if (!indexes.TryGetValue(key, out var use))
            {
                if (indexes.Count >= MaxIndexes) return;
                use = new PlanIndexUse { Database = database, Schema = schema, Table = table, Index = index };
                indexes.Add(key, use);
            }

            if (lookup)
            {
                use.Lookup = true;
                return;
            }
            if (physicalOp?.Contains("Seek", StringComparison.OrdinalIgnoreCase) == true) use.Seek = true;
            else use.Scan = true;
            if (forcedIndex) use.ForcedIndex = true;
            if (forceSeek) use.ForceSeek = true;
            if (forceScan) use.ForceScan = true;
        }

        private static void ReadStatement(XmlReader reader, PlanAnalysis result)
        {
            var abort = reader.GetAttribute("StatementOptmEarlyAbortReason");
            if (abort is "TimeOut" or "MemoryLimitExceeded") result.EarlyAbortReason ??= abort;

            // The most expensive statement rather than the sum: a conditional's branches are statements of their own,
            // and only one of them runs
            if (Double(reader.GetAttribute("StatementSubTreeCost")) is { } cost)
            {
                result.EstimatedCost = Math.Max(result.EstimatedCost ?? 0, cost);
            }
            if (Int(reader.GetAttribute("CardinalityEstimationModelVersion")) is { } ce)
            {
                result.CardinalityEstimationModelVersion = Math.Max(result.CardinalityEstimationModelVersion ?? 0, ce);
            }
            result.PlanGuideName ??= NullIfEmpty(reader.GetAttribute("PlanGuideName"));
        }

        private static void ReadQueryPlan(XmlReader reader, PlanAnalysis result)
        {
            result.NonParallelPlanReason ??= NullIfEmpty(reader.GetAttribute("NonParallelPlanReason"));
            result.CompileCpuMs = Add(result.CompileCpuMs, Long(reader.GetAttribute("CompileCPU")));
            result.CompileTimeMs = Add(result.CompileTimeMs, Long(reader.GetAttribute("CompileTime")));
            result.CompileMemoryKB = Add(result.CompileMemoryKB, Long(reader.GetAttribute("CompileMemory")));
            if (Bool(reader.GetAttribute("UsePlan"))) result.IsForcedPlan = true;
        }

        /// <summary>
        /// The form it travels to the repository in.  One small document rather than a column per attribute, so the
        /// table type the collection is sent with takes one column for all of it, and the missing indexes - any
        /// number per plan - travel with the plan they belong to.
        /// </summary>
        public string ToXml()
        {
            var sb = new StringBuilder();
            using (var writer = XmlWriter.Create(sb, new XmlWriterSettings { OmitXmlDeclaration = true }))
            {
                writer.WriteStartElement("PlanAnalysis");
                writer.WriteAttributeString("Version", CurrentVersion.ToString(CultureInfo.InvariantCulture));
                WriteBit(writer, "ImplicitConvertSeek", HasImplicitConvertSeek);
                WriteBit(writer, "KeyLookup", HasKeyLookup);
                WriteBit(writer, "ScalarUDF", HasScalarUdf);
                WriteBit(writer, "MultiStatementTVF", HasMultiStatementTvf);
                WriteBit(writer, "TableVariable", HasTableVariable);
                WriteBit(writer, "NoJoinPredicate", HasNoJoinPredicate);
                WriteBit(writer, "ColumnsWithNoStatistics", HasColumnsWithNoStatistics);
                WriteBit(writer, "ForcedPlan", IsForcedPlan);
                WriteOptional(writer, "EarlyAbortReason", EarlyAbortReason);
                WriteOptional(writer, "NonParallelPlanReason", NonParallelPlanReason);
                WriteOptional(writer, "PlanGuideName", PlanGuideName);
                WriteOptional(writer, "CompileCPU", CompileCpuMs?.ToString(CultureInfo.InvariantCulture));
                WriteOptional(writer, "CompileTime", CompileTimeMs?.ToString(CultureInfo.InvariantCulture));
                WriteOptional(writer, "CompileMemory", CompileMemoryKB?.ToString(CultureInfo.InvariantCulture));
                WriteOptional(writer, "EstimatedCost", EstimatedCost?.ToString("R", CultureInfo.InvariantCulture));
                WriteOptional(writer, "CEVersion", CardinalityEstimationModelVersion?.ToString(CultureInfo.InvariantCulture));
                foreach (var index in MissingIndexes)
                {
                    writer.WriteStartElement("MissingIndex");
                    writer.WriteAttributeString("Impact", index.Impact.ToString("R", CultureInfo.InvariantCulture));
                    WriteOptional(writer, "Database", index.Database);
                    WriteOptional(writer, "Schema", index.Schema);
                    writer.WriteAttributeString("Table", index.Table);
                    WriteOptional(writer, "Equality", index.EqualityColumns);
                    WriteOptional(writer, "Inequality", index.InequalityColumns);
                    WriteOptional(writer, "Include", index.IncludedColumns);
                    writer.WriteEndElement();
                }
                foreach (var index in Indexes)
                {
                    writer.WriteStartElement("Index");
                    writer.WriteAttributeString("Database", index.Database);
                    writer.WriteAttributeString("Schema", index.Schema);
                    writer.WriteAttributeString("Table", index.Table);
                    writer.WriteAttributeString("Name", index.Index);
                    // Only those that are set: most are not, and the repository reads one that is absent as 0
                    if (index.Seek) WriteBit(writer, "Seek", true);
                    if (index.Scan) WriteBit(writer, "Scan", true);
                    if (index.Lookup) WriteBit(writer, "Lookup", true);
                    if (index.ForcedIndex) WriteBit(writer, "ForcedIndex", true);
                    if (index.ForceSeek) WriteBit(writer, "ForceSeek", true);
                    if (index.ForceScan) WriteBit(writer, "ForceScan", true);
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            return sb.ToString();
        }

        private static void WriteBit(XmlWriter writer, string name, bool value) =>
            writer.WriteAttributeString(name, value ? "1" : "0");

        private static void WriteOptional(XmlWriter writer, string name, string value)
        {
            if (value != null) writer.WriteAttributeString(name, value);
        }

        private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        private static bool Bool(string value) => value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

        private static int? Int(string value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

        private static long? Long(string value) =>
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

        private static double? Double(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

        private static long? Add(long? total, long? value) => value == null ? total : (total ?? 0) + value;
    }

    /// <summary>
    /// An index a plan reads, named as the plan names it - unquoted - and how: by a seek, a scan or a lookup, and
    /// whether the query forces it.  An index named in an INDEX hint is one the query can't run without: dropping it
    /// makes the query fail rather than choose another plan.  FORCESEEK can too, where no other index can be sought.
    /// </summary>
    public sealed class PlanIndexUse
    {
        public string Database { get; init; }
        public string Schema { get; init; }
        public string Table { get; init; }
        public string Index { get; init; }
        public bool Seek { get; internal set; }
        public bool Scan { get; internal set; }
        public bool Lookup { get; internal set; }

        /// <summary>An INDEX hint names it - or a FORCESEEK hint with an index, which names it too.</summary>
        public bool ForcedIndex { get; internal set; }

        public bool ForceSeek { get; internal set; }
        public bool ForceScan { get; internal set; }
    }

    /// <summary>
    /// One index the optimizer wanted for a plan, in the form sys.dm_db_missing_index_details gives one: the database,
    /// schema and table unquoted, and each column list as "[a], [b]" in column id order.  The same suggestion from
    /// two plans, or later from the DMVs, then reads the same - see dbo.MissingIndexes.
    /// </summary>
    public sealed class MissingIndexSuggestion
    {
        public double Impact { get; private init; }
        public string Database { get; private init; }
        public string Schema { get; private init; }
        public string Table { get; private init; }
        public string EqualityColumns { get; private init; }
        public string InequalityColumns { get; private init; }
        public string IncludedColumns { get; private init; }

        internal sealed class Builder(double impact, string database, string schema, string table)
        {
            private readonly List<(int Id, string Name)> equality = new();
            private readonly List<(int Id, string Name)> inequality = new();
            private readonly List<(int Id, string Name)> include = new();

            public void Add(string usage, int columnId, string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                var list = usage?.ToUpperInvariant() switch
                {
                    "EQUALITY" => equality,
                    "INEQUALITY" => inequality,
                    "INCLUDE" => include,
                    _ => null
                };
                list?.Add((columnId, Quote(name)));
            }

            /// <summary>
            /// Null for an index on a temp table or table variable: it lasts only as long as the batch that made it,
            /// and has no name that another query could share.
            /// </summary>
            public MissingIndexSuggestion Build()
            {
                var tableName = Unquote(table);
                if (string.IsNullOrEmpty(tableName) || tableName[0] is '#' or '@') return null;
                if (equality.Count == 0 && inequality.Count == 0) return null;
                return new MissingIndexSuggestion
                {
                    Impact = impact,
                    Database = Unquote(database),
                    Schema = Unquote(schema),
                    Table = tableName,
                    EqualityColumns = Join(equality),
                    InequalityColumns = Join(inequality),
                    IncludedColumns = Join(include)
                };
            }

            private static string Join(List<(int Id, string Name)> columns) =>
                columns.Count == 0
                    ? null
                    : string.Join(", ", columns.OrderBy(c => c.Id).ThenBy(c => c.Name, StringComparer.Ordinal).Select(c => c.Name).Distinct());
        }

        /// <summary>Showplan's [name], with any ]] in it as ].  A name that isn't bracketed is returned as it is.</summary>
        internal static string Unquote(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return name.Length >= 2 && name[0] == '[' && name[^1] == ']'
                ? name[1..^1].Replace("]]", "]")
                : name;
        }

        /// <summary>Bracketed as the DMVs give a column, whether or not showplan bracketed it.</summary>
        private static string Quote(string name) => "[" + Unquote(name).Replace("]", "]]") + "]";
    }
}
