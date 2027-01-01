using DBADash.Reports;
using DBADashSharedGUI;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Reports;

public enum FilterOperator
{
    /// <summary>One of some values, as they are shown</summary>
    Is,
    IsNot,
    Contains,
    DoesNotContain,
    StartsWith,
    Equal,
    NotEqual,
    AtLeast,
    MoreThan,
    AtMost,
    LessThan
}

/// <summary>
/// Which rows to show by what is in one column.  Values that are picked are matched as they are shown, so that a number that is rounded or a status
/// in words is what it looks like.  Numbers and dates that are typed are compared to what is behind it.
/// </summary>
public sealed class ColumnFilter
{
    private const int MaxListed = 3;
    private const int MaxLength = 40;

    /// <summary>By the name of the column in the result</summary>
    public string Column { get; }
    public FilterOperator Operator { get; }

    /// <summary>What was picked, for <see cref="FilterOperator.Is"/> and <see cref="FilterOperator.IsNot"/></summary>
    public IReadOnlySet<string> Picked { get; } = new HashSet<string>();

    /// <summary>What to compare to: a string, number or DateTime.  A number that is typed is a decimal, and one from a cell is as it is there</summary>
    public object? Value { get; }

    private ColumnFilter(string column, FilterOperator op, IReadOnlySet<string> picked) => (Column, Operator, Picked) = (column, op, picked);

    private ColumnFilter(string column, FilterOperator op, object value) => (Column, Operator, Value) = (column, op, value);

    public bool IsPicked => Operator is FilterOperator.Is or FilterOperator.IsNot;

    public static ColumnFilter Only(string column, IEnumerable<string> values) => new(column, FilterOperator.Is, values.ToHashSet(StringComparer.Ordinal));

    public static ColumnFilter Except(string column, IEnumerable<string> values) => new(column, FilterOperator.IsNot, values.ToHashSet(StringComparer.Ordinal));

