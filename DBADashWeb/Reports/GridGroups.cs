using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using DBADashWeb.Viewers;
using System.Data;
using System.Globalization;
using System.Text;

namespace DBADashWeb.Reports;

public enum GridTotal
{
    Sum,
    Average,
    Lowest,
    Highest,

    /// <summary>How many different values there are</summary>
    Different,

    /// <summary>The sum as a percentage of the sum for all the groups</summary>
    Share
}

/// <summary>What to group the rows of a grid by, and what to add up for each group</summary>
/// <param name="Keys">The names of the columns to group by</param>
/// <param name="Totals">What to work out, by the name of the column it is of</param>
/// <param name="RowShare">Show the percentage of the rows that are in each group</param>
public sealed record GridGrouping(IReadOnlyList<string> Keys, IReadOnlyList<(string Column, GridTotal Total)> Totals, bool RowShare = false)
{
    public static string Text(GridTotal total) => total switch
    {
        GridTotal.Sum => "sum",
        GridTotal.Average => "average",
        GridTotal.Lowest => "min",
        GridTotal.Highest => "max",
        GridTotal.Different => "different",
        GridTotal.Share => "% of total",
        _ => throw new ArgumentOutOfRangeException(nameof(total))
    };

    /// <summary>Can it be worked out for the column?</summary>
    public static bool IsFor(ReportColumn column, GridTotal total) => total switch
    {
        GridTotal.Different => true,
        GridTotal.Lowest or GridTotal.Highest => column.Column.DataType != typeof(bool) && typeof(IComparable).IsAssignableFrom(column.Column.DataType),
        _ => column.IsNumeric
    };
}

/// <summary>
/// The rows of a grid in groups, as a result that can be shown in a grid itself.  Rows are together if they look the same in the columns they are grouped
/// by, so that the rows of a group are the ones a filter for what it shows would find.
/// </summary>
/// <param name="Keys">The columns of the rows that they are grouped by</param>
public sealed record GridGroups(RunResult Result, ReportResultLayout Layout, IReadOnlyList<ReportColumn> Keys)
{
    private const string Count = "Count";
    private const string RowShare = "RowShare";
    private const string PercentFormat = "P1";

    /// <summary>A little less than the largest decimal</summary>
    private const double MaxExact = 7e28;

    private static string NameOf(ReportColumn key) => $"Key:{key.Column.ColumnName}";

    /// <returns>Null if it isn't grouped, or the columns have gone</returns>
    public static GridGroups? Create(RunResult from, string? filter, GridState state)
    {
        if (state.Grouping is not { } grouping) return null;
        var columns = from.Result.Columns.Concat(from.Result.HiddenColumns).Where(c => ColumnFilter.CanFilter(from, c)).ToList();
        ReportColumn? Find(string name) => columns.Find(c => c.Column.ColumnName == name);
        var keys = grouping.Keys.Select(Find).OfType<ReportColumn>().ToList();
        if (keys.Count == 0) return null;
        var totals = grouping.Totals.Select(t => (Column: Find(t.Column)!, t.Total)).Where(t => t.Column != null && !keys.Contains(t.Column) && GridGrouping.IsFor(t.Column, t.Total)).ToList();

        var rows = from.Matching(filter, state with { Within = [] }).ToList();
        var groups = rows.GroupBy(r => Key(keys.Select(k => from.Text(k, r)))).Select(g => g.ToList()).OrderByDescending(g => g.Count).ToList();

        var table = new DataTable();
        var layout = new ReportResultLayout();
        var values = new List<Func<List<DataRow>, object>>();
        void Add(string name, string header, Type type, ReportColumnLayout columnLayout, Func<List<DataRow>, object> value)
        {
            table.Columns.Add(name, type);
            columnLayout.Alias = header;
            layout.Columns[name] = columnLayout;
            values.Add(value);
        }

        foreach (var key in keys)
        {
            // The value itself sorts and filters as it should, but only if it is the same for the whole group and nothing else decides how it looks
            bool IsTyped(List<DataRow> group) => key.Format(group[0][key.Column]) == from.Text(key, group[0]) && group.TrueForAll(r => Equals(r[key.Column], group[0][key.Column]));
            if (groups.TrueForAll(IsTyped))
            {
                Add(NameOf(key), key.Header, key.Column.DataType, LayoutOf(key, key.Layout.FormatString), g => g[0][key.Column]);
            }
            else
            {
                Add(NameOf(key), key.Header, typeof(string), new ReportColumnLayout(), g => from.Text(key, g[0]));
            }
        }
        Add(Count, "Count", typeof(int), new ReportColumnLayout { FormatString = "N0" }, g => g.Count);
        if (grouping.RowShare) Add(RowShare, "% of rows", typeof(double), new ReportColumnLayout { FormatString = PercentFormat }, g => (double)g.Count / rows.Count);
        foreach (var (column, total) in totals)
        {
            var (type, format, value) = Total(from, column, total, rows);
            Add($"{total}:{column.Column.ColumnName}", $"{column.Header} {GridGrouping.Text(total)}", type, LayoutOf(column, format), value);
        }
        foreach (var group in groups) table.Rows.Add([.. values.Select(v => v(group))]);

        var links = keys.Select(NameOf).Append(Count).ToDictionary(n => n, _ => (LinkColumnInfo)ViewerLink.Instance);
        var descriptions = keys.ToDictionary(NameOf, _ => "Click a value to see all the rows with it");
        descriptions[Count] = "Click to see the rows of the group";
        return new GridGroups(new RunResult(from.Index, new ReportResult(table, layout, from.Result.Name), [.. table.Rows.Cast<DataRow>()], links, descriptions, new HashSet<string>()), layout, keys);
    }

