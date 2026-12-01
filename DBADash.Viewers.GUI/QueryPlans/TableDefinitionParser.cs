using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// Reads a table's columns and indexes from its script - as the Tables tab shows it, from a schema snapshot or SMO -
    /// for <see cref="TableIndexAdvisor"/>.  Parsed rather than matched with patterns: SMO scripts a primary key inside
    /// the CREATE TABLE, other indexes after it, a disabled one as an ALTER INDEX ... DISABLE, and a filter or a
    /// partition scheme can hold anything.
    /// </summary>
    public static class TableDefinitionParser
    {
        /// <summary>
        /// The table <paramref name="ddl"/> creates, with the indexes it creates on it - or null when it doesn't create a
        /// table (a view, a function, nothing at all).  What parses is used: a statement a newer SQL Server added and the
        /// parser doesn't know costs that statement, not the rest.
        /// </summary>
        public static TableDefinitionModel Parse(string ddl)
        {
            if (string.IsNullOrWhiteSpace(ddl)) return null;

            TSqlFragment fragment;
            try
            {
                fragment = new TSql170Parser(true).Parse(new StringReader(ddl), out _);
            }
            catch (Exception)
            {
                return null;
            }

            if (fragment is not TSqlScript script) return null;

            var statements = script.Batches.SelectMany(b => b.Statements).ToList();
            var create = statements.OfType<CreateTableStatement>().FirstOrDefault();
            if (create?.Definition == null) return null;

            var schema = create.SchemaObjectName.SchemaIdentifier?.Value ?? string.Empty;
            var name = create.SchemaObjectName.BaseIdentifier.Value;
            var columns = new List<TableColumn>();
            var indexes = new List<TableIndex>();

            foreach (var column in create.Definition.ColumnDefinitions)
            {
                columns.Add(Column(column));
                foreach (var constraint in column.Constraints.OfType<UniqueConstraintDefinition>())
                {
                    indexes.Add(Constraint(constraint, [column.ColumnIdentifier.Value]));
                }

                if (column.Index != null) indexes.Add(Inline(column.Index, [column.ColumnIdentifier.Value]));
            }

            foreach (var constraint in create.Definition.TableConstraints.OfType<UniqueConstraintDefinition>()) indexes.Add(Constraint(constraint));
            foreach (var index in create.Definition.Indexes) indexes.Add(Inline(index));

            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case CreateIndexStatement index when IsOn(index.OnName, name):
                        indexes.Add(new TableIndex
                        {
                            Name = index.Name.Value,
                            IsUnique = index.Unique,
                            IsClustered = index.Clustered == true,
                            Keys = Keys(index.Columns),
                            Included = Names(index.IncludeColumns),
                            Filter = index.FilterPredicate == null ? null : Text(index.FilterPredicate),
                            Options = Options(index.IndexOptions),
                            Storage = Storage(index.OnFileGroupOrPartitionScheme)
                        });
                        break;
                    case CreateColumnStoreIndexStatement columnstore when IsOn(columnstore.OnName, name):
                        indexes.Add(new TableIndex
                        {
                            Name = columnstore.Name.Value,
                            Kind = TableIndexKind.Columnstore,
                            IsClustered = columnstore.Clustered == true
                        });
                        break;
                    case AlterTableAddTableElementStatement alter when IsOn(alter.SchemaObjectName, name) && alter.Definition != null:
                        foreach (var constraint in alter.Definition.TableConstraints.OfType<UniqueConstraintDefinition>()) indexes.Add(Constraint(constraint));
                        break;
                }
            }

            // Disabled after it was created, so marked once they're all in.
            foreach (var alter in statements.OfType<AlterIndexStatement>().Where(a => a.AlterIndexType == AlterIndexType.Disable && IsOn(a.OnName, name)))
            {
                foreach (var index in indexes.Where(i => alter.All || string.Equals(i.Name, alter.Name?.Value, StringComparison.Ordinal)))
                {
                    index.IsDisabled = true;
                }
            }

            return new TableDefinitionModel(schema, name, columns, indexes);
        }

        /// <summary>
        /// <see cref="Parse"/>, logging rather than throwing: a definition the parser can't read costs the comparison with
        /// the table's indexes, not the rest of the advice.
        /// </summary>
        public static TableDefinitionModel TryParse(string ddl, string table)
        {
            try
            {
                return Parse(ddl);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Unable to read the indexes of {Table} from its definition", table);
                return null;
            }
        }

        /// <summary>
        /// The advice on <paramref name="statements"/>' missing index suggestions with <paramref name="table"/> weighed
        /// against <paramref name="ddl"/> - and any other table against what <paramref name="otherDefinitions"/> has for it -
        /// numbered as the plan viewer numbers them everywhere else (see <see cref="PlanIndexAdvice"/>).
        /// </summary>
        public static PlanIndexAdvice Advise(IReadOnlyCollection<PlanStatement> statements, PlanTable table, string ddl,
            Func<PlanTable, TableDefinitionModel> otherDefinitions = null)
        {
            if (statements == null || table == null) return PlanIndexAdvice.None;

            var definition = TryParse(ddl, table.QualifiedName);
            return PlanIndexAdvice.For(statements, t => t.Key == table.Key ? definition : otherDefinitions?.Invoke(t));
        }

        /// <summary>True when the statement is about the table - the script is for one, but a name says so for certain.</summary>
        private static bool IsOn(SchemaObjectName target, string table) =>
            target?.BaseIdentifier != null && string.Equals(target.BaseIdentifier.Value, table, StringComparison.Ordinal);

        private static TableColumn Column(ColumnDefinition column)
        {
            var nullable = column.Constraints.OfType<NullableConstraintDefinition>().FirstOrDefault()?.Nullable ?? true;
            var isPrimaryKey = column.Constraints.OfType<UniqueConstraintDefinition>().Any(c => c.IsPrimaryKey);
            var computed = column.ComputedColumnExpression != null;

            // A computed column has no declared type: it takes its expression's, which isn't known here.
            if (column.DataType is not ParameterizedDataTypeReference type)
            {
                return new TableColumn
                {
                    Name = column.ColumnIdentifier.Value,
                    TypeName = column.DataType is XmlDataTypeReference ? "xml" : string.Empty,
                    IsNullable = nullable && !isPrimaryKey,
                    IsComputed = computed
                };
            }

            // [int] is a name to the parser, int a keyword: either way, the name it was given.
            var typeName = (type.Name?.SchemaIdentifier == null ? type.Name?.BaseIdentifier?.Value : null) ??
                           (type is SqlDataTypeReference sql ? sql.SqlDataTypeOption.ToString() : string.Empty);
            typeName = typeName.ToLowerInvariant();
            var parameters = type.Parameters;

            int? length = null, precision = null, scale = null;
            switch (typeName)
            {
                case "char":
                case "varchar":
                case "nchar":
                case "nvarchar":
                case "binary":
                case "varbinary":
                case "vector":
                    length = Number(parameters, 0);
                    break;
                case "decimal":
                case "numeric":
                    precision = Number(parameters, 0);
                    scale = Number(parameters, 1);
                    break;
                case "float":
                    precision = Number(parameters, 0);
                    break;
                case "time":
                case "datetime2":
                case "datetimeoffset":
                    scale = Number(parameters, 0);
                    break;
            }

            return new TableColumn
            {
                Name = column.ColumnIdentifier.Value,
                TypeName = typeName,
                Length = length,
                Precision = precision,
                Scale = scale,
                IsNullable = nullable && !isPrimaryKey,
                IsComputed = computed
            };
        }

        /// <summary>A type's parameter as a number - -1 for MAX, null when it isn't there.</summary>
        private static int? Number(IList<Literal> parameters, int position)
        {
            if (parameters == null || parameters.Count <= position) return null;
            var literal = parameters[position];
            if (literal is MaxLiteral || literal.LiteralType == LiteralType.Max) return -1;
            return int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
        }

        /// <summary>A primary key or unique constraint's index.  A primary key is clustered unless it says otherwise.</summary>
        private static TableIndex Constraint(UniqueConstraintDefinition constraint, IReadOnlyList<string> columnLevel = null)
        {
            var kind = constraint.IndexType?.IndexTypeKind?.ToString();
            var clustered = constraint.Clustered ?? (kind != null ? kind.StartsWith("Clustered", StringComparison.Ordinal) : constraint.IsPrimaryKey);
            return new TableIndex
            {
                Name = constraint.ConstraintIdentifier?.Value ?? (constraint.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE"),
                Kind = KindOf(kind),
                IsClustered = clustered,
                IsUnique = true,
                IsPrimaryKey = constraint.IsPrimaryKey,
                IsConstraint = true,
                Keys = constraint.Columns.Count > 0 ? Keys(constraint.Columns) : (columnLevel ?? []).Select(c => new IndexKeyColumn(c)).ToList(),
                Options = Options(constraint.IndexOptions),
                Storage = Storage(constraint.OnFileGroupOrPartitionScheme)
            };
        }

        /// <summary>An index declared inside the CREATE TABLE - SMO only writes these for memory-optimized tables.</summary>
        private static TableIndex Inline(IndexDefinition index, IReadOnlyList<string> columnLevel = null)
        {
            var kind = index.IndexType?.IndexTypeKind?.ToString();
            return new TableIndex
            {
                Name = index.Name?.Value ?? string.Empty,
                Kind = KindOf(kind),
                IsClustered = kind != null && kind.StartsWith("Clustered", StringComparison.Ordinal),
                IsUnique = index.Unique,
                Keys = index.Columns.Count > 0 ? Keys(index.Columns) : (columnLevel ?? []).Select(c => new IndexKeyColumn(c)).ToList(),
                Included = Names(index.IncludeColumns),
                Filter = index.FilterPredicate == null ? null : Text(index.FilterPredicate),
                Options = Options(index.IndexOptions),
                Storage = Storage(index.OnFileGroupOrPartitionScheme)
            };
        }

        /// <summary>Clustered and NonClustered are b-trees; a hash index and a columnstore aren't.</summary>
        private static TableIndexKind KindOf(string indexTypeKind) =>
            indexTypeKind switch
            {
                null => TableIndexKind.Rowstore,
                _ when indexTypeKind.Contains("ColumnStore", StringComparison.OrdinalIgnoreCase) => TableIndexKind.Columnstore,
                "Clustered" or "NonClustered" => TableIndexKind.Rowstore,
                _ => TableIndexKind.Other
            };

        private static List<IndexKeyColumn> Keys(IList<ColumnWithSortOrder> columns) =>
            columns.Select(c => new IndexKeyColumn(LastName(c.Column), c.SortOrder == Microsoft.SqlServer.TransactSql.ScriptDom.SortOrder.Descending)).ToList();

        private static List<string> Names(IList<ColumnReferenceExpression> columns) =>
            columns == null ? [] : columns.Select(LastName).ToList();

        private static string LastName(ColumnReferenceExpression column) =>
            column.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value ?? string.Empty;

        private static List<string> Options(IList<IndexOption> options) =>
            options == null ? [] : options.Select(o => Text(o)).ToList();

        private static string Storage(FileGroupOrPartitionScheme storage) => storage == null ? null : Text(storage);

        /// <summary>A fragment as the script has it.</summary>
        private static string Text(TSqlFragment fragment)
        {
            var text = new StringBuilder();
            for (var i = fragment.FirstTokenIndex; i <= fragment.LastTokenIndex; i++) text.Append(fragment.ScriptTokenStream[i].Text);
            return text.ToString().Trim();
        }
    }
}
