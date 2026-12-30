using DBADash.Timeline;
using DBADashWeb.Data;
using SkiaSharp;
using System.Drawing;

namespace DBADashWeb.Viewers;

/// <summary>Something done to a timeline in the browser.  It could be anything, so isn't to be trusted</summary>
/// <param name="X">In the page's pixels, from the left of the timeline.  Y is from the top</param>
/// <param name="Amount">How far the wheel was turned</param>
/// <param name="Key">A <see cref="TimelineKey"/></param>
public sealed record TimelineInput(string Kind, double X, double Y, bool Shift, bool Control, double Amount, string? Key);

/// <summary>What to say about the place pointed at</summary>
/// <param name="Time">And what was happening then.  Null if it isn't at a time</param>
/// <param name="Color">The status, as #RRGGBB</param>
public sealed record TimelineTip(string Cursor, string? Time, string? Title, string? Color, IReadOnlyList<GraphTipRow> Rows, string? Hint);

/// <summary>The bar that is selected</summary>
/// <param name="Action">What opening it shows, or null if it can't be</param>
public sealed record TimelineSelection(string Title, string Details, string? Action);

/// <summary>
/// The Windows app's timeline for a page: a picture of it, and what is done to it.  It is drawn away from the page's thread, and can only be used
/// by one thing at a time, so everything that changes it goes through here.
/// </summary>
public sealed class TimelineDrawing : IAsyncDisposable
{
    private const int MaxWidth = 4000, MaxHeight = 3000;
    private const double MaxPixels = 12_000_000;

    /// <summary>More pixels than the picture on the page, as it has all of the rows</summary>
    private const int MaxSavedPixels = 40_000_000;

    private readonly DrawingQueue queue;
    private readonly SemaphoreSlim inUse = new(1);
    private readonly CancellationTokenSource closed = new();
    private readonly TaskCompletionSource sized = new();
    private TimelineBar? selected;
    private double scale = 1;

    /// <param name="now">The current time, in the time zone the runs are in</param>
    public TimelineDrawing(Func<DateTime> now, DrawingQueue queue)
    {
        this.queue = queue;
        View = new TimelineView(now);
        View.Invalidated += (_, _) => NeedsDrawing?.Invoke();
    }

    /// <summary>To read from.  Change it with <see cref="ChangeAsync"/></summary>
    public TimelineView View { get; }

    public TimelineSelection? Selection { get; private set; }

    /// <summary>It would look different now</summary>
    public event Action? NeedsDrawing;

    /// <summary>Makes a change, once nothing else is using it</summary>
    public async Task ChangeAsync(Action<TimelineView> change)
    {
        await inUse.WaitAsync(closed.Token);
        try
        {
            change(View);
            Select();
        }
        finally
        {
            inUse.Release();
        }
    }

    private void Select()
    {
        if (ReferenceEquals(selected, View.SelectedBar)) return;
        selected = View.SelectedBar;
        Selection = selected == null ? null : new TimelineSelection(selected.JobName, string.Join("  ·  ", View.BarDetails(selected).Select(d => d.Item2 == null ? d.Item1 : $"{d.Item1}: {d.Item2}")),
            selected.IsSingleExecution && View.CanActivate ? View.BarActivatedText : null);
    }

    /// <summary>Waits until there is a size to draw it at, as how much detail to load depends on it.  Not for ever, in case the browser doesn't say</summary>
    public async Task WaitForSizeAsync(CancellationToken token) => await Task.WhenAny(sized.Task, Task.Delay(TimeSpan.FromSeconds(5), token));

