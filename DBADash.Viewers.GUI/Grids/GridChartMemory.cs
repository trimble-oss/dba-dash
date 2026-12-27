using DBADashGUI.Charts;
using System.Data;

namespace DBADashGUI.Grids
{
    /// <summary>
    /// Remembers the charts added to a result grid, so the same query's results get them back the next time they're opened,
    /// and a file read again keeps them.  Kept by the shape of the result set - see <see cref="GridShapeStore{T}"/>.
    /// </summary>
    public static class GridChartMemory
    {
        private static readonly GridShapeStore<Saved> Store = new("GridCharts", "grid charts");

        /// <summary>Where the files are kept.  Settable so tests can use a folder of their own.</summary>
        public static string Folder { get => Store.Folder; set => Store.Folder = value; }

        /// <summary>
        /// The charts remembered for result sets shaped like <paramref name="table"/>, or none - and whether they were showing.
        /// </summary>
        public static (IReadOnlyList<ChartConfigurationBase> Charts, bool Visible) Recall(DataTable table)
        {
            var saved = Store.Recall(table);
            return (saved?.Charts?.Select(c => (ChartConfigurationBase)c.Cartesian ?? c.Pie).Where(c => c != null).ToList() ?? [],
                saved?.Visible ?? true);
        }

        /// <summary>Remember the charts for result sets shaped like <paramref name="table"/>, or forget the shape where there are none.</summary>
        public static void Remember(DataTable table, IReadOnlyList<ChartConfigurationBase> charts, bool visible)
        {
            if (charts.Count == 0)
            {
                Store.Forget(table);
                return;
            }

            Store.Remember(table, new Saved
            {
                Visible = visible,
                Charts = charts.Select(c => new SavedChart { Cartesian = c as ChartConfiguration, Pie = c as PieChartConfiguration }).ToList()
            });
        }

        private sealed class Saved
        {
            public bool Visible { get; set; } = true;

            public List<SavedChart> Charts { get; set; }
        }

        /// <summary>A property for each kind of chart, so the file doesn't have to name a type to create.</summary>
        private sealed class SavedChart
        {
            public ChartConfiguration Cartesian { get; set; }

            public PieChartConfiguration Pie { get; set; }
        }
    }
}