    /// <summary>A filter from what was typed</summary>
    /// <returns>Null if it isn't a value for the column</returns>
    public static ColumnFilter? Parse(ReportColumn column, FilterOperator op, string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed) || !Operators(column).Contains(op)) return null;
        var name = column.Column.ColumnName;
        if (column.IsNumeric)
        {
            return decimal.TryParse(typed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? new ColumnFilter(name, op, IsPercent(column) ? number / 100 : number) : null;
        }
        if (IsDate(column)) return DateTime.TryParse(typed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? new ColumnFilter(name, op, date) : null;
        return new ColumnFilter(name, op, typed.Trim());
    }

    /// <summary>A filter for the values from, or up to, the one in a cell.  Null if they have no order to compare them by</summary>
    public static ColumnFilter? FromCell(ReportColumn column, FilterOperator op, object value) => value switch
    {
        DateTime date => new ColumnFilter(column.Column.ColumnName, op, date),
        DateTimeOffset date => new ColumnFilter(column.Column.ColumnName, op, date.DateTime),
        // Not as a decimal, because that rounds them and could leave out the cell's own row
        double number when column.IsNumeric => double.IsFinite(number) ? new ColumnFilter(column.Column.ColumnName, op, number) : null,
        float number when column.IsNumeric => float.IsFinite(number) ? new ColumnFilter(column.Column.ColumnName, op, number) : null,
        _ when column.IsNumeric && ToDecimal(value) is { } number => new ColumnFilter(column.Column.ColumnName, op, number),
        _ => null
    };

    /// <summary>What a value that is typed can be compared with</summary>
    public static IReadOnlyList<FilterOperator> Operators(ReportColumn column)
    {
        if (column.IsNumeric) return [FilterOperator.AtLeast, FilterOperator.MoreThan, FilterOperator.AtMost, FilterOperator.LessThan, FilterOperator.Equal, FilterOperator.NotEqual];
        // Not the same as one, as there can be a fraction of a second that isn't shown
        if (IsDate(column)) return [FilterOperator.AtLeast, FilterOperator.MoreThan, FilterOperator.AtMost, FilterOperator.LessThan];
        return column.Column.DataType == typeof(bool) ? [] : [FilterOperator.Contains, FilterOperator.DoesNotContain, FilterOperator.StartsWith];
    }

    public static string Text(FilterOperator op, bool isDate) => op switch
    {
        FilterOperator.Is => "is",
        FilterOperator.IsNot => "is not",
        FilterOperator.Contains => "contains",
        FilterOperator.DoesNotContain => "does not contain",
        FilterOperator.StartsWith => "starts with",
        FilterOperator.Equal => "=",
        FilterOperator.NotEqual => "≠",
        FilterOperator.AtLeast => isDate ? "from" : "≥",
        FilterOperator.MoreThan => isDate ? "after" : ">",
        FilterOperator.AtMost => isDate ? "up to" : "≤",
        FilterOperator.LessThan => isDate ? "before" : "<",
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };

    public static bool IsDate(ReportColumn column) => column.Column.DataType == typeof(DateTime) || column.Column.DataType == typeof(DateTimeOffset);

    /// <summary>Is 0.5 shown as 50%?  Then that is how it is typed</summary>
    public static bool IsPercent(ReportColumn column) => column.IsNumeric && column.Format(0.5m) is var half && half.StartsWith("50", StringComparison.Ordinal) && half.EndsWith('%');

    /// <summary>Can there be a filter on the column?  Not where there is nothing in it but a link, or something that isn't shown</summary>
    public static bool CanFilter(RunResult result, ReportColumn column) => !result.Actions.Contains(column.Column.ColumnName) && column.Column.DataType != typeof(byte[]);

    /// <param name="text">What the cell shows</param>
    public bool Matches(object value, string text) => Operator switch
    {
        FilterOperator.Is => Picked.Contains(text),
        FilterOperator.IsNot => !Picked.Contains(text),
        FilterOperator.Contains => text.Contains((string)Value!, StringComparison.OrdinalIgnoreCase),
        FilterOperator.DoesNotContain => !text.Contains((string)Value!, StringComparison.OrdinalIgnoreCase),
        FilterOperator.StartsWith => text.StartsWith((string)Value!, StringComparison.OrdinalIgnoreCase),
        FilterOperator.Equal => Compare(value) == 0,
        FilterOperator.NotEqual => Compare(value) != 0, // With the rows that have nothing in the column
        FilterOperator.AtLeast => Compare(value) >= 0,
        FilterOperator.MoreThan => Compare(value) > 0,
        FilterOperator.AtMost => Compare(value) <= 0,
        FilterOperator.LessThan => Compare(value) < 0,
        _ => throw new InvalidOperationException()
    };

    /// <returns>Null if there is nothing to compare</returns>
    private int? Compare(object value) => (value, Value) switch
    {
        (DateTime date, DateTime to) => date.CompareTo(to),
        (DateTimeOffset date, DateTime to) => date.DateTime.CompareTo(to),
        // As they are, because changing one to a decimal rounds it
        (float number, decimal to) => float.IsNaN(number) ? null : number.CompareTo((float)to),
        (double number, decimal to) => double.IsNaN(number) ? null : number.CompareTo((double)to),
        (float number, float to) => float.IsNaN(number) ? null : number.CompareTo(to),
        (double number, double to) => double.IsNaN(number) ? null : number.CompareTo(to),
        (_, decimal to) => ToDecimal(value)?.CompareTo(to),
        _ => null
    };

    private static decimal? ToDecimal(object value)
    {
        if (value is null or DBNull || !value.GetType().IsNumericType()) return null;
        try
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return null; // A float can be larger than a decimal, infinite or not a number
        }
    }

    /// <summary>The filter in words</summary>
    public string Describe(ReportColumn column)
    {
        var isDate = IsDate(column);
        if (!IsPicked)
        {
            var value = Value switch
            {
                decimal number => IsPercent(column) ? Shown(number * 100) + "%" : Shown(number),
                double number => IsPercent(column) ? Shown(number * 100) + "%" : Shown(number),
                float number => IsPercent(column) ? Shown(number * 100) + "%" : Shown(number),
                DateTime date => date.ToString(date.Millisecond == 0 ? ReportColumn.DefaultDateFormat : ReportColumn.DefaultDateFormat + ".fff", CultureInfo.InvariantCulture),
                _ => Short((string)Value!)
            };
            return $"{column.Header} {Text(Operator, isDate)} {value}";
        }
        var verb = Text(Operator, isDate);
        return Picked.Count > MaxListed
            ? $"{column.Header} {verb} one of {Picked.Count:N0} values"
            : $"{column.Header} {verb} {string.Join(" or ", Picked.Order(StringComparer.CurrentCultureIgnoreCase).Select(Short))}";
    }

    private static string Shown(IFormattable number) => Short(number.ToString("#,##0.######", CultureInfo.InvariantCulture));

    /// <summary>A value as it is shown in a list of them</summary>
    public static string Short(string text) => text.Length == 0 ? "(blank)" : text.Length > MaxLength ? text[..MaxLength] + "…" : text;

    /// <summary>
    /// Adds a filter to the ones there are.  What is picked for a column replaces what was picked before, as does a limit of the same kind.  The others
    /// must all match.
    /// </summary>
    public static IReadOnlyList<ColumnFilter> Add(IReadOnlyList<ColumnFilter> filters, ColumnFilter added) =>
    [
        .. filters.Where(f => f.Column != added.Column || !(added.IsPicked ? f.IsPicked : f.Operator == added.Operator && (added.Value is not string && added.Operator != FilterOperator.NotEqual || Equals(f.Value, added.Value)))),
        added
    ];

    /// <summary>Hides one more value, and keeps what is already picked</summary>
    public static IReadOnlyList<ColumnFilter> AddExcept(IReadOnlyList<ColumnFilter> filters, string column, string value)
    {
        var picked = filters.FirstOrDefault(f => f.Column == column && f.IsPicked);
        return Add(filters, picked?.Operator == FilterOperator.Is ? Only(column, picked.Picked.Where(p => p != value)) : Except(column, [.. picked?.Picked ?? new HashSet<string>(), value]));
    }
}
