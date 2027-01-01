using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Reports;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>Grouping the rows of a grid</summary>
[TestClass]
public class GridGroupsTests
{
    private static RunResult Result()
    {
        var table = new DataTable
        {
            Columns = { { "Instance", typeof(string) }, { "Database", typeof(string) }, { "Size", typeof(decimal) }, { "Reads", typeof(int) }, { "Used", typeof(double) }, { "Date", typeof(DateTime) }, { "Online", typeof(bool) }, { "ID", typeof(int) } }
        };
        table.Rows.Add("A", "Sales", 10.04m, 1, 0.5, new DateTime(2026, 11, 1, 10, 0, 0), true, 1);
        table.Rows.Add("A", "Sales", 20m, 2, 0.25, new DateTime(2026, 11, 1, 12, 0, 0), true, 2);
        table.Rows.Add("A", "HR", 30m, DBNull.Value, 0.25, new DateTime(2026, 11, 2), false, 3);
        table.Rows.Add("B", "Sales", 40m, 4, 1.0, DBNull.Value, true, 4);
        table.Rows.Add(DBNull.Value, "HR", DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, 5);
        var layout = new ReportResultLayout
        {
            Columns = new()
            {
                ["Size"] = new ReportColumnLayout { Alias = "Size (MB)", FormatString = "N1" },
                ["Used"] = new ReportColumnLayout { FormatString = "P0" },
                ["Date"] = new ReportColumnLayout { FormatString = "yyyy-MM-dd" },
                ["ID"] = new ReportColumnLayout { Visible = false }
            }
        };
        return new RunResult(0, new ReportResult(table, layout, "R"), [.. table.Rows.Cast<DataRow>()], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());
    }

    private static GridState By(string[] keys, params (string, GridTotal)[] totals) => new() { Grouping = new GridGrouping(keys, totals) };

    /// <summary>The groups as they are shown</summary>
    private static string[] Groups(GridState state, string? filter = null)
    {
        var groups = GridGroups.Create(Result(), filter, state)!.Result;
        return groups.Rows.Select(r => string.Join("|", groups.Result.Columns.Select(c => groups.Text(c, r)))).ToArray();
    }

    /// <summary>The rows behind a cell of the groups, by their ID</summary>
    private static string Opened(GridState state, string column, int row)
    {
        var result = Result();
        var groups = GridGroups.Create(result, null, state)!;
        return string.Join(",", result.Matching(null, state with { Within = groups.Within(column, groups.Result.Rows[row]) }).Select(r => r["ID"]));
    }

    [TestMethod]
    public void Groups_AreCounted_WithTheLargestFirst()
    {
        CollectionAssert.AreEqual(new[] { "A|3", "B|1", "|1" }, Groups(By(["Instance"])));
        CollectionAssert.AreEqual(new[] { "A|Sales|2", "A|HR|1", "B|Sales|1", "|HR|1" }, Groups(By(["Instance", "Database"])));
    }

    [TestMethod]
    [DataRow("Size", GridTotal.Sum, "60.0", "40.0", "")]
    [DataRow("Size", GridTotal.Average, "20.0", "40.0", "")]
    [DataRow("Size", GridTotal.Share, "60.0 %", "40.0 %", "")]
    [DataRow("Reads", GridTotal.Sum, "3", "4", "")]
    [DataRow("Reads", GridTotal.Average, "1.5", "4", "", DisplayName = "Not of the rows with nothing in them, and not a whole number")]
    [DataRow("Used", GridTotal.Highest, "50 %", "100 %", "")]
    [DataRow("Date", GridTotal.Lowest, "2026-11-01", "", "")]
    [DataRow("Database", GridTotal.Highest, "Sales", "Sales", "HR")]
    [DataRow("Database", GridTotal.Different, "2", "1", "1")]
    [DataRow("Date", GridTotal.Different, "2", "1", "1", DisplayName = "As they are shown")]
    public void Totals(string column, GridTotal total, string a, string b, string blank) =>
        CollectionAssert.AreEqual(new[] { "A|3|" + a, "B|1|" + b, "|1|" + blank }, Groups(By(["Instance"], (column, total))));

    [TestMethod]
    public void Total_KeepsWhatIsBehindIt()
    {
        var groups = GridGroups.Create(Result(), null, By(["Instance"], ("Size", GridTotal.Sum)))!.Result;
        Assert.AreEqual(60.04m, groups.Rows[0]["Sum:Size"]);
        Assert.AreEqual("Size (MB) sum", groups.Result.Columns[^1].Header);
    }

