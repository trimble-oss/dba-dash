using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Reports;
using DBADashWeb.Tree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The rows of a report, once they have been read</summary>
[TestClass]
public class ReportResultTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static RunResult Result(DataTable table, IReadOnlyList<DataRow>? rows = null) =>
        new(0, new ReportResult(table, new ReportResultLayout(), "Result1"), rows ?? [.. table.Rows.Cast<DataRow>()], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());

    [TestMethod]
    public void ATimeInTheHourThatIsRepeated_IsStillTheRightOneInUtc()
    {
        // 01:30 twice in New York, and a time that is only there once
        DateTime[] times = [new(2026, 11, 1, 5, 30, 0), new(2026, 11, 1, 6, 30, 0), new(2026, 11, 1, 12, 0, 0)];
        var table = new DataTable { Columns = { { "Date", typeof(DateTime) }, { "Other", typeof(DateTime) } } };
        foreach (var time in times) table.Rows.Add(time, DBNull.Value);
        var layout = new ReportLayout();
        layout.Results[0] = new ReportResultLayout { Columns = [] };
        var repeated = ReportRunner.RepeatedTimes(table, NewYork);
        ReportResult.ConvertDates(table, layout.Results[0], NewYork);
        var run = new ReportRun(null!, new ReportScope(null!, times[0], times[2], NewYork) { AppliesTo = null! }, layout, [Result(table) with { RepeatedTimes = repeated }], [], [], [], null);

        Assert.AreEqual(table.Rows[0]["Date"], table.Rows[1]["Date"], "The same time to look at");
        CollectionAssert.AreEqual(times, table.Rows.Cast<DataRow>().Select(r => ReportLinks.ToUtc((DateTime)r["Date"], "date", r, run)).ToList());
        Assert.AreEqual(2, repeated.Count, "Only the ones that can't be worked out");
    }

    [TestMethod]
    public void Excel_HasTheRowsThatMatchTheFilter()
    {
        var table = new DataTable { Columns = { { "Name", typeof(string) }, { "Hidden", typeof(string) } } };
        foreach (var name in new[] { "Sales", "SalesArchive", "Payroll" }) table.Rows.Add(name, "sales");
        var layout = new ReportResultLayout { Columns = new() { ["Hidden"] = new ReportColumnLayout { Visible = false } } };
        var result = Result(table, [table.Rows[0], table.Rows[2]]) with { Result = new ReportResult(table, layout, "Result1") };

        CollectionAssert.AreEqual(new[] { "Sales" }, Names(" SALES "));
        CollectionAssert.AreEqual(new[] { "Sales", "Payroll" }, Names(null));
        Assert.IsEmpty(Names("nothing like this"));

        List<string> Names(string? filter) => result.ForExcel(layout, filter, GridState.Default).Table.Rows.Cast<DataRow>().Select(r => (string)r["Name"]).ToList();
    }
}