    /// <summary>The filters for the rows behind what was clicked: the whole group for its count, or otherwise the one value</summary>
    public IReadOnlyList<ColumnFilter> Within(string clicked, DataRow group) =>
        Keys.Where(k => clicked == Count || clicked == NameOf(k))
            .Select(k => ColumnFilter.Only(k.Column.ColumnName, [Result.Text(Result.Result.Columns.Single(c => c.Column.ColumnName == NameOf(k)), group)])).ToList();

    private static ReportColumnLayout LayoutOf(ReportColumn column, string? format) => new()
    {
        FormatString = format,
        NullValue = column.Layout.NullValue,
        BooleanTrueValue = column.Layout.BooleanTrueValue,
        BooleanFalseValue = column.Layout.BooleanFalseValue
    };

    /// <summary>With the length of each, as any character can be in them</summary>
    private static string Key(IEnumerable<string> texts)
    {
        var key = new StringBuilder();
        foreach (var text in texts) key.Append(text.Length).Append(':').Append(text);
        return key.ToString();
    }

    private static (Type Type, string? Format, Func<List<DataRow>, object> Value) Total(RunResult from, ReportColumn column, GridTotal total, List<DataRow> all)
    {
        var format = column.Layout.FormatString;
        switch (total)
        {
            case GridTotal.Different:
                return (typeof(int), "N0", g => g.Select(r => from.Text(column, r)).Distinct(StringComparer.Ordinal).Count());
            case GridTotal.Lowest:
                return (column.Column.DataType, format, g => Values(column, g).Min(GridValues.Comparer) ?? DBNull.Value);
            case GridTotal.Highest:
                return (column.Column.DataType, format, g => Values(column, g).Max(GridValues.Comparer) ?? DBNull.Value);
        }

        // A decimal is exact, but can't hold everything that a float can, or what very large decimals can add up to
        var isFloat = column.Column.DataType == typeof(double) || column.Column.DataType == typeof(float)
            || Values(column, all).Sum(v => Math.Abs(Convert.ToDouble(v, CultureInfo.InvariantCulture))) > MaxExact;
        var type = isFloat ? typeof(double) : typeof(decimal);
        object? Sum(List<DataRow> rows)
        {
            var values = Values(column, rows).ToList();
            if (values.Count == 0) return null;
            return isFloat ? values.Sum(v => Convert.ToDouble(v, CultureInfo.InvariantCulture)) : values.Sum(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture));
        }

        switch (total)
        {
            case GridTotal.Sum:
                return (type, string.IsNullOrEmpty(format) ? "#,##0.######" : format, g => Sum(g) ?? DBNull.Value);
            case GridTotal.Average:
                // The average of whole numbers isn't one
                var isWhole = !isFloat && column.Column.DataType != typeof(decimal);
                return (type, isWhole || string.IsNullOrEmpty(format) ? "#,##0.##" : format, g => Sum(g) switch
                {
                    double sum => sum / Values(column, g).Count(),
                    decimal sum => sum / Values(column, g).Count(),
                    _ => DBNull.Value
                });
            case GridTotal.Share:
                var whole = Convert.ToDouble(Sum(all) ?? 0, CultureInfo.InvariantCulture);
                return (typeof(double), PercentFormat, g => Sum(g) is { } sum && whole != 0 ? Convert.ToDouble(sum, CultureInfo.InvariantCulture) / whole : DBNull.Value);
            default:
                throw new ArgumentOutOfRangeException(nameof(total));
        }
    }

    private static IEnumerable<object> Values(ReportColumn column, IEnumerable<DataRow> rows) => rows.Select(r => r[column.Column]).Where(v => v is not DBNull);
}

/// <summary>Compares the values of a column, which can be of different types in a sql_variant</summary>
internal sealed class GridValues : IComparer<object>
{
    public static readonly GridValues Comparer = new();

    public int Compare(object? x, object? y)
    {
        if (x is null or DBNull) return y is null or DBNull ? 0 : -1;
        if (y is null or DBNull) return 1;
        if (x is string a && y is string b) return string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);
        return x.GetType() == y.GetType() && x is IComparable comparable ? comparable.CompareTo(y) : string.Compare(x.ToString(), y.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
