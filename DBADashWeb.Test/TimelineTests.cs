using DBADash.Timeline;
using DBADashWeb.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The timeline, without a page or a repository</summary>
[TestClass]
public class TimelineTests
{
    private static readonly DateTime From = new(2026, 6, 1, 0, 0, 0);
    private static readonly DateTime To = From.AddHours(10);

    private static DataTable Runs(params (string Job, double Start, double Finish, int Executions)[] runs)
    {
        var table = new DataTable();
        foreach (var (name, type) in new[] { ("name", typeof(string)), ("step_id", typeof(int)), ("RunDateTime", typeof(DateTime)), ("FinishDateTime", typeof(DateTime)), ("RunDurationSec", typeof(int)), ("Executions", typeof(int)), ("instance_id", typeof(int)) }) table.Columns.Add(name, type);
        foreach (var run in runs) table.Rows.Add(run.Job, 0, From.AddHours(run.Start), From.AddHours(run.Finish), (int)((run.Finish - run.Start) * 3600), run.Executions, DBNull.Value);
        return table;
    }

    /// <summary>A job for each name, running from 04:00 to 06:00 in the middle of the period</summary>
    private static async Task<TimelineDrawing> OpenAsync(params string[] jobs)
    {
        var drawing = new TimelineDrawing(() => To, TestAccess.Queue());
        await drawing.ResizeAsync(1000, 400, 1);
        await drawing.ChangeAsync(view => view.SetData(JobTimelineModel.FromBars(jobs.Select((name, i) => new TimelineBar
        {
            JobId = new Guid(i + 1, 0, 0, new byte[8]), JobName = name, Start = From.AddHours(4), End = From.AddHours(6), DurationSec = 7200, Status = i == 0 ? RunStatus.Failed : RunStatus.Succeeded, Executions = 1, HistoryId = i + 1, InstanceId = 1
        }), 1), From, To));
        return drawing;
    }

    private static TimelineInput Input(string kind, double x, double y, double amount = 0, bool control = false, string? key = null) => new(kind, x, y, false, control, amount, key);

    private static (double X, double Y) Middle(TimelineDrawing drawing, int job)
    {
        var bar = drawing.View.BarRect(FindBar(drawing, job));
        return (bar.MidX, bar.MidY);
    }

    private static TimelineBar FindBar(TimelineDrawing drawing, int job)
    {
        TimelineBar? found = null;
        var selected = drawing.View.SelectedBar;
        drawing.View.SelectBar(b => { if (b.HistoryId == job) found = b; return false; });
        if (selected != null) drawing.View.SetSelectedBar(selected);
        return found!;
    }

    [TestMethod]
    public async Task Picture_IsTheSizeOfThePageAndInItsTheme()
    {
        await using var drawing = await OpenAsync("Backup");
        await drawing.ResizeAsync(1000, 400, 1.5);
        var (light, width, height) = await drawing.DrawAsync();
        Assert.AreEqual((1500, 600), (width, height));
        await drawing.ChangeAsync(view => view.Theme = TimelineTheme.Dark);
        var (dark, _, _) = await drawing.DrawAsync();
        using var lightImage = SKBitmap.Decode(light);
        using var darkImage = SKBitmap.Decode(dark);
        Assert.AreEqual((1500, 600), (lightImage.Width, lightImage.Height));
        Assert.IsTrue(lightImage.GetPixel(1400, 400).Red > 200 && darkImage.GetPixel(1400, 400).Red < 80);
    }