    /// <param name="width">In the page's pixels, as the height is</param>
    /// <param name="pixelRatio">The screen's pixels for each of the page's</param>
    public async Task ResizeAsync(double width, double height, double pixelRatio)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1) return;
        (width, height) = (Math.Clamp(width, 100, MaxWidth), Math.Clamp(height, 100, MaxHeight));
        var ratio = Math.Min(double.IsFinite(pixelRatio) ? Math.Clamp(pixelRatio, 1, 4) : 1, Math.Sqrt(MaxPixels / (width * height)));
        await ChangeAsync(view =>
        {
            scale = ratio;
            view.Resize((int)Math.Round(width * ratio), (int)Math.Round(height * ratio), (float)ratio);
        });
        sized.TrySetResult();
    }

    public async Task<(byte[] Image, int Width, int Height)> DrawAsync()
    {
        await inUse.WaitAsync(closed.Token);
        try
        {
            return await queue.RunAsync(() =>
            {
                var (width, height) = (Math.Max(1, View.Width), Math.Max(1, View.Height));
                using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
                View.Draw(surface.Canvas, width, height);
                using var pixels = surface.PeekPixels()!;
                // Drawn many times a second while it is dragged, so being quick matters more than being small
                using var data = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1))!;
                return (data.ToArray(), width, height);
            }, closed.Token);
        }
        finally
        {
            inUse.Release();
        }
    }

    /// <summary>All of the rows, as a PNG</summary>
    public async Task<byte[]> SaveAsync()
    {
        await inUse.WaitAsync(closed.Token);
        try
        {
            return await queue.RunAsync(() =>
            {
                using var image = View.DrawAll(MaxSavedPixels / Math.Max(1, View.Width));
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                return data.ToArray();
            }, closed.Token);
        }
        finally
        {
            inUse.Release();
        }
    }

    /// <summary>Does what was done in the browser, in order</summary>
    /// <returns>The pointer to show</returns>
    public async Task<string> InputAsync(IEnumerable<TimelineInput> inputs)
    {
        await ChangeAsync(view =>
        {
            foreach (var input in inputs) Input(view, input);
        });
        return Name(View.Cursor);
    }

    private void Input(TimelineView view, TimelineInput input)
    {
        if (At(input.X, input.Y) is not { } at) return;
        var pointer = new TimelinePointer(at.X, at.Y, TimelineButton.Left, input.Shift, input.Control);
        switch (input.Kind)
        {
            case "down":
                view.PointerDown(pointer);
                break;
            case "move":
                view.PointerMove(pointer);
                break;
            case "up":
                view.PointerUp(pointer);
                view.PointerLeave(); // What is pointed at is shown by the page
                break;
            case "double":
                view.DoubleClick(pointer);
                break;
            case "wheel" when double.IsFinite(input.Amount):
                view.Wheel(pointer, Math.Clamp(input.Amount, -20, 20));
                view.PointerLeave();
                break;
            case "key" when Enum.TryParse<TimelineKey>(input.Key, out var key) && Enum.IsDefined(key):
                view.Press(key);
                break;
            case "focus" or "blur":
                view.IsFocused = input.Kind == "focus";
                break;
        }
    }

    private Point? At(double x, double y) => !double.IsFinite(x) || !double.IsFinite(y) ? null
        : new Point((int)Math.Clamp(x * scale, -100_000, 100_000), (int)Math.Clamp(y * scale, -100_000, 100_000));

    /// <summary>Null if it is busy: the browser asks again as the pointer moves</summary>
    public TimelineTip? Tip(double x, double y)
    {
        if (At(x, y) is not { } at || !inUse.Wait(0)) return null;
        try
        {
            var time = View.TimeAt(at) is { } t ? string.Join("  ·  ", new[] { View.TimeText(t), View.RunningText(t), View.CpuText(t) }.Where(s => s != null)) : null;
            var cursor = Name(View.CursorAt(at));
            if (View.BarAt(at) is { } bar)
            {
                var color = View.TipColor(bar);
                return new TimelineTip(cursor, time, bar.JobName, $"#{color.R:X2}{color.G:X2}{color.B:X2}", [.. View.BarDetails(bar).Select(d => new GraphTipRow(d.Item1, d.Item2 ?? string.Empty, null))], View.Hint(bar));
            }
            return new TimelineTip(cursor, time, View.LabelAt(at)?.Label, null, [], null);
        }
        finally
        {
            inUse.Release();
        }
    }

    private static string Name(TimelineCursor cursor) => cursor.ToString().ToLowerInvariant();

    public async ValueTask DisposeAsync()
    {
        if (closed.IsCancellationRequested) return;
        await closed.CancelAsync();
        await inUse.WaitAsync();
        View.Dispose();
    }
}
