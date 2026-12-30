using DBADash.PerformanceInsights;
using DBADashGUI.Controls;
using DBADashGUI.Theme;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    internal enum InsightSeverity
    {
        Info,
        Warning,
        Critical
    }

    /// <summary>A single insight (issue or observation) shown as a card. Text supports markdown-style [text](url) links.</summary>
    internal sealed class Insight
    {
        public InsightSeverity Severity { get; }
        public string Text { get; }

        /// <summary>Optional in-app actions keyed by the <c>action:&lt;key&gt;</c> links used in <see cref="Text"/>.</summary>
        public IReadOnlyDictionary<string, Action> Actions { get; }

        /// <summary>Optional hover tooltips keyed by the full link url (e.g. <c>action:&lt;key&gt;</c>) used in <see cref="Text"/>.</summary>
        public IReadOnlyDictionary<string, string> Tooltips { get; }

        /// <summary>True for a general summary shown when no issues were detected - not counted as an insight.</summary>
        public bool IsSummary { get; init; }

        /// <summary>A card from the insights that are shared with the web app</summary>
        /// <param name="open">Opens one of its links</param>
        public static Insight From(PerformanceInsightItem item, Action<InsightLink> open)
        {
            var severity = item.Level switch
            {
                InsightLevel.Critical => InsightSeverity.Critical,
                InsightLevel.Warning => InsightSeverity.Warning,
                _ => InsightSeverity.Info
            };
            return new Insight(severity, item.Text,
                item.Links.Where(l => l.Tooltip == null).ToDictionary(l => l.Key, l => new Action(() => open(l)), StringComparer.OrdinalIgnoreCase),
                item.Links.Where(l => l.Tooltip != null).ToDictionary(l => InsightCard.ActionScheme + l.Key, l => l.Tooltip, StringComparer.OrdinalIgnoreCase))
            { IsSummary = item.IsSummary };
        }

        public Insight(InsightSeverity severity, string text, IReadOnlyDictionary<string, Action> actions = null, IReadOnlyDictionary<string, string> tooltips = null)
        {
            Severity = severity;
            Text = text;
            Actions = actions;
            Tooltips = tooltips;
        }
    }

    /// <summary>
    /// A vertical stack of <see cref="InsightCard"/>s. Implements <see cref="IThemedControl"/> so theming doesn't
    /// overwrite the cards' severity colours - the cards keep their pale severity background in either theme.
    /// </summary>
    internal sealed class InsightsPanel : FlowLayoutPanel, IThemedControl
    {
        private Font boldFont;

        public InsightsPanel()
        {
            Dock = DockStyle.Top;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10, 8, 10, 10);
        }

        /// <summary>Replace the cards with one per insight, in the order given.</summary>
        public void SetInsights(IEnumerable<Insight> insights)
        {
            SuspendLayout();
            try
            {
                ClearInsights();
                foreach (var insight in insights)
                {
                    Controls.Add(CreateCard(insight));
                }
                InsightCard.FitToWidth(this);
            }
            finally
            {
                ResumeLayout(true);
            }
            ApplyTheme(ThemeExtensions.CurrentTheme);
        }

        /// <summary>Remove (and dispose) all the cards.</summary>
        public void ClearInsights()
        {
            while (Controls.Count > 0)
            {
                var card = Controls[^1];
                InsightCard.ReleaseActiveControl(card);
                Controls.RemoveAt(Controls.Count - 1);
                card.Dispose();
            }
        }

        private InsightCard CreateCard(Insight insight)
        {
            var icon = insight.Severity switch
            {
                InsightSeverity.Critical => InsightCard.CardIcon.Critical,
                InsightSeverity.Warning => InsightCard.CardIcon.Warning,
                _ => InsightCard.CardIcon.Information
            };
            var textColor = InsightCard.TextFor(icon);
            var backColor = InsightCard.FillFor(icon);

            var card = new InsightCard
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 8),
                Padding = new Padding(InsightCard.AccentWidth + InsightCard.IconGutter, 12, 16, 12),
                FillColor = backColor,
                AccentColor = InsightCard.AccentFor(icon),
                Icon = icon
            };

            var lbl = InsightCard.CreateContentLabel(insight.Text, insight.Actions, insight.Tooltips);
            lbl.Dock = DockStyle.Top;
            lbl.BackColor = backColor;
            lbl.ForeColor = textColor;
            if (insight.Severity == InsightSeverity.Critical)
            {
                lbl.Font = boldFont ??= new Font(Font, FontStyle.Bold);
            }
            card.Controls.Add(lbl);
            return card;
        }

        public void ApplyTheme(BaseTheme theme)
        {
            // The cards blend their rounded corners into this panel's background.
            BackColor = theme.BackgroundColor;
            ForeColor = theme.ForegroundColor;
            foreach (Control card in Controls)
            {
                foreach (Control c in card.Controls)
                {
                    if (c is LinkLabel link)
                    {
                        // Keep links legible against the pale severity background in either theme.
                        link.LinkColor = DashColors.LinkColor;
                    }
                }
                card.Invalidate();
            }
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            // Also catches a vertical scroll bar appearing when the panel's height is capped.
            InsightCard.FitToWidth(this);
            RelayoutParent();
        }

        private bool relayoutPending;

        /// <summary>
        /// Re-wrapping the cards changes this panel's preferred height, but a width change arrives during the parent's
        /// layout, which has already sized this panel from the old card heights (e.g. leaving a gap below the cards after
        /// maximizing).  Lay the parent out again once that pass has finished so the auto size picks up the new height.
        /// </summary>
        private void RelayoutParent()
        {
            if (relayoutPending || !IsHandleCreated || Parent == null) return;
            relayoutPending = true;
            BeginInvoke(() =>
            {
                relayoutPending = false;
                Parent?.PerformLayout(this, nameof(Height));
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                boldFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
