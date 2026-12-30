using DBADashSharedGUI;
using SkiaSharp;
using System.Drawing;

namespace DBADash.Timeline
{
    public enum TimelineButton
    {
        None,
        Left,
        Right
    }

    /// <summary>Where the pointer is on the timeline, in its pixels, and what is held down</summary>
    public readonly record struct TimelinePointer(int X, int Y, TimelineButton Button = TimelineButton.None, bool Shift = false, bool Control = false)
    {
        public Point Location => new(X, Y);
    }

    /// <summary>What a key does on the timeline</summary>
    public enum TimelineKey
    {
        ZoomIn,
        ZoomOut,
        ResetZoom,
        Left,
        Right,
        Up,
        Down,
        PageUp,
        PageDown,
        PreviousBar,
        NextBar,
        Space,
        Enter,
        Escape
    }

    public enum TimelineCursor
    {
        Default,

        /// <summary>Over something to click</summary>
        Hand,

        /// <summary>Over the axis, where dragging picks a range</summary>
        Range,

        /// <summary>Dragging the rows and the time</summary>
        Move,

        /// <summary>Dragging a job's runs</summary>
        Shift,

        /// <summary>Over the edge of the names</summary>
        Splitter
    }

    /// <summary>The timeline's colours, apart from those of the statuses</summary>
    public sealed record TimelineTheme(bool IsDark, Color Back, Color Label, Color Grid, Color TipBack, Color TipFore)
    {
        public static readonly TimelineTheme Light = new(false, DashColors.White, DashColors.TrimbleBlueDark, DashColors.TrimbleBlueDark, DashColors.TrimbleBlue, DashColors.White);
        public static readonly TimelineTheme Dark = new(true, DashColors.Gray8, DashColors.White, DashColors.White, DashColors.TrimbleGray, DashColors.White);
    }

    internal static class ColorExtensions
    {
        public static SKColor ToSKColor(this Color color) => new(color.R, color.G, color.B, color.A);
    }
}