    [TestMethod]
    public async Task Size_IsLimited()
    {
        await using var drawing = await OpenAsync("Backup");
        await drawing.ResizeAsync(1e9, 1e9, 100);
        Assert.IsTrue((long)drawing.View.Width * drawing.View.Height <= 12_100_000);
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, -5, 0 }) await drawing.ResizeAsync(bad, 300, 1);
        await drawing.ResizeAsync(300, 200, double.NaN);
        Assert.AreEqual((300, 200), (drawing.View.Width, drawing.View.Height));
        await drawing.ResizeAsync(1e9, 100, 1);
        using var saved = SKBitmap.Decode(await drawing.SaveAsync());
        Assert.IsTrue((long)saved.Width * saved.Height <= 40_000_000);
    }

    [TestMethod]
    public async Task Pointing_SaysWhatIsThereWithoutChangingThePicture()
    {
        await using var drawing = await OpenAsync("<b>Backup</b>", "ETL");
        drawing.View.BarActivated += (_, _) => { };
        var (before, _, _) = await drawing.DrawAsync();
        var (x, y) = Middle(drawing, 1);

        var tip = drawing.Tip(x, y)!;
        Assert.AreEqual("<b>Backup</b>", tip.Title, "The page shows it as text");
        Assert.AreEqual("Failed", tip.Rows.Single(r => r.Label == "Status").Value);
        Assert.AreEqual("hand", tip.Cursor);
        Assert.IsNotNull(tip.Hint);
        StringAssert.StartsWith(tip.Time, "01 Jun 05:00");
        var empty = drawing.Tip(x, 330)!;
        Assert.IsNull(empty.Title);
        Assert.IsNotNull(empty.Time);
        Assert.AreEqual("ETL", drawing.Tip(5, Middle(drawing, 2).Y)!.Title, "The name of the row, which may be cut short");
        Assert.IsNull(drawing.Tip(double.NaN, 5));

        CollectionAssert.AreEqual(before, (await drawing.DrawAsync()).Image);
    }

    [TestMethod]
    public async Task DraggingAcrossTheTimes_ZoomsToThem()
    {
        await using var drawing = await OpenAsync("Backup");
        var bar = drawing.View.BarRect(FindBar(drawing, 1));
        await drawing.InputAsync([Input("down", bar.Left, 10), Input("move", bar.MidX, 12), Input("up", bar.Right, 10)]);

        Assert.IsTrue(drawing.View.IsZoomed);
        Assert.IsTrue(Math.Abs((drawing.View.ViewFrom - From.AddHours(4)).TotalMinutes) < 3, $"{drawing.View.ViewFrom}");
        Assert.IsTrue(Math.Abs((drawing.View.ViewTo - From.AddHours(6)).TotalMinutes) < 3, $"{drawing.View.ViewTo}");
        await drawing.InputAsync([Input("key", 0, 0, key: "ResetZoom")]);
        Assert.IsFalse(drawing.View.IsZoomed);
        await drawing.InputAsync([Input("wheel", 700, 200, 2, control: true)]);
        Assert.IsTrue(drawing.View.IsZoomed);
    }

    [TestMethod]
    public async Task Runs_AreSelectedAndOpened()
    {
        await using var drawing = await OpenAsync("Backup", "ETL");
        TimelineBar? opened = null;
        drawing.View.BarActivated += (_, bar) => opened = bar;
        var (x, y) = Middle(drawing, 2);

        await drawing.InputAsync([Input("down", x, y), Input("up", x, y)]);
        Assert.AreEqual("ETL", drawing.Selection!.Title);
        Assert.AreEqual("Execution details", drawing.Selection.Action);
        Assert.IsNull(opened);
        await drawing.InputAsync([Input("double", x, y)]);
        Assert.AreEqual(2, opened!.HistoryId);
        opened = null;
        await drawing.InputAsync([Input("key", 0, 0, key: "Enter")]);
        Assert.AreEqual(2, opened!.HistoryId);
        await drawing.InputAsync([Input("key", 0, 0, key: "Escape")]);
        Assert.IsNull(drawing.Selection);
    }

    [TestMethod]
    public async Task AnythingElseFromTheBrowser_DoesNothing()
    {
        await using var drawing = await OpenAsync("Backup");
        await drawing.InputAsync([
            Input("down", double.NaN, 0), Input("move", 1e300, -1e300), Input("up", 1e300, 1e300), Input("wheel", 5, 5, double.PositiveInfinity), Input("wheel", 5, 5, 1e300, control: true),
            Input("key", 0, 0, key: "99"), Input("key", 0, 0, key: "Delete"), Input("key", 0, 0), Input("shift", 0, 0), Input("", 0, 0)]);
        Assert.IsTrue((await drawing.DrawAsync()).Image.Length > 0);
        Assert.IsTrue(drawing.View.ViewFrom >= From && drawing.View.ViewTo <= To);
    }

    /// <summary>The page can go while it is being drawn</summary>
    [TestMethod]
    public async Task Closing_WaitsForWhatIsUsingIt()
    {
        var drawing = await OpenAsync("Backup");
        var drawn = Enumerable.Range(0, 5).Select(_ => drawing.DrawAsync()).ToList();
        await drawing.DisposeAsync();
        await drawing.DisposeAsync();
        foreach (var one in drawn)
        {
            try
            {
                await one;
            }
            catch (OperationCanceledException)
            {
                // It was closed first
            }
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => drawing.ChangeAsync(_ => { }));
    }

    [TestMethod]
    public void Detail_ReplacesWhatItCovers()
    {
        // Merged over the whole period, but the detail for 04:00 to 06:00 has two runs in that, one of them still going after it
        var whole = Runs(("ETL", 1, 9, 10), ("Backup", 1, 2, 1), ("Backup", 4.5, 5, 1));
        var combined = TimelineData.Combine(whole, Runs(("ETL", 4.2, 4.4, 1), ("ETL", 5, 9.1, 1), ("Backup", 4.5, 5, 1)), From.AddHours(4), From.AddHours(6));
        string Bars(string job) => string.Join(", ", combined.AsEnumerable().Where(r => (string)r["name"] == job).OrderBy(r => r["RunDateTime"]).Select(r => $"{((DateTime)r["RunDateTime"] - From).TotalHours:0.#}-{((DateTime)r["FinishDateTime"] - From).TotalHours:0.#}"));

        Assert.AreEqual("1-4, 4.2-4.4, 5-9.1", Bars("ETL"), "Nothing from 6 to 9, as the detail has that");
        Assert.AreEqual("1-2, 4.5-5", Bars("Backup"));
        Assert.AreEqual("6-9", string.Join(", ", TimelineData.Combine(Runs(("ETL", 5, 9, 10)), Runs(), From.AddHours(4), From.AddHours(6)).AsEnumerable().Select(r => $"{((DateTime)r["RunDateTime"]).Hour}-{((DateTime)r["FinishDateTime"]).Hour}")));
    }

    [TestMethod]
    public void TooManyRuns_AreMergedMore()
    {
        Assert.IsNull(TimelineData.WiderGap(TimelineData.MaxBars, 5));
        Assert.IsTrue(TimelineData.WiderGap(TimelineData.MaxBars * 4, 10) >= 40);
        Assert.IsTrue(TimelineData.WiderGap(TimelineData.MaxBars + 1, 0) > 0);
        Assert.IsNull(TimelineData.MergedText(5, false, false));
        StringAssert.Contains(TimelineData.MergedText(5, true, true), "Too many");
    }

    /// <summary>A time that the clocks skip is taken as the time they skip to</summary>
    [TestMethod]
    public void TimeInView_CanBeWhereTheClocksChange()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");
        bool ToUtc(DateTime local, out DateTime utc)
        {
            utc = zone.IsInvalidTime(local) ? default : TimeZoneInfo.ConvertTimeToUtc(local, zone);
            return !zone.IsInvalidTime(local);
        }

        Assert.IsTrue(TimelineData.TryViewToUtc(new DateTime(2026, 3, 29, 1, 20, 30), new DateTime(2026, 3, 29, 3, 0, 0), ToUtc, out var from, out var to));
        Assert.AreEqual((new DateTime(2026, 3, 29, 1, 0, 0), new DateTime(2026, 3, 29, 2, 0, 0)), (from, to));
    }
}
