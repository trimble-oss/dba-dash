using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.QueryPlan.Indexes
{
    /// <summary>
    /// A table's columns and indexes, read from its script, for weighing the plan's missing index suggestions against the
    /// indexes the table already has - see <see cref="TableIndexAdvisor"/>.  Only what that needs: names, types, keys,
    /// included columns and filters, not the full definition.
    /// </summary>
    public sealed class TableDefinitionModel
    {
        public TableDefinitionModel(string schema, string name, IReadOnlyList<TableColumn> columns, IReadOnlyList<TableIndex> indexes)
        {
            Schema = schema;
            Name = name;
            Columns = columns;
            Indexes = indexes;
        }

        public string Schema { get; }

        public string Name { get; }

        public IReadOnlyList<TableColumn> Columns { get; }

        public IReadOnlyList<TableIndex> Indexes { get; }

        /// <summary>The clustered rowstore index, or null for a heap or a clustered columnstore.</summary>
        public TableIndex? Clustered => Indexes.FirstOrDefault(i => i.IsClustered && i.Kind == TableIndexKind.Rowstore);

        /// <summary>True when the table has no clustered index of any kind - rows are found by RID.</summary>
        public bool IsHeap => !Indexes.Any(i => i.IsClustered);

        /// <summary>The column of that name, or null.  Exactly, as the plan and the script both name a column as its catalog does.</summary>
        public TableColumn? Column(string name) => Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
    }

    /// <summary>A column of a <see cref="TableDefinitionModel"/>, with what's needed to say how wide it is.</summary>
    public sealed class TableColumn
    {
        public required string Name { get; init; }

        /// <summary>The type, lower case and without brackets: int, nvarchar, sysname.  Empty for a computed column that isn't persisted.</summary>
        public required string TypeName { get; init; }

        /// <summary>The declared length of a char, binary or vector type - -1 for (MAX), null when not given.</summary>
        public int? Length { get; init; }

        /// <summary>The precision of a decimal or numeric, or the mantissa bits of a float.</summary>
        public int? Precision { get; init; }

        /// <summary>The fractional seconds precision of a time, datetime2 or datetimeoffset.</summary>
        public int? Scale { get; init; }

        public bool IsNullable { get; init; } = true;

        public bool IsComputed { get; init; }

        /// <summary>The type as it would be declared: nvarchar(50), decimal(18, 2), varbinary(max).</summary>
        public string DisplayType
        {
            get
            {
                if (string.IsNullOrEmpty(TypeName)) return IsComputed ? "computed" : "unknown type";
                if (Length is { } length) return TypeName + "(" + (length < 0 ? "max" : length.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ")";
                if (Precision is { } precision && TypeName is "decimal" or "numeric")
                {
                    return TypeName + "(" + precision.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                           (Scale is { } s ? ", " + s.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty) + ")";
                }

                return TypeName;
            }
        }

        /// <summary>How much room it takes in a row - see <see cref="ColumnWidth"/>.</summary>
        public ColumnWidth Width => ColumnWidth.Of(this);

        public override string ToString() => Name + " " + DisplayType;
    }

    /// <summary>What sort of index a <see cref="TableIndex"/> is, as far as missing index suggestions go.</summary>
    public enum TableIndexKind
    {
        /// <summary>An ordinary b-tree index - the only kind a missing index suggestion is ever for.</summary>
        Rowstore,

        Columnstore,

        /// <summary>XML, spatial, hash and the like: never a match for a suggestion.</summary>
        Other
    }

    /// <summary>A key column of a <see cref="TableIndex"/>.</summary>
    public readonly record struct IndexKeyColumn(string Name, bool Descending = false)
    {
        public override string ToString() => Descending ? Name + " DESC" : Name;
    }

    /// <summary>One of a table's indexes - including those behind its primary key and unique constraints.</summary>
    public sealed class TableIndex
    {
        public required string Name { get; init; }

        public TableIndexKind Kind { get; init; } = TableIndexKind.Rowstore;

        public bool IsClustered { get; init; }

        public bool IsUnique { get; init; }

        public bool IsPrimaryKey { get; init; }

        /// <summary>True for a primary key or unique constraint: its index is the constraint's, and is changed through it.</summary>
        public bool IsConstraint { get; init; }

        public bool IsDisabled { get; set; }

        public IReadOnlyList<IndexKeyColumn> Keys { get; init; } = [];

        public IReadOnlyList<string> Included { get; init; } = [];

        /// <summary>The WHERE clause of a filtered index, without the WHERE - null when it isn't filtered.</summary>
        public string? Filter { get; init; }

        public bool IsFiltered => !string.IsNullOrWhiteSpace(Filter);

        /// <summary>
        /// The index's WITH options as the script has them, one an entry - "DATA_COMPRESSION = PAGE" - so an index rebuilt
        /// with DROP_EXISTING keeps them: an option left out goes back to its default, compression included.
        /// </summary>
        public IReadOnlyList<string> Options { get; init; } = [];

        /// <summary>Where it is stored - "[PRIMARY]", "[PS_Date]([OrderDate])" - or null when the script doesn't say.</summary>
        public string? Storage { get; init; }

        /// <summary>The key column names, in order.</summary>
        public IEnumerable<string> KeyNames => Keys.Select(k => k.Name);

        /// <summary>A suggestion can only ever be met by an enabled rowstore index.</summary>
        internal bool CanServeSeeks => Kind == TableIndexKind.Rowstore;

        /// <summary>"IX_Name (A, B) INCLUDE (C)" - how it is described in advice.</summary>
        public string Describe()
        {
            var text = Name + " (" + string.Join(", ", Keys) + ")";
            if (Included.Count > 0) text += " INCLUDE (" + string.Join(", ", Included) + ")";
            return text;
        }

        public override string ToString() => Describe();
    }

    /// <summary>
    /// How much room a column takes in an index row: the most it can take, and whether that's a fixed amount, up to an
    /// amount, or out of row altogether.  Variable-length columns are assumed half full for size estimates - a guess, and
    /// said to be one.
    /// </summary>
    public readonly record struct ColumnWidth(int? MaxBytes, bool IsVariable, bool IsLob)
    {
        /// <summary>The bytes it's assumed to take in a row on average: half the most a variable-length one can take.</summary>
        public double? EstimatedBytes => IsLob ? null : MaxBytes is { } max ? IsVariable ? Math.Max(1, max / 2.0) + 2 : max : null;

        /// <summary>Wide enough to be worth naming when it's included: a few hundred bytes a row is a lot to copy.</summary>
        public bool IsWide => IsLob || MaxBytes is >= WideBytes;

        public const int WideBytes = 200;

        internal static ColumnWidth Fixed(int bytes) => new(bytes, false, false);

        internal static ColumnWidth Variable(int bytes) => new(bytes, true, false);

        internal static readonly ColumnWidth Lob = new(null, true, true);

        internal static readonly ColumnWidth Unknown = new(null, false, false);

        public static ColumnWidth Of(TableColumn column)
        {
            var length = column.Length;
            switch (column.TypeName)
            {
                case "bit":
                case "tinyint": return Fixed(1);
                case "smallint": return Fixed(2);
                case "int":
                case "real":
                case "smallmoney":
                case "smalldatetime": return Fixed(4);
                case "bigint":
                case "money":
                case "datetime":
                case "rowversion":
                case "timestamp": return Fixed(8);
                case "date": return Fixed(3);
                case "uniqueidentifier": return Fixed(16);
                case "float": return Fixed(column.Precision is <= 24 ? 4 : 8);
                case "decimal":
                case "numeric":
                    return Fixed((column.Precision ?? 18) switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 });
                case "time": return Fixed(TimeBytes(column.Scale));
                case "datetime2": return Fixed(TimeBytes(column.Scale) + 3);
                case "datetimeoffset": return Fixed(TimeBytes(column.Scale) + 5);
                case "char": return Fixed(length ?? 1);
                case "binary": return Fixed(length ?? 1);
                case "nchar": return Fixed(2 * (length ?? 1));
                case "varchar":
                case "varbinary": return length < 0 ? Lob : Variable(length ?? 1);
                case "nvarchar": return length < 0 ? Lob : Variable(2 * (length ?? 1));
                case "sysname": return Variable(256);
                case "sql_variant": return Variable(8016);
                case "hierarchyid": return Variable(892);
                case "vector": return Fixed(4 * (length ?? 1) + 8);
                case "xml":
                case "json":
                case "text":
                case "ntext":
                case "image":
                case "geography":
                case "geometry": return Lob;
                default: return Unknown;
            }

            static int TimeBytes(int? scale) => (scale ?? 7) switch { <= 2 => 3, <= 4 => 4, _ => 5 };
        }
    }
}
