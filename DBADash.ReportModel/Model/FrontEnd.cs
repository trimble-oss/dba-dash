using System;
using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The parts of a shared report that only one front end has: the view it opens in, and links to that front end's own dialogs.  A report
    /// asks for them by name.  A front end that hasn't registered one goes without it: the column has no link and the report opens in the
    /// general view.
    /// </summary>
    public static class FrontEnd
    {
        private static readonly Dictionary<string, Func<LinkColumnInfo>> Links = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Type> Views = new(StringComparer.Ordinal);

        /// <summary>For a front end that has every part, so one that wasn't registered is an error rather than a link that isn't there</summary>
        public static bool HasEverything { get; set; }

        /// <summary>Add a link before any report is used</summary>
        public static void AddLink(string name, Func<LinkColumnInfo> create) => Links.Add(name, create);

        /// <summary>Add a view before any report is used</summary>
        public static void AddView(Type view) => Views.Add(view.Name, view);

        internal static LinkColumnInfo Link(string name) =>
            Links.TryGetValue(name, out var create) ? create() : HasEverything ? throw new InvalidOperationException($"Link {name} isn't registered.") : null;

        internal static Type View(string name) =>
            Views.TryGetValue(name, out var view) ? view : HasEverything ? throw new InvalidOperationException($"View {name} isn't registered.") : null;
    }
}
