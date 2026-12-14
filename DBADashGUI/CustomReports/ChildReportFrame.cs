using DBADashGUI.Theme;
using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The frame of a report's child panel: a title bar with maximize and close, and a border of the same colour around the
    /// child report - so it reads as a report within the report, opened from a row above, rather than more of the same
    /// results.  It scrolls apart from them because it is apart: the panel of a row the reader picked, kept in view while
    /// they scroll the rows.
    /// </summary>
    internal sealed class ChildReportFrame : Panel, IThemedControl
    {
        private const int BorderWidth = 3;

        private readonly Panel header = new() { Dock = DockStyle.Top };
        private readonly Label title = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly HeaderButton maximize;
        private readonly HeaderButton close;
        private readonly ToolTip toolTip = new();
        private readonly Control content;
        private bool maximized;
        private Color accent;

        public event EventHandler MaximizeClicked;

        public event EventHandler CloseClicked;

        public ChildReportFrame(Control content)
        {
            this.content = content;
            Dock = DockStyle.Fill;
            Padding = new Padding(LogicalToDeviceUnits(BorderWidth));
            title.Font = new Font(Font.FontFamily, 9F, FontStyle.Bold);
            title.Padding = new Padding(LogicalToDeviceUnits(4), 0, 0, 0);
            header.Height = TextRenderer.MeasureText("Ag", title.Font).Height + LogicalToDeviceUnits(10);

            maximize = new HeaderButton { Width = header.Height, Font = new Font(Font.FontFamily, 11F, FontStyle.Bold), TabIndex = 0 };
            maximize.Click += (_, e) => MaximizeClicked?.Invoke(this, e);
            close = new HeaderButton { Width = header.Height, Font = new Font(Font.FontFamily, 9F), Text = "✕", AccessibleName = "Close", TabIndex = 1 };
            close.Click += (_, e) => CloseClicked?.Invoke(this, e);
            toolTip.SetToolTip(close, "Close");
            Maximized = false;

            // Docked from the last added: close at the far right, maximize beside it, the title in what's left
            header.Controls.Add(title);
            header.Controls.Add(maximize);
            header.Controls.Add(close);
            Controls.Add(content);
            Controls.Add(header);
            ApplyTheme(ThemeExtensions.CurrentTheme);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Title
        {
            get => title.Text;
            set
            {
                title.Text = value;
                toolTip.SetToolTip(title, value);
            }
        }

        /// <summary>True while the child report fills the view, for the maximize button's text.</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Maximized
        {
            get => maximized;
            set
            {
                maximized = value;
                maximize.Text = value ? "−" : "+";
                maximize.AccessibleName = value ? "Restore" : "Maximize";
                toolTip.SetToolTip(maximize, value ? "Restore - show the report above again" : "Maximize - hide the report above");
            }
        }

        /// <summary>
        /// The same colour in both themes: the theme's accent blue, which stands out from the grids' backgrounds, light or
        /// dark.  The child report itself takes the theme as the rest of the view does.
        /// </summary>
        public void ApplyTheme(BaseTheme theme)
        {
            accent = theme.ButtonBorderColor;
            var text = accent.ContrastColor();
            BackColor = accent;
            header.BackColor = accent;
            title.BackColor = accent;
            title.ForeColor = text;
            foreach (var button in new[] { maximize, close })
            {
                button.BackColor = accent;
                button.ForeColor = text;
                button.Invalidate();
            }
            content.ApplyTheme(theme);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) toolTip.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>
        /// A button that draws its own glyph: a flat button pads its text, which pushes a glyph off centre - and out of sight
        /// - in a button as narrow as the bar is high.  Still a Button, for the keyboard and screen readers.
        /// </summary>
        private sealed class HeaderButton : Button
        {
            private bool hover;

            public HeaderButton()
            {
                Dock = DockStyle.Right;
                Cursor = Cursors.Hand;
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                hover = true;
                base.OnMouseEnter(e);
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                hover = false;
                base.OnMouseLeave(e);
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                using var back = new SolidBrush(hover ? ControlPaint.Light(BackColor, 0.3f) : BackColor);
                e.Graphics.FillRectangle(back, ClientRectangle);
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                if (!Focused || !ShowFocusCues) return;

                // Drawn in the glyph's colour: ControlPaint's dotted rectangle is lost on the accent blue
                var outline = ClientRectangle;
                outline.Inflate(-LogicalToDeviceUnits(3), -LogicalToDeviceUnits(3));
                using var pen = new Pen(ForeColor);
                e.Graphics.DrawRectangle(pen, outline.X, outline.Y, outline.Width - 1, outline.Height - 1);
            }
        }
    }
}
