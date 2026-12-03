using DBADash.PerformanceInsights;
using DBADashGUI.Theme;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    /// <summary>
    /// Where each instance's baseline comes from - see <see cref="BaselineSource"/>.  One choice per instance, used by every baseline that's a median
    /// by default: the Performance tab's charts and insights, the Metrics charts and Object Execution.  Kept until the app is closed.
    /// </summary>
    internal static class BaselineSources
    {
        private static readonly Dictionary<(string Repository, int InstanceID), BaselineSource> Current = new();

        /// <summary>The last one picked for each instance, so it can be gone back to after switching to the default</summary>
        private static readonly Dictionary<(string Repository, int InstanceID), BaselineSource> LastPicked = new();

        /// <summary>An InstanceID is another instance in another repository, which the app can connect to without being closed</summary>
        private static (string Repository, int InstanceID) Key(int instanceId) => (Common.ConnectionString, instanceId);

        public static BaselineSource For(int instanceId) => Current.TryGetValue(Key(instanceId), out var source) ? source : BaselineSource.Default;

        public static BaselineSource LastPickedFor(int instanceId) => LastPicked.TryGetValue(Key(instanceId), out var source) ? source : null;

        public static void Set(int instanceId, BaselineSource source)
        {
            if (instanceId <= 0) return;
            if (!source.IsDefault) LastPicked[Key(instanceId)] = source;
            if (source == For(instanceId)) return;
            Current[Key(instanceId)] = source;
            Changed?.Invoke(instanceId);
        }

        /// <summary>The instance's baseline source was changed.  Raised on the UI thread</summary>
        public static event Action<int> Changed;

        /// <summary>Subscribes to <see cref="Changed"/> until <paramref name="owner"/> is disposed</summary>
        public static void OnChanged(Component owner, Action<int> handler)
        {
            Changed += handler;
            owner.Disposed += (_, _) => Changed -= handler;
        }

        /// <summary>Asks where the instance's baseline should come from.  False when cancelled</summary>
        public static bool Pick(IWin32Window owner, int instanceId)
        {
            using var frm = new BaselineSourceForm(instanceId, For(instanceId));
            if (frm.ShowDialog(owner) != DialogResult.OK) return false;
            Set(instanceId, frm.Source);
            return true;
        }

        /// <summary>The baseline weeks or day for a menu, e.g. "Previous 4 weeks" or "4 weeks before 20 Nov 2026 21:00 on SQL01"</summary>
        public static string MenuText(BaselineSource source)
        {
            var text = source.Describe(InsightWindow.DefaultBaselineWeeks, DateHelper.AppTimeZone);
            // Not a mnemonic, where an instance's name has an ampersand
            return (char.ToUpperInvariant(text[0]) + text[1..]).Replace("&", "&&");
        }

        /// <summary>The baseline's item in a menu of periods to compare to - the median, unless a day was picked</summary>
        public static string CompareMenuText(int instanceId)
        {
            var source = For(instanceId);
            if (source.IsDefault) return "Median of last 4 weeks (same time)";
            var median = source.Day == null ? "Median of " : string.Empty;
            return $"{median}{source.Describe(InsightWindow.DefaultBaselineWeeks, DateHelper.AppTimeZone)} (same time)".Replace("&", "&&");
        }
    }

    /// <summary>
    /// The toolbar button for the baseline lines: the button turns them on and off - for every chart, see
    /// <see cref="PerformanceBaselineCache.ShowBaseline"/> - and its menu has where the baseline comes from.
    /// </summary>
    internal sealed class BaselineButton : ToolStripSplitButton
    {
        private readonly Func<int> getInstanceId;
        private readonly ToolStripMenuItem mnuDefault = new(BaselineSources.MenuText(BaselineSource.Default));
        private readonly ToolStripMenuItem mnuPicked = new() { Visible = false };
        private readonly ToolStripMenuItem mnuPick = new("Another Server or Date...");
        private string notes;

        /// <param name="instanceId">The instance viewed</param>
        public BaselineButton(Func<int> instanceId)
        {
            getInstanceId = instanceId;
            Text = "Baseline";
            AccessibleName = "Baseline";
            DisplayStyle = ToolStripItemDisplayStyle.Image;
            Image = Properties.Resources.Baseline_16x;
            ImageTransparentColor = Color.Magenta;
            ButtonClick += (_, _) => PerformanceBaselineCache.ShowBaseline = !PerformanceBaselineCache.ShowBaseline;
            mnuDefault.Click += (_, _) => Use(BaselineSource.Default);
            mnuPicked.Click += (_, _) => Use(BaselineSources.LastPickedFor(getInstanceId()));
            mnuPick.Click += (_, _) =>
            {
                if (BaselineSources.Pick(Owner?.FindForm(), getInstanceId())) PerformanceBaselineCache.ShowBaseline = true;
            };
            DropDownItems.AddRange(new ToolStripItem[] { mnuDefault, mnuPicked, new ToolStripSeparator(), mnuPick });
            DropDownOpening += (_, _) => UpdateMenu();
            BaselineSources.OnChanged(this, _ => UpdateSource());
            UpdateSource();
        }

        /// <summary>The baseline lines are on</summary>
        public bool Checked => PerformanceBaselineCache.ShowBaseline;

        /// <summary>Added to the tooltip - what the chart's lines are for</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Notes
        {
            get => notes;
            set
            {
                notes = value;
                UpdateSource();
            }
        }

        /// <summary>Shows the source for the instance viewed.  Call when that changes</summary>
        public void UpdateSource()
        {
            if (IsDisposed) return;
            var source = BaselineSources.For(getInstanceId());
            Text = source.IsDefault ? "Baseline" : "Baseline: " + BaselineSources.MenuText(source);
            var period = source.Describe(InsightWindow.DefaultBaselineWeeks, DateHelper.AppTimeZone);
            var line = source.Day == null ? $"the median of the same hours (same time and day of the week) in the {period}" : $"the figures for the same hours on {period}";
            ToolTipText = $"Baseline: a dashed line at {line}.\nDate ranges of up to a week only.  The arrow has where the baseline comes from."
                          + (string.IsNullOrEmpty(notes) ? string.Empty : "\n" + notes);
        }

        private void Use(BaselineSource source)
        {
            if (source == null) return;
            BaselineSources.Set(getInstanceId(), source);
            PerformanceBaselineCache.ShowBaseline = true;
        }

        private void UpdateMenu()
        {
            var instanceId = getInstanceId();
            var current = BaselineSources.For(instanceId);
            var picked = BaselineSources.LastPickedFor(instanceId);
            mnuDefault.Checked = current.IsDefault;
            mnuPicked.Visible = picked != null;
            mnuPicked.Checked = !current.IsDefault;
            if (picked != null) mnuPicked.Text = BaselineSources.MenuText(picked);
            mnuPicked.Enabled = mnuDefault.Enabled = mnuPick.Enabled = instanceId > 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!Checked) return;
            // The themes don't show a toolbar button's checked state, and a split button doesn't have one
            using var pen = new Pen(DashColors.TrimbleBlue);
            var bounds = ButtonBounds;
            e.Graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        }
    }
}
