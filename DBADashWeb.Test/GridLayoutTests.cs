using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Components;
using DBADashWeb.Reports;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Text;
using System.Text.Json;

namespace DBADashWeb.Test;

/// <summary>The order and widths of a grid's columns, and keeping them in the browser</summary>
[TestClass]
public class GridLayoutTests
{
    private static RunResult Result(params string[] columns)
    {
        var table = new DataTable();
        foreach (var column in columns) table.Columns.Add(column.TrimStart('-'), typeof(string));
        table.Rows.Add([.. columns.Select(c => c == "Blank" ? (object)DBNull.Value : c)]);
        var layout = new ReportResultLayout { Columns = columns.Where(c => c.StartsWith('-')).ToDictionary(c => c.TrimStart('-'), _ => new ReportColumnLayout { Visible = false }) };
        return new RunResult(0, new ReportResult(table, layout, "R"), [.. table.Rows.Cast<DataRow>()], new Dictionary<string, LinkColumnInfo>(), new Dictionary<string, string>(), new HashSet<string>());
    }

    private static string Shown(GridState state, params string[] columns) => string.Concat(Result(columns).Shown(state).Select(c => c.Column.ColumnName));

    [TestMethod]
    [DataRow(0, 2, "BCA")]
    [DataRow(2, 0, "CAB")]
    [DataRow(1, 1, "ABC")]
    [DataRow(0, 3, "ABC")]
    [DataRow(-1, 0, "ABC")]
    public void Move(int from, int to, string expected) => Assert.AreEqual(expected, Shown(new GridState { Layout = GridLayout.Default.Move(["A", "B", "C"], from, to) }, "A", "B", "C"));

    [TestMethod]
    public void Move_KeepsTheNumberThatAreFrozen()
    {
        var layout = new GridLayout { FrozenTo = "B" };
        Assert.AreEqual("A", layout.Move(["A", "B", "C"], 1, 0).FrozenTo);
        Assert.AreEqual("C", layout.Move(["A", "B", "C"], 1, 2).FrozenTo);
    }

    [TestMethod]
    public void Frozen_IsOfTheColumnsThatAreLeft_IfTheLastIsHidden()
    {
        var result = Result("A", "B", "C", "D");
        var state = new GridState { Layout = new GridLayout { FrozenTo = "C" } };
        Assert.AreEqual(3, result.Frozen(state));
        Assert.AreEqual(2, result.Frozen(state.Hide("C")));
        Assert.AreEqual(1, result.Frozen(state.Hide("B", "C")));
        Assert.AreEqual(2, result.Frozen(state with { Empty = new HashSet<string> { "C" } }));
        Assert.AreEqual(0, result.Frozen(state.Hide("A", "B", "C")));
        Assert.AreEqual(0, result.Frozen(new GridState { Layout = new GridLayout { FrozenTo = "Gone" } }));
        Assert.AreEqual(0, result.Frozen(GridState.Default));
    }

    [TestMethod]
    public void Order_LeavesRoomForColumnsThatAreNew()
    {
        var state = new GridState { Layout = new GridLayout { Order = ["C", "Gone", "A", "B", "A"] } };
        Assert.AreEqual("CAB", Shown(state, "A", "B", "C"));
        Assert.AreEqual("NCABX", Shown(state, "N", "A", "B", "X", "C"), "After the one it follows, or first");
    }

    [TestMethod]
    public void HiddenAndAdded_StayAsTheyWereChosen_IfTheReportChanges()
    {
        var state = GridState.Default.Hide("A").Show("C");
        Assert.AreEqual("BC", Shown(state, "A", "B", "-C"));
        Assert.AreEqual("BC", Shown(state, "-A", "B", "C"));
        Assert.IsTrue(state.Show("A").Hide("C").Layout.IsDefault);
    }

    [TestMethod]
    public void Resize_HasLimits()
    {
        var layout = GridLayout.Default.Resize("A", 1).Resize("B", 99999).Resize("C", 120);
        CollectionAssert.AreEqual(new[] { 30, 2000, 120 }, layout.Widths.Values.ToList());
        Assert.IsTrue(layout.Resize("A", null).Resize("B", null).Resize("C", null).IsDefault);
    }

