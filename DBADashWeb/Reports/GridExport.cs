using DBADash.Reports;
using DBADashSharedGUI;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DBADashWeb.Reports;

public enum GridFormat
{
    /// <summary>With tabs between the columns, to paste in a spreadsheet</summary>
    Table,
    Csv,
    Json,
    Markdown
}

/// <summary>
/// The rows of a grid as text.  A table and Markdown are to read, so they have the values as they are shown.  CSV and JSON are for other programs,
/// and have the numbers and dates behind them.
/// </summary>
public static class GridExport
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }; // For a file, not a page

    public static string Create(GridFormat format, IReadOnlyList<ReportColumn> columns, IReadOnlyList<DataRow> rows) => format switch
    {
        GridFormat.Table => Lines(columns, rows, '\t', (c, r) => NotFormula(c, r, c.GetText(r))),
        GridFormat.Csv => Lines(columns, rows, ',', (c, r) => NotFormula(c, r, Raw(c, r))),
        GridFormat.Json => JsonOf(columns, rows),
        GridFormat.Markdown => Markdown(columns, rows),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    /// <summary>One row, without the headings</summary>
    public static string Row(IReadOnlyList<ReportColumn> columns, DataRow row) => string.Join('\t', columns.Select(c => Quote(NotFormula(c, row, c.GetText(row)), '\t')));

    /// <summary>A value on each line, without the heading</summary>
    public static string Column(ReportColumn column, IEnumerable<DataRow> rows) => string.Concat(rows.Select(r => Quote(NotFormula(column, r, column.GetText(r)), '\t') + "\r\n"));

    private static string Lines(IReadOnlyList<ReportColumn> columns, IReadOnlyList<DataRow> rows, char separator, Func<ReportColumn, DataRow, string> text)
    {
        var lines = new StringBuilder().AppendJoin(separator, columns.Select(c => Quote(NotFormula(c.Header), separator))).Append("\r\n");
        foreach (var row in rows) lines.AppendJoin(separator, columns.Select(c => Quote(text(c, row), separator))).Append("\r\n");
        return lines.ToString();
    }

    private static string Quote(string text, char separator) => text.AsSpan().ContainsAny(['"', '\r', '\n', separator]) ? $"\"{text.Replace("\"", "\"\"")}\"" : text;

    /// <summary>A spreadsheet would run text like =1+1, and what is collected can have text from anyone who connects to an instance</summary>
    private static string NotFormula(ReportColumn column, DataRow row, string text) => row[column.Column] is string ? NotFormula(text) : text;

    private static string NotFormula(string text) =>
        text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' && !double.TryParse(text, CultureInfo.InvariantCulture, out _) ? "'" + text : text;

    private static string Raw(ReportColumn column, DataRow row) => row[column.Column] switch
    {
        DBNull => string.Empty,
        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        var value when value.GetType().IsNumericType() => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        _ => column.GetText(row)
    };

    private static string JsonOf(IReadOnlyList<ReportColumn> columns, IReadOnlyList<DataRow> rows)
    {
        // Two columns can have the same heading
        var names = new List<string>();
        foreach (var column in columns)
        {
            var name = column.Header;
            for (var i = 1; names.Contains(name); i++) name = $"{column.Header}_{i}";
            names.Add(name);
        }
        return JsonSerializer.Serialize(rows.Select(r => columns.Select((c, i) => (Name: names[i], Value: JsonValue(r[c.Column]))).ToDictionary(v => v.Name, v => v.Value)), Json);
    }

    private static object? JsonValue(object value) => value switch
    {
        DBNull => null,
        double number when !double.IsFinite(number) => null, // JSON has no way to write these
        float number when !float.IsFinite(number) => null,
        string or bool or DateTime or DateTimeOffset or Guid or TimeSpan or byte[] => value,
        _ when value.GetType().IsNumericType() => value,
        _ => value.ToString()
    };

    private static string Markdown(IReadOnlyList<ReportColumn> columns, IReadOnlyList<DataRow> rows)
    {
        var lines = new StringBuilder();
        void Add(IEnumerable<string> cells) => lines.Append("| ").AppendJoin(" | ", cells).Append(" |\r\n");
        Add(columns.Select(c => MarkdownText(c.Header)));
        Add(columns.Select(c => c.IsNumeric ? "---:" : "---"));
        foreach (var row in rows) Add(columns.Select(c => MarkdownText(c.GetText(row))));
        return lines.ToString();
    }

    private static string MarkdownText(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text.ReplaceLineEndings(" "))
        {
            if (c == '|') escaped.Append("&#124;");
            else if (c == '<') escaped.Append("&lt;");
            else if (c is '\\' or '*' or '_' or '[' or ']' or '(' or ')' or '#' or '>' or '`') escaped.Append('\\').Append(c);
            else escaped.Append(c);
        }
        return escaped.ToString();
    }
}
