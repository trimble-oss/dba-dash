using System.Runtime.Versioning;
using DBADashSharedGUI;

namespace DBADashGUI.Theme
{
    /// <summary>
    /// Custom ToolStrip/Menu Renderer.  To be inherited by other renderers
    /// </summary>
    [SupportedOSPlatform("windows")]
    public abstract class BaseMenuRenderer : ToolStripProfessionalRenderer
    {
        protected BaseMenuRenderer(ProfessionalColorTable colors) : base(colors)
        {
        }

        public virtual Color MenuBackColor { get; set; } = DashColors.Gray7;

        public virtual Color MenuForeColor { get; set; } = DashColors.White;
        public virtual Color ArrowColor { get; set; } = DashColors.White;
        public virtual Color SeparatorColor { get; set; } = DashColors.Gray8;

        public virtual Color SelectionColor { get; set; } = DashColors.TrimbleBlue;

        public virtual Color SelectionForeColor { get; set; } = DashColors.White;

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var backgroundBrush = new SolidBrush(MenuBackColor);
            e.Graphics.FillRectangle(backgroundBrush, e.AffectedBounds);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item is ToolStripStatusLabel)
            {
                // Don't change the color of the status label
            }
            else if (e.Item is ToolStripLabel tsl && tsl.ForeColor != Color.Empty && tsl.ForeColor != SelectionColor && tsl.ForeColor != MenuForeColor)
            {
                // Don't change the color of the label if it's not the default color
            }
            else if (e.Item.Selected || e.Item.Pressed)
            {
                e.TextColor = SelectionForeColor;
            }
            else
            {
                e.TextColor = MenuForeColor;
            }
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = ArrowColor;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (var separatorPen = new Pen(SeparatorColor, 1))
            {
                var bounds = new Rectangle(Point.Empty, e.Item.Size);

                if (bounds.Width >= 4)
                    bounds.Inflate(-4, 0);

                var startY = bounds.Height / 2;
                e.Graphics.DrawLine(separatorPen, bounds.Left, startY, bounds.Right - 1, startY);
            }

            base.OnRenderSeparator(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected || e.Item.Pressed)
            {
                using var selectionBrush = new SolidBrush(SelectionColor);
                e.Graphics.FillRectangle(selectionBrush, e.Item.ContentRectangle);
            }
        }

        protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected || e.Item.Pressed)
            {
                using var backgroundBrush = new SolidBrush(SelectionColor);
                e.Graphics.FillRectangle(backgroundBrush, e.Item.ContentRectangle);
            }
            else
            {
                using var backgroundBrush = new SolidBrush(MenuBackColor);
                e.Graphics.FillRectangle(backgroundBrush, e.Item.ContentRectangle);
            }
        }

        /// <summary>Behind a button that is switched on: the bar's own colour, a quarter of the way to the selection's.</summary>
        private Color CheckedBackColor => Color.FromArgb(
            (MenuBackColor.R * 3 + SelectionColor.R) / 4,
            (MenuBackColor.G * 3 + SelectionColor.G) / 4,
            (MenuBackColor.B * 3 + SelectionColor.B) / 4);

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            // A toggle that's on is tinted and outlined - outlined under the mouse too, or a click would seem to do nothing.
            if (e.Item is ToolStripButton { Checked: true })
            {
                var highlighted = e.Item.Selected || e.Item.Pressed;
                using var checkedBrush = new SolidBrush(highlighted ? SelectionColor : CheckedBackColor);
                using var outline = new Pen(highlighted ? SelectionForeColor : SelectionColor);
                var bounds = e.Item.ContentRectangle;
                e.Graphics.FillRectangle(checkedBrush, bounds);
                e.Graphics.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
                return;
            }

            if (e.Item.Selected || e.Item.Pressed)
            {
                using var backgroundBrush = new SolidBrush(SelectionColor);
                e.Graphics.FillRectangle(backgroundBrush, e.Item.ContentRectangle);
            }
            else
            {
                using var backgroundBrush = new SolidBrush(MenuBackColor);
                e.Graphics.FillRectangle(backgroundBrush, e.Item.ContentRectangle);
            }
        }
    }
}