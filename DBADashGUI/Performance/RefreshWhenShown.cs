using System;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    /// <summary>
    /// Refreshes a control for a change made elsewhere: straight away if it's on screen, otherwise when it's next shown - so a tab the user may not
    /// go back to doesn't read anything.
    /// </summary>
    internal sealed class RefreshWhenShown
    {
        private readonly Control control;
        private readonly Action refresh;
        private bool pending;

        public RefreshWhenShown(Control control, Action refresh)
        {
            this.control = control;
            this.refresh = refresh;
            control.VisibleChanged += (_, _) =>
            {
                // After the tab switch that's showing it, which can refresh the control itself - see Refreshed
                if (pending && control.Visible && control.IsHandleCreated) control.BeginInvoke(RefreshIfPending);
            };
        }

        public void Request()
        {
            pending = true;
            RefreshIfPending();
        }

        /// <summary>Call when the control refreshes for any other reason, as there's then nothing left to do</summary>
        public void Refreshed() => pending = false;

        private void RefreshIfPending()
        {
            // Visible is false where any parent isn't, a tab that isn't selected for one
            if (!pending || control.IsDisposed || !control.Visible) return;
            pending = false;
            refresh();
        }
    }
}