    [TestMethod]
    public void Totals_CanBeMoreThanADecimalHolds()
    {
        var table = new DataTable { Columns = { { "Name", typeof(string) }, { "Value", typeof(decimal) } } };
        // Together they are 0, but the groups aren't
        foreach (var (name, value) in new[] { ("A", 5e28m), ("A", 5e28m), ("B", -5e28m), ("B", -5e28m) }) table.Rows.Add(name, value);
        var result = new RunResult(0, new ReportResult(table, new ReportResultLayout(), "R"), [.. table.Rows.Cast<DataRow>()], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());
        var groups = GridGroups.Create(result, null, By(["Name"], ("Value", GridTotal.Sum), ("Value", GridTotal.Average), ("Value", GridTotal.Share)))!.Result;
        Assert.AreEqual(1e29, (double)groups.Rows[0]["Sum:Value"], 1e15);
        Assert.AreEqual(-5e28, (double)groups.Rows[1]["Average:Value"], 1e15);
        Assert.AreEqual(DBNull.Value, groups.Rows[0]["Share:Value"]);
    }

    [TestMethod]
    public void Totals_ThatCannotBeWorkedOut_AreLeftOut()
    {
        CollectionAssert.AreEqual(new[] { "A|3", "B|1", "|1" }, Groups(By(["Instance", "Gone"], ("Database", GridTotal.Sum), ("Gone", GridTotal.Sum), ("Online", GridTotal.Highest), ("Instance", GridTotal.Different))));
        Assert.IsNull(GridGroups.Create(Result(), null, By(["Gone"])));
        Assert.IsNull(GridGroups.Create(Result(), null, GridState.Default));
    }

    [TestMethod]
    public void RowShare_IsOfTheRowsThatMatch()
    {
        var state = By(["Instance"]) with { Filters = [ColumnFilter.Except("Instance", [""])] };
        CollectionAssert.AreEqual(new[] { "A|3|75.0 %", "B|1|25.0 %" }, Groups(state with { Grouping = state.Grouping! with { RowShare = true } }));
        CollectionAssert.AreEqual(new[] { "A|1", "|1" }, Groups(By(["Instance"]), "hr"));
    }

    [TestMethod]
    public void ValuesThatLookTheSame_AreTogether()
    {
        CollectionAssert.AreEqual(new[] { "2026-11-01|2", "|2", "2026-11-02|1" }, Groups(By(["Date"])));
        Assert.AreEqual("1,2", Opened(By(["Date"]), "Key:Date", 0));
    }

    [TestMethod]
    public void Keys_KeepTheirType_WhenEachGroupHasOneValue()
    {
        Assert.AreEqual(typeof(int), GridGroups.Create(Result(), null, By(["Reads"]))!.Result.Result.Columns[0].Column.DataType);
        Assert.AreEqual(typeof(string), GridGroups.Create(Result(), null, By(["Date"]))!.Result.Result.Columns[0].Column.DataType);
    }

    [TestMethod]
    public void AGroup_OpensToItsRows()
    {
        var state = By(["Instance", "Database"]);
        Assert.AreEqual("1,2", Opened(state, "Count", 0));
        Assert.AreEqual("1,2,3", Opened(state, "Key:Instance", 0), "All with the value");
        Assert.AreEqual("5", Opened(state, "Count", 3), "With nothing in a column");
    }

    /// <summary>Every count has to be what opening it finds, whatever the columns have in them</summary>
    [TestMethod]
    public void EveryCount_IsOfTheRowsThatItOpens()
    {
        var result = Result();
        var names = result.Result.Columns.Select(c => c.Column.ColumnName).ToList();
        foreach (var state in names.SelectMany(a => names.Where(b => b != a).Select(b => By([a, b]))))
        {
            var groups = GridGroups.Create(result, null, state)!;
            foreach (var group in groups.Result.Rows)
            {
                Assert.AreEqual(group["Count"], result.Matching(null, state with { Within = groups.Within("Count", group) }).Count(), string.Join(", ", state.Grouping!.Keys));
            }
        }
    }

    [TestMethod]
    public void Excel_HasTheGroups_OrTheRowsOfTheOneThatIsOpen()
    {
        var state = By(["Instance"], ("Size", GridTotal.Sum)) with { Groups = new GridState { Filters = [ColumnFilter.Only("Key:Instance", ["A"])] }.Toggle("Count") };
        var groups = Result().ForExcel(null, null, state);
        CollectionAssert.AreEqual(new[] { "Instance", "Size (MB) sum" }, groups.Columns.Select(c => c.Header).ToList());
        Assert.AreEqual("A", groups.Table.Rows.Cast<DataRow>().Single()["Key:Instance"]);

        var rows = Result().ForExcel(null, null, state with { Within = [ColumnFilter.Only("Instance", ["B"])] });
        Assert.AreEqual(4, rows.Table.Rows.Cast<DataRow>().Single()["ID"]);
    }
}
