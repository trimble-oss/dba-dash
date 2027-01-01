using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Components;
using DBADashWeb.Reports;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>Filtering a grid by its columns</summary>
[TestClass]
public class ColumnFilterTests
{
    private static RunResult Result()
    {
        var table = new DataTable
        {
            Columns = { { "Name", typeof(string) }, { "Size", typeof(decimal) }, { "Used", typeof(double) }, { "Date", typeof(DateTime) }, { "Online", typeof(bool) }, { "Hidden", typeof(string) } }
        };
        table.Rows.Add("Sales", 1.234m, 0.5, new DateTime(2026, 11, 1, 10, 0, 0, 500), true, "a");
        table.Rows.Add("SalesArchive", 1.2341m, 0.125, new DateTime(2026, 11, 2), false, "b");
        table.Rows.Add("Payroll", 1500m, double.NaN, DBNull.Value, true, "c");
        table.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value, new DateTime(2026, 11, 3), DBNull.Value, "d");
        var layout = new ReportResultLayout
        {
            Columns = new()
            {
                ["Size"] = new ReportColumnLayout { FormatString = "#,##0.##" },
                ["Used"] = new ReportColumnLayout { FormatString = "P1" },
                ["Hidden"] = new ReportColumnLayout { Visible = false }
            }
        };
        return new RunResult(0, new ReportResult(table, layout, "Result1"), [.. table.Rows.Cast<DataRow>()], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());
    }

    private static ReportColumn Column(RunResult result, string name) => result.Result.Columns.Single(c => c.Column.ColumnName == name);

    /// <summary>The Hidden column of the rows that match, which says which they are</summary>
    private static string Rows(RunResult result, params ColumnFilter?[] filters) => string.Concat(result.Matching(null, new GridState { Filters = filters.Select(f => f!).ToList() }).Select(r => r["Hidden"]));

    private static string Typed(string column, FilterOperator op, string typed)
    {
        var result = Result();
        return Rows(result, ColumnFilter.Parse(Column(result, column), op, typed));
    }

    [TestMethod]
    [DataRow("Name", FilterOperator.Contains, " sales ", "ab")]
    [DataRow("Name", FilterOperator.DoesNotContain, "sales", "cd")]
    [DataRow("Name", FilterOperator.StartsWith, "pay", "c")]
    [DataRow("Name", FilterOperator.Contains, "%", "")]
    [DataRow("Size", FilterOperator.AtLeast, "1.2341", "bc")]
    [DataRow("Size", FilterOperator.LessThan, "1.2341", "a")]
    [DataRow("Size", FilterOperator.Equal, "1.5e3", "c")]
    [DataRow("Size", FilterOperator.NotEqual, "1500", "abd")]
    [DataRow("Used", FilterOperator.AtLeast, "12.5", "ab", DisplayName = "A percentage is typed as it is shown")]
    [DataRow("Used", FilterOperator.AtMost, "12.5", "b", DisplayName = "Not a number isn't less than one")]
    [DataRow("Date", FilterOperator.AtLeast, "2026-11-01T10:00:01", "bd")]
    [DataRow("Date", FilterOperator.LessThan, "2026-11-02T00:00", "a")]
    public void Typed_IsComparedToTheValue(string column, FilterOperator op, string typed, string expected) => Assert.AreEqual(expected, Typed(column, op, typed));

    [TestMethod]
    [DataRow("Size", FilterOperator.AtLeast, "lots")]
    [DataRow("Size", FilterOperator.AtLeast, "1,5", DisplayName = "Not 15")]
    [DataRow("Size", FilterOperator.Contains, "1")]
    [DataRow("Date", FilterOperator.AtLeast, "soon")]
    [DataRow("Name", FilterOperator.Contains, " ")]
    [DataRow("Online", FilterOperator.Contains, "Yes")]
    public void Typed_HasToBeAValueForTheColumn(string column, FilterOperator op, string typed) => Assert.IsNull(ColumnFilter.Parse(Column(Result(), column), op, typed));

    [TestMethod]
    public void Picked_IsWhatIsShown()
    {
        var result = Result();
        Assert.AreEqual("ab", Rows(result, ColumnFilter.Only("Size", ["1.23"])), "Both are rounded to it");
        Assert.AreEqual("cd", Rows(result, ColumnFilter.Except("Size", ["1.23"])));
        Assert.AreEqual("d", Rows(result, ColumnFilter.Only("Name", [""])), "The one with nothing in it");
        Assert.AreEqual("ac", Rows(result, ColumnFilter.Only("Online", ["Yes"])));
        Assert.AreEqual("a", Rows(result, ColumnFilter.Only("Online", ["Yes"]), ColumnFilter.Only("Size", ["1.23"])));
    }

    [TestMethod]
    public void AFilter_StaysWhenItsColumnIsHidden_ButNotWhenItIsGone()
    {
        var result = Result();
        Assert.AreEqual("a", Rows(result, ColumnFilter.Only("Hidden", ["a"]), ColumnFilter.Only("Gone", ["a"])));
    }

    [TestMethod]
    public void FromCell_IncludesTheCellsOwnRow()
    {
        var result = Result();
        foreach (var (column, atLeast) in new[] { ("Size", "abc"), ("Used", "a"), ("Date", "abd") })
        {
            var value = result.Rows[0][column];
            Assert.AreEqual(atLeast, Rows(result, ColumnFilter.FromCell(Column(result, column), FilterOperator.AtLeast, value)), column);
        }
        Assert.IsNull(ColumnFilter.FromCell(Column(result, "Name"), FilterOperator.AtLeast, "Sales"));
        Assert.IsNull(ColumnFilter.FromCell(Column(result, "Size"), FilterOperator.AtLeast, DBNull.Value));
        Assert.IsNull(ColumnFilter.FromCell(Column(result, "Used"), FilterOperator.AtLeast, double.NaN));
    }

    [TestMethod]
    [DataRow(1d / 3, "0.333333")]
    [DataRow(2d / 3, "0.666667")]
    [DataRow(1f / 3, "0.333333")]
    [DataRow(2f / 3, "0.666667")]
    [DataRow(1e300, null, DisplayName = "More than a decimal can hold")]
    public void FromCell_IncludesItsOwnRow_WhateverTheDecimals(object value, string? described)
    {
        var table = new DataTable { Columns = { { "Value", value.GetType() }, { "Hidden", typeof(string) } } };
        table.Rows.Add(value, "a");
        var result = new RunResult(0, new ReportResult(table, new ReportResultLayout(), "R"), [table.Rows[0]], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());
        foreach (var op in new[] { FilterOperator.AtLeast, FilterOperator.AtMost })
        {
            var filter = ColumnFilter.FromCell(result.Result.Columns[0], op, value)!;
            Assert.AreEqual("a", Rows(result, filter), op.ToString());
            if (described != null) Assert.AreEqual($"Value {ColumnFilter.Text(op, false)} {described}", filter.Describe(result.Result.Columns[0]));
        }
    }

    [TestMethod]
    public void Add_ReplacesWhatIsOfTheSameKind()
    {
        var result = Result();
        var (name, size) = (Column(result, "Name"), Column(result, "Size"));
        IReadOnlyList<ColumnFilter> filters = [];
        void Add(ColumnFilter? filter) => filters = ColumnFilter.Add(filters, filter!);

        Add(ColumnFilter.Parse(size, FilterOperator.AtLeast, "1"));
        Add(ColumnFilter.Parse(size, FilterOperator.AtLeast, "2"));
        Add(ColumnFilter.Parse(size, FilterOperator.LessThan, "9"));
        Add(ColumnFilter.Parse(name, FilterOperator.DoesNotContain, "x"));
        Add(ColumnFilter.Parse(name, FilterOperator.DoesNotContain, "y"));
        Add(ColumnFilter.Parse(name, FilterOperator.DoesNotContain, "y"));
        Add(ColumnFilter.Only("Name", ["Sales"]));
        Add(ColumnFilter.Except("Name", ["Payroll"]));
        filters = ColumnFilter.AddExcept(filters, "Name", "");

        CollectionAssert.AreEqual(new[] { "Size ≥ 2", "Size < 9", "Name does not contain x", "Name does not contain y", "Name is not (blank) or Payroll" }, filters.Select(f => f.Describe(f.Column == "Name" ? name : size)).ToList());
    }

    [TestMethod]
    public void HidingAValue_OfTheOnesPicked_LeavesTheRest()
    {
        var filters = ColumnFilter.AddExcept([ColumnFilter.Only("Name", ["Sales", "Payroll"])], "Name", "Sales");
        Assert.AreEqual("c", Rows(Result(), filters.Single()));
    }

    [TestMethod]
    public void Describe_IsAsItIsShown()
    {
        var result = Result();
        Assert.AreEqual("Used ≥ 12.5%", ColumnFilter.Parse(Column(result, "Used"), FilterOperator.AtLeast, "12.5")!.Describe(Column(result, "Used")));
        Assert.AreEqual("Date before 2026-11-02 00:00:00", ColumnFilter.Parse(Column(result, "Date"), FilterOperator.LessThan, "2026-11-02T00:00")!.Describe(Column(result, "Date")));
        Assert.AreEqual("Name is one of 4 values", ColumnFilter.Only("Name", ["1", "2", "3", "4"]).Describe(Column(result, "Name")));
    }

    [TestMethod]
    public void Excel_HasTheRowsThatMatchTheColumnFilters()
    {
        var table = Result().ForExcel(null, "sales", new GridState { Filters = [ColumnFilter.Except("Name", ["Sales"])] }).Table;
        Assert.AreEqual("SalesArchive", table.Rows.Cast<DataRow>().Single()["Name"]);
    }

    [TestMethod]
    public void History_KeepsTheFilters()
    {
        var history = new PageHistory();
        var grids = (ReportGrids.Default with { Text = "text" }).With(1, new GridState { Filters = [ColumnFilter.Only("Name", ["Sales"])] });
        history.Replace("A", new ReportStep(null) { Grids = grids });
        history.Open(history.Push("A", "Start", new ReportStep(null)));
        Assert.AreSame(ReportGrids.Default, history.For("A")!.Grids);
        history.Open(null);
        Assert.AreSame(grids, history.For("A")!.Grids);
        Assert.HasCount(1, history.For("A")!.Grids.Of(1).Filters);
        Assert.AreSame(GridState.Default, history.For("A")!.Grids.Of(0));
    }

    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        /// <summary>What was copied or saved last</summary>
        public string? Content { get; private set; }
        public string? FileName { get; private set; }

        public async ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            if (identifier is not ("copy" or "download")) return (T)(identifier == "import" ? this : (object?)null)!;
            var stream = ((DotNetStreamReference)args![^1]!).Stream;
            using var reader = new StreamReader(stream);
            Content = await reader.ReadToEndAsync();
            FileName = identifier == "download" ? (string)args[0]! : null;
            return identifier == "copy" ? (T)(object)true : default!;
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GridPage : ComponentBase
    {
        private readonly RunResult result = Result();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<ReportGrid>(0);
            builder.AddComponentParameter(1, nameof(ReportGrid.Result), result);
            builder.CloseComponent();
        }
    }

    private static Task<TestPage> OpenAsync(Browser? browser = null) => TestPage.OpenAsync<GridPage>(services => services.AddSingleton<PageScript>().AddSingleton<GridLayouts>().AddSingleton<PageErrors>().AddSingleton(browser ?? new Browser()).AddSingleton<IJSRuntime>(p => p.GetRequiredService<Browser>()));

    private static List<string> Names(TestPage page) => page.Elements().Where(e => e.Name == "td").Chunk(5).Select(r => r[0].Text.Trim()).ToList();

    private static Task OpenMenuAsync(TestPage page, string column) =>
        page.SendAsync(page.Elements().Single(e => e.Name == "button" && ((e.Attributes.GetValueOrDefault("aria-label") as string)?.StartsWith("Filter " + column, StringComparison.Ordinal) ?? false)), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    [TestMethod]
    public async Task Grid_ShowsOnlyWhatWasTicked_UntilTheFilterIsRemoved()
    {
        var page = await OpenAsync();
        Assert.HasCount(4, Names(page));

        await OpenMenuAsync(page, "Name");
        await page.SendAsync(page.Elements().SkipWhile(e => e.Name != "label" || !e.Text.Contains("Payroll")).First(e => e.Name == "input"), "onchange", new ChangeEventArgs { Value = true });
        await page.ClickAsync("Show only these");

        CollectionAssert.AreEqual(new[] { "Payroll" }, Names(page));
        Assert.IsFalse(page.Elements().Any(e => e.Attributes.ContainsKey("popover")), "The menu is closed");
        Assert.IsTrue(page.Elements().Any(e => e.Name == "span" && e.Text == "1 of 4 rows"));

        await OpenMenuAsync(page, "Name");
        Assert.HasCount(4, page.Elements().Where(e => e.Attributes.GetValueOrDefault("type") as string == "checkbox").ToList(), "The others can still be picked");
        await page.ClickAsync("Clear");
        Assert.HasCount(4, Names(page));
    }

    [TestMethod]
    public async Task Grid_KeepsItsHeadings_WhenNothingMatches()
    {
        var page = await OpenAsync();
        await OpenMenuAsync(page, "Size");
        var box = page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Value");
        await page.SendAsync(page.Elements().First(e => e.Name == "form"), "onsubmit", EventArgs.Empty);
        Assert.AreEqual("Enter a number.", page.Single("p", "Enter a number.").Text);

        box = page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Value");
        await page.SendAsync(box, "oninput", new ChangeEventArgs { Value = "99999" });
        await page.SendAsync(page.Elements().First(e => e.Name == "form"), "onsubmit", EventArgs.Empty);

        Assert.IsEmpty(Names(page));
        Assert.HasCount(5, page.Elements().Where(e => e.Name == "th").ToList());
        StringAssert.Contains(page.Elements()[0].Text, "No rows match the filter.");
    }

    private static List<string> Headings(TestPage page) => page.Elements().Where(e => e.Name == "th").Select(e => e.Text.Trim()).ToList();

    private static Task TickAsync(TestPage page, string label) =>
        page.SendAsync(page.Elements().SkipWhile(e => e.Name != "label" || e.Text.Trim() != label).First(e => e.Name == "input"), "onchange", new ChangeEventArgs { Value = true });

    [TestMethod]
    public async Task Columns_AreHiddenAndShown()
    {
        var page = await OpenAsync();
        await page.ClickAsync("Columns");
        await TickAsync(page, "Size");
        await TickAsync(page, "Hidden");
        CollectionAssert.AreEqual(new[] { "Name", "Used", "Date", "Online", "Hidden" }, Headings(page), "One that isn't usually there is at the end");

        await page.ClickAsync("Reset");
        CollectionAssert.AreEqual(new[] { "Name", "Size", "Used", "Date", "Online" }, Headings(page));

        await OpenMenuAsync(page, "Used");
        await page.ClickAsync("Hide column");
        CollectionAssert.AreEqual(new[] { "Name", "Size", "Date", "Online" }, Headings(page));

        // Some grids don't have the Columns button, so this has to be enough to get it back
        Assert.IsTrue(page.Elements().Any(e => e.Name == "span" && e.Text.StartsWith("Hidden: Used", StringComparison.Ordinal)));
        await page.SendAsync(page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Show the hidden columns"), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        CollectionAssert.AreEqual(new[] { "Name", "Size", "Used", "Date", "Online" }, Headings(page));
        Assert.IsFalse(page.Elements().Any(e => e.Text.StartsWith("Hidden:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task HideEmpty_IsForTheRowsThatAreShown()
    {
        var page = await OpenAsync();
        await OpenMenuAsync(page, "Name");
        await TickAsync(page, "(blank) 1");
        await page.ClickAsync("Show only these");
        await page.ClickAsync("Columns");
        await page.ClickAsync("Hide empty");
        CollectionAssert.AreEqual(new[] { "Date" }, Headings(page));
    }

    [TestMethod]
    public async Task Export_HasTheRowsAndColumnsThatAreShown()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        await OpenMenuAsync(page, "Name");
        await TickAsync(page, "Payroll 1");
        await page.ClickAsync("Show only these");
        await page.ClickAsync("Columns");
        foreach (var column in new[] { "Used", "Date" }) await TickAsync(page, column);

        await page.ClickAsync("Copy or save");
        await page.ClickAsync("To paste in a spreadsheet");
        Assert.AreEqual("Name\tSize\tOnline\r\nPayroll\t1,500\tYes\r\n", browser.Content);
        Assert.IsTrue(page.Elements().Any(e => e.Text == "Copied 1 row."));

        await page.ClickAsync("Copy or save");
        await page.ClickAsync("CSV file");
        Assert.AreEqual("Name,Size,Online\r\nPayroll,1500,Yes\r\n", browser.Content);
        Assert.AreEqual("Result1.csv", browser.FileName);
    }

    [TestMethod]
    public void TheLastColumn_CannotBeHidden()
    {
        var result = Result();
        Assert.HasCount(5, result.Shown(GridState.Default.Hide(result.Result.Columns.Select(c => c.Column.ColumnName))));
    }

    [TestMethod]
    public void Excel_HasTheColumnsThatAreShown()
    {
        var excel = Result().ForExcel(new ReportResultLayout { Columns = new() { ["Hidden"] = new ReportColumnLayout { Visible = false } } }, null, GridState.Default.Hide("Size", "Date").Show("Hidden"));
        CollectionAssert.AreEqual(new[] { "Name", "Used", "Online", "Hidden" }, excel.Columns.Select(c => c.Header).ToList());
    }

    [TestMethod]
    public void TheFilterBox_LooksInTheColumnsThatAreShown()
    {
        var result = Result();
        Assert.AreEqual(0, result.Matching("d", GridState.Default.Hide("Name")).Count());
        Assert.AreEqual(1, result.Matching("d", GridState.Default.Hide("Name").Show("Hidden")).Count());
    }

    /// <summary>The cells of the table that is shown.  The ones in a menu have no class</summary>
    private static List<string> Cells(TestPage page) => Visible(page).Where(e => e.Name == "td" && e.Attributes.ContainsKey("class")).Select(e => e.Text.Trim()).ToList();

    private static IEnumerable<TestPage.Element> Visible(TestPage page)
    {
        // The grids are one after the other, and the one that isn't shown is hidden
        var isShown = true;
        foreach (var element in page.Elements())
        {
            if (element.Attributes.GetValueOrDefault("class") as string == "grid") isShown = element.Attributes.GetValueOrDefault("hidden") is not (true or "");
            if (isShown) yield return element;
        }
    }

    private static Task ClickCellAsync(TestPage page, string text) =>
        page.SendAsync(Visible(page).Single(e => e.Name == "button" && e.Attributes.GetValueOrDefault("class") as string == "link" && e.Text == text), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    [TestMethod]
    public async Task GroupBy_ShowsTheGroups_AndTheRowsOfOne()
    {
        var page = await OpenAsync();
        await OpenMenuAsync(page, "Online");
        await page.ClickAsync("Group by this");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "No", "1", "", "1" }, Cells(page));
        Assert.IsTrue(Visible(page).Any(e => e.Name == "span" && e.Text == "3 groups"));

        await page.ClickAsync("Change groups");
        await TickGroupAsync(page, "Size sum");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "1,501.23", "No", "1", "1.23", "", "1", "" }, Cells(page));

        // In the order of the sum, which has to be there on the way back
        await page.ClickAsync("Size sum");
        await page.ClickAsync("Size sum");
        CollectionAssert.AreEqual(new[] { "", "No", "Yes" }, Cells(page).Chunk(3).Select(r => r[0]).ToList());

        await ClickCellAsync(page, "2");
        CollectionAssert.AreEqual(new[] { "Sales", "Payroll" }, Cells(page).Chunk(5).Select(r => r[0]).ToList());
        Assert.IsTrue(Visible(page).Any(e => e.Text == "Online is Yes"));

        await page.ClickAsync("← Back to groups");
        CollectionAssert.AreEqual(new[] { "", "No", "Yes" }, Cells(page).Chunk(3).Select(r => r[0]).ToList());

        await page.SendAsync(page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Stop grouping by Online"), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Assert.HasCount(4, Names(page));
    }

    private static Task TickGroupAsync(TestPage page, string label) =>
        page.SendAsync(page.Elements().Single(e => e.Name == "input" && e.Attributes.GetValueOrDefault("aria-label") as string == label), "onchange", new ChangeEventArgs { Value = true });

    [TestMethod]
    public async Task GroupMenu_MakesEachChangeAsItIsTicked()
    {
        const string nothing = "Tick a column under Group to group by it.";
        var page = await OpenAsync();
        await page.ClickAsync("Group by");
        Assert.IsTrue(page.Elements().Any(e => e.Text.Contains(nothing)));
        await TickGroupAsync(page, "Size sum");
        Assert.HasCount(20, Cells(page), "There is nothing to group by yet");

        await TickGroupAsync(page, "Group by Online");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "1,501.23", "No", "1", "1.23", "", "1", "" }, Cells(page), "With the total that was ticked first");
        Assert.IsFalse(page.Elements().Any(e => e.Text.Contains(nothing)));
        await TickGroupAsync(page, "Size sum");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "No", "1", "", "1" }, Cells(page));

        // What was filtered in the groups is kept
        await page.SendAsync(Visible(page).Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Filter Count"), "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await TickAsync(page, "2 1");
        await page.ClickAsync("Show only these");
        CollectionAssert.AreEqual(new[] { "Yes", "2" }, Cells(page));
        await TickGroupAsync(page, "Size sum");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "1,501.23" }, Cells(page));

        // To group by something else instead, without the rows in between
        await TickGroupAsync(page, "Group by Online");
        CollectionAssert.AreEqual(new[] { "Yes", "2", "1,501.23" }, Cells(page));
        Assert.IsTrue(page.Elements().Any(e => e.Text.Contains(nothing)));
        await TickGroupAsync(page, "Group by Name");
        Assert.IsEmpty(Cells(page), "No name is there twice");
        Assert.IsTrue(Visible(page).Any(e => e.Name == "span" && e.Text == "0 of 4 groups"));
    }

    [TestMethod]
    public async Task Groups_CanBeSaved()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        await OpenMenuAsync(page, "Online");
        await page.ClickAsync("Group by this");
        await page.ClickAsync("Copy or save");
        await page.ClickAsync("CSV file");
        Assert.AreEqual("Online,Count\r\nYes,2\r\nNo,1\r\n,1\r\n", browser.Content);
        Assert.AreEqual("Result1 by Online.csv", browser.FileName);
    }
}