    [TestMethod]
    public void Json_IsReadBack()
    {
        var layout = new GridLayout { Hidden = new HashSet<string> { "A" }, Added = new HashSet<string> { "B" }, Order = ["C", "B"], Widths = new Dictionary<string, int> { ["C"] = 50 }, FrozenTo = "C" };
        Assert.AreEqual(layout.ToJson(), GridLayout.FromJson(layout.ToJson())!.ToJson());
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("nonsense")]
    [DataRow("{\"Widths\":{\"A\":\"wide\"}}")]
    [DataRow("{\"Hidden\":[null]}")]
    public void Json_CanBeAnything(string json) => Assert.IsNull(GridLayout.FromJson(json));

    [TestMethod]
    public void Json_HasTheSameLimits() => Assert.AreEqual(30, GridLayout.FromJson("{\"Widths\":{\"A\":-5}}")!.Widths["A"]);

    /// <summary>A browser that keeps layouts</summary>
    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        private sealed class Text(string text) : IJSStreamReference
        {
            public long Length => text.Length;
            public ValueTask<Stream> OpenReadStreamAsync(long maxAllowedSize, CancellationToken token) => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)));
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public Dictionary<string, JsonElement> Kept { get; } = [];
        public string? Raw { get; init; }

        /// <summary>The widths and number frozen that it was given last</summary>
        public (int?[] Widths, int Frozen)? LaidOut { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            object? result = null;
            switch (identifier)
            {
                case "import":
                    result = this;
                    break;
                case "recallLayouts":
                    result = new Text(Raw ?? JsonSerializer.Serialize(Kept));
                    break;
                case "rememberLayout" when args![1] is string layout:
                    Kept[(string)args[0]!] = JsonSerializer.Deserialize<JsonElement>(layout);
                    break;
                case "rememberLayout":
                    Kept.Remove((string)args![0]!);
                    break;
                case "layOut":
                    LaidOut = ((int?[])args![1]!, (int)args[2]!);
                    break;
            }
            return ValueTask.FromResult((T)result!);
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GridPage : ComponentBase
    {
        private RunResult result = Result("A", "B", "Blank", "-D");
        public static GridPage Current { get; private set; } = null!;
        public static ReportGrid Grid { get; private set; } = null!;

        [Inject] public GridLayouts Layouts { get; set; } = null!;

        protected override async Task OnInitializedAsync()
        {
            Current = this;
            await Layouts.LoadAsync();
        }

        /// <summary>As it is loaded again, with something in the column that had nothing</summary>
        public void Refresh(object blank)
        {
            result = Result("A", "B", "Blank", "-D");
            result.Rows[0]["Blank"] = blank;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<ReportGrid>(0);
            builder.AddComponentParameter(1, nameof(ReportGrid.Result), result);
            builder.AddComponentParameter(2, nameof(ReportGrid.LayoutName), "Report");
            builder.AddComponentReferenceCapture(3, g => Grid = (ReportGrid)g);
            builder.CloseComponent();
        }
    }

    private static Task<TestPage> OpenAsync(Browser browser) =>
        TestPage.OpenAsync<GridPage>(services => services.AddSingleton<PageScript>().AddSingleton<GridLayouts>().AddSingleton<PageErrors>().AddSingleton<IJSRuntime>(browser));

    private static string Headings(TestPage page) => string.Join(",", page.Elements().Where(e => e.Name == "th").Select(e => e.Text.Trim()));

    private static string View(TestPage page) => page.Elements().First(e => e.Name == "tr").Attributes["data-view"]!.ToString()!;

    private static async Task ChooseAsync(TestPage page, string column, string button)
    {
        await page.SendAsync(page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Filter " + column), "onclick", new MouseEventArgs());
        await page.ClickAsync(button);
    }

    private static async Task SetWidthAsync(TestPage page, string column, string expected, string width)
    {
        await page.SendAsync(page.Elements().Single(e => e.Attributes.GetValueOrDefault("aria-label") as string == "Filter " + column), "onclick", new MouseEventArgs());
        var box = page.Elements().Single(e => e.Attributes.GetValueOrDefault("placeholder") as string == "Automatic");
        Assert.AreEqual(expected, box.Attributes.GetValueOrDefault("value")?.ToString() ?? string.Empty);
        await page.SendAsync(box, "oninput", new ChangeEventArgs { Value = width });
        await page.SendAsync(page.Elements().Last(e => e.Name == "form"), "onsubmit", EventArgs.Empty);
    }

    [TestMethod]
    public async Task AWidth_CanBeTyped()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        await SetWidthAsync(page, "B", "", "150");
        CollectionAssert.AreEqual(new int?[] { null, 150, null }, browser.LaidOut!.Value.Widths);
        await SetWidthAsync(page, "B", "150", "5");
        CollectionAssert.AreEqual(new int?[] { null, 30, null }, browser.LaidOut!.Value.Widths);
        await SetWidthAsync(page, "B", "30", "");
        CollectionAssert.AreEqual(new int?[] { null, null, null }, browser.LaidOut!.Value.Widths);
        Assert.IsEmpty(browser.Kept);
    }

    [TestMethod]
    public async Task Layout_IsThereNextTime()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        Assert.IsNull(browser.LaidOut, "There is nothing to do until there is a layout");

        await ChooseAsync(page, "A", "Move right");
        Assert.AreEqual("B,A,Blank", Headings(page));
        await ChooseAsync(page, "B", "Freeze to here");
        await page.Dispatcher.InvokeAsync(() => GridPage.Grid.ResizeColumn(View(page), 1, 90));
        await page.Dispatcher.InvokeAsync(() => GridPage.Grid.MoveColumn(View(page), 2, 1));
        Assert.AreEqual("B,Blank,A", Headings(page));
        CollectionAssert.AreEqual(new int?[] { null, null, 90 }, browser.LaidOut!.Value.Widths);
        Assert.AreEqual(1, browser.LaidOut.Value.Frozen);

        var next = await OpenAsync(browser);
        Assert.AreEqual("B,Blank,A", Headings(next));

        await SetWidthAsync(next, "A", "90", "");
        await ChooseAsync(next, "B", "Unfreeze");
        Assert.AreEqual((0, 0), (browser.LaidOut.Value.Widths.Count(w => w != null), browser.LaidOut.Value.Frozen));
        await next.ClickAsync("Columns");
        await next.ClickAsync("Reset");
        Assert.AreEqual("A,B,Blank", Headings(next));
        Assert.IsEmpty(browser.Kept);
    }

    [TestMethod]
    public async Task HideEmpty_IsOnlyForNow()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        await page.ClickAsync("Columns");
        await page.ClickAsync("Hide empty");
        Assert.AreEqual("A,B", Headings(page));
        Assert.IsEmpty(browser.Kept);
        Assert.AreEqual("A,B,Blank", Headings(await OpenAsync(browser)));
    }

    [TestMethod]
    public async Task HideEmpty_ShowsAColumnAgain_OnceItHasSomething()
    {
        var page = await OpenAsync(new Browser());
        await page.ClickAsync("Columns");
        await page.ClickAsync("Hide empty");
        await page.Dispatcher.InvokeAsync(() => GridPage.Current.Refresh(DBNull.Value));
        Assert.AreEqual("A,B", Headings(page));
        await page.Dispatcher.InvokeAsync(() => GridPage.Current.Refresh("Something"));
        Assert.AreEqual("A,B,Blank", Headings(page));
    }

    [TestMethod]
    public async Task HidingTheLastFrozenColumn_LeavesTheOthers()
    {
        var browser = new Browser();
        var page = await OpenAsync(browser);
        await ChooseAsync(page, "B", "Freeze to here");
        await ChooseAsync(page, "B", "Hide column");
        Assert.AreEqual(1, browser.LaidOut!.Value.Frozen);
        await ChooseAsync(page, "A", "Unfreeze");
        Assert.AreEqual(0, browser.LaidOut!.Value.Frozen);
    }

    [TestMethod]
    public async Task ADrag_IsIgnored_IfTheColumnsHaveChangedSince()
    {
        var page = await OpenAsync(new Browser());
        var view = View(page);
        await ChooseAsync(page, "A", "Hide column");
        await page.Dispatcher.InvokeAsync(() => GridPage.Grid.MoveColumn(view, 0, 1));
        Assert.AreEqual("B,Blank", Headings(page));
    }

    [TestMethod]
    public async Task WhatIsKept_CanBeDamaged()
    {
        Assert.AreEqual("A,B,Blank", Headings(await OpenAsync(new Browser { Raw = "[1" })));
        Assert.AreEqual("B,Blank", Headings(await OpenAsync(new Browser { Raw = "{\"Other\":5,\"Report\":{\"Hidden\":[\"A\"]}}" })));
    }
}
