namespace DBADashGUI.Charts
{
    /// <summary>
    /// The text sizes charts are drawn with.  The host decides: the DBA Dash GUI has settings for them, and any other host
    /// gets the defaults.
    /// </summary>
    public static class ChartFonts
    {
        public const float DefaultSize = 14f;

        public static Func<float> GetAxisLabelSize { get; set; } = () => DefaultSize;

        public static Func<float> GetAxisNameSize { get; set; } = () => DefaultSize;

        public static float AxisLabelSize => GetAxisLabelSize();

        public static float AxisNameSize => GetAxisNameSize();
    }
}
