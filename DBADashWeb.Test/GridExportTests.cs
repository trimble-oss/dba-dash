using DBADash.Reports;
using DBADashWeb.Reports;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Text.Json;

namespace DBADashWeb.Test;

/// <summary>Grids as text</summary>
[TestClass]
public class GridExportTests
{
    private static (IReadOnlyList<ReportColumn> Columns, IReadOnlyList<DataRow> Rows) Grid(Type type, object value, string? format = null, string name = "Value")
    {
        var table = new DataTable { Columns = { { name, type } } };
        table.Rows.Add(value);
        var layout = new ReportResultLayout { Columns = new() { [name] = new ReportColumnLayout { FormatString = format } } };
        return (new ReportResult(table, layout, "R").Columns, [table.Rows[0]]);
    }

    private static string Cell(GridFormat format, Type type, object value, string? formatString = null)
    {
        var (columns, rows) = Grid(type, value, formatString);
        var text = GridExport.Create(format, columns, rows);
        return text[(text.IndexOf("\r\n", StringComparison.Ordinal) + 2)..^2];
    }

    [TestMethod]
    [DataRow("a,b", "\"a,b\"")]
    [DataRow("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [DataRow("two\r\nlines", "\"two\r\nlines\"")]
    [DataRow("=1+1", "'=1+1")]
    [DataRow("@SUM(A1)", "'@SUM(A1)")]
    [DataRow("-- a comment", "'-- a comment")]
    [DataRow("-5", "-5")]
    public void Csv_Text(string text, string expected) => Assert.AreEqual(expected, Cell(GridFormat.Csv, typeof(string), text));

    [TestMethod]
    public void Csv_HasTheValuesBehindWhatIsShown()
    {
        Assert.AreEqual("-1234.5678", Cell(GridFormat.Csv, typeof(decimal), -1234.5678m, "N1"));
        Assert.AreEqual("2026-11-01 10:00:00.5", Cell(GridFormat.Csv, typeof(DateTime), new DateTime(2026, 11, 1, 10, 0, 0, 500)));
        Assert.AreEqual("2026-11-01 10:00:00", Cell(GridFormat.Csv, typeof(DateTime), new DateTime(2026, 11, 1, 10, 0, 0)));
        Assert.AreEqual("", Cell(GridFormat.Csv, typeof(int), DBNull.Value));
    }

    [TestMethod]
    public void Table_IsAsItIsShown()
    {
        Assert.AreEqual("-1,234.6", Cell(GridFormat.Table, typeof(decimal), -1234.5678m, "N1"));
        Assert.AreEqual("\"a\tb\"", Cell(GridFormat.Table, typeof(string), "a\tb"));
        Assert.AreEqual("'=1+1", Cell(GridFormat.Table, typeof(string), "=1+1"));
    }

    [TestMethod]
    public void ACopiedRowOrColumn_IsNotAFormula()
    {
        var (columns, rows) = Grid(typeof(string), "=1+1");
        Assert.AreEqual("'=1+1", GridExport.Row(columns, rows[0]));
        Assert.AreEqual("'=1+1\r\n", GridExport.Column(columns[0], rows));
    }

    [TestMethod]
    [DataRow("safe\t=1+1", "\"safe\t=1+1\"")]
    [DataRow("SELECT 1\r\n=1+1", "\"SELECT 1\r\n=1+1\"")]
    [DataRow("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [DataRow("=1+1\t=2", "\"'=1+1\t=2\"")]
    public void ACopiedColumn_HasOneCellForEachValue(string text, string expected)
    {
        var (columns, rows) = Grid(typeof(string), text);
        Assert.AreEqual(expected + "\r\n", GridExport.Column(columns[0], rows));
    }

    [TestMethod]
    [DataRow(GridFormat.Csv, "=1+1", "'=1+1")]
    [DataRow(GridFormat.Table, "=1+1", "'=1+1")]
    [DataRow(GridFormat.Csv, "@A,B", "\"'@A,B\"")]
    [DataRow(GridFormat.Table, "Size (MB)", "Size (MB)")]
    public void AHeading_IsNotAFormula(GridFormat format, string name, string expected)
    {
        var (columns, rows) = Grid(typeof(int), 1, name: name);
        Assert.AreEqual(expected + "\r\n1\r\n", GridExport.Create(format, columns, rows));
    }

    [TestMethod]
    public void Markdown_IsEscaped()
    {
        var (columns, rows) = Grid(typeof(string), "a|b*c\r\n<script>", name: "My_Name");
        Assert.AreEqual("| My\\_Name |\r\n| --- |\r\n| a&#124;b\\*c &lt;script\\> |\r\n", GridExport.Create(GridFormat.Markdown, columns, rows));
    }

    [TestMethod]
    public void Json_KeepsTypes_AndColumnsWithTheSameHeading()
    {
        var table = new DataTable { Columns = { { "A", typeof(string) }, { "B", typeof(double) }, { "C", typeof(decimal) }, { "D", typeof(DateTime) } } };
        table.Rows.Add("x", double.NaN, 1.5m, new DateTime(2026, 11, 1));
        table.Rows.Add(DBNull.Value, 2, DBNull.Value, DBNull.Value);
        var layout = new ReportResultLayout { Columns = new() { ["B"] = new ReportColumnLayout { Alias = "A" }, ["C"] = new ReportColumnLayout { FormatString = "N0" } } };

        using var json = JsonDocument.Parse(GridExport.Create(GridFormat.Json, new ReportResult(table, layout, "R").Columns, [.. table.Rows.Cast<DataRow>()]));

        var (first, second) = (json.RootElement[0], json.RootElement[1]);
        Assert.AreEqual("x", first.GetProperty("A").GetString());
        Assert.AreEqual(JsonValueKind.Null, first.GetProperty("A_1").ValueKind, "JSON has no NaN");
        Assert.AreEqual(1.5m, first.GetProperty("C").GetDecimal());
        Assert.AreEqual("2026-11-01T00:00:00", first.GetProperty("D").GetString());
        Assert.AreEqual(2, second.GetProperty("A_1").GetDouble());
        Assert.AreEqual(JsonValueKind.Null, second.GetProperty("A").ValueKind);
    }
}
