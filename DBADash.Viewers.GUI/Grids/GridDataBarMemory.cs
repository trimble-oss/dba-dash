using DBADashGUI.CustomReports;
using System;
using System.Collections.Generic;
using System.Data;

namespace DBADashGUI.Grids
{
    /// <summary>
    /// Remembers the data bars added to a result grid, so the same query's results get them back the next time they're
    /// opened - from SSMS, or from a file.  Kept by the shape of the result set - see <see cref="GridShapeStore{T}"/>.
    /// </summary>
    public static class GridDataBarMemory
    {
        private static readonly GridShapeStore<Dictionary<string, DataBarSettings>> Store = new("GridDataBars", "grid data bars");

        public const int MaxRemembered = GridShapeStore<Dictionary<string, DataBarSettings>>.MaxRemembered;

        /// <summary>Where the files are kept.  Settable so tests can use a folder of their own.</summary>
        public static string Folder { get => Store.Folder; set => Store.Folder = value; }

        /// <inheritdoc cref="GridShapeStore{T}.Signature"/>
        public static string Signature(DataTable table) => GridShapeStore<Dictionary<string, DataBarSettings>>.Signature(table);

        /// <summary>The data bars remembered for result sets shaped like <paramref name="table"/>, or none.</summary>
        public static IReadOnlyDictionary<string, DataBarSettings> Recall(DataTable table) =>
            TryRecall(table, out var dataBars) ? dataBars : new Dictionary<string, DataBarSettings>();

        /// <summary>
        /// The data bars remembered for result sets shaped like <paramref name="table"/> - which can be none, where the
        /// bars a table starts with were all removed.  False where nothing is remembered for the shape.
        /// </summary>
        public static bool TryRecall(DataTable table, out IReadOnlyDictionary<string, DataBarSettings> dataBars)
        {
            dataBars = Store.Recall(table);
            return dataBars != null;
        }

        /// <summary>
        /// Remember <paramref name="dataBars"/> for result sets shaped like <paramref name="table"/> - or, where there
        /// are none, forget the shape, unless <paramref name="keepEmpty"/>: then that there are none is remembered, for a
        /// table whose own bars would otherwise come back.
        /// </summary>
        public static void Remember(DataTable table, IReadOnlyDictionary<string, DataBarSettings> dataBars, bool keepEmpty = false)
        {
            if (dataBars.Count == 0 && !keepEmpty) Store.Forget(table);
            else Store.Remember(table, new Dictionary<string, DataBarSettings>(dataBars));
        }

        /// <summary>Forget the bars remembered for result sets shaped like <paramref name="table"/>, if any.</summary>
        public static void Forget(DataTable table) => Store.Forget(table);
    }
}
