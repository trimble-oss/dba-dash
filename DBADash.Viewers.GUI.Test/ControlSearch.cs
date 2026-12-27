using DBADashGUI.CustomReports;
using System.Linq;
using System.Windows.Forms;

namespace DBADash.Viewers.GUI.Test
{
    internal static class ControlSearch
    {
        /// <summary>The one result grid in a viewer, however deep - it's in a splitter, below any charts.</summary>
        public static DBADashDataGridView FindGrid(this Control parent) => Descendants(parent).OfType<DBADashDataGridView>().Single();

        private static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));
    }
}
