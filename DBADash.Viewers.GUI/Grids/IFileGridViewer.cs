using System;
using System.Collections.Generic;

namespace DBADashGUI.Grids
{
    /// <summary>
    /// A viewer of what's in a grid file - one grid, or a data set of several - that can read the file again: with its
    /// Reload button, or by itself when Watch is on and the file changes.  The window does the reading, and may put the
    /// other kind of viewer in its place, as a workbook can gain or lose a sheet between reads.
    /// </summary>
    public interface IFileGridViewer
    {
        string Title { get; }

        string TabToolTip { get; }

        /// <summary>The file it was read from, or null for tables from anywhere else.</summary>
        string SourcePath { get; }

        /// <summary>Whether the file is checked every few seconds, and read again when it changes - the Watch button.</summary>
        bool WatchForNewData { get; set; }

        /// <summary>Set by the host while the file is being read again: one read at a time, and the watch waits for it.</summary>
        bool ReloadInProgress { get; set; }

        /// <summary>
        /// Raised when the file should be read again - by the Reload button (true), or as Watch is on and the file has
        /// changed (false).
        /// </summary>
        event Action<IFileGridViewer, bool> ReloadRequested;

        /// <summary>
        /// Records the file, and its last write time and length from before it was read, so a change since can be told.
        /// </summary>
        void SetSource(string path, (DateTime WriteUtc, long Length) stamp);

        /// <summary>The filters in force, by table name, for the viewer that takes over after the file is read again.</summary>
        IReadOnlyDictionary<string, string> TableFilters { get; }
    }
}
