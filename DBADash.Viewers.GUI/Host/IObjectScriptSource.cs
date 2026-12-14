using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// Where the plan viewer's Tables tab gets the definitions of the tables a plan reads.  The DBA Dash GUI reads the
    /// repository's schema snapshots and can ask the instance through the DBA Dash service; a plan opened from SSMS asks
    /// the instance over the query window's own connection.  See <see cref="IViewerHost.CreateObjectScriptSource"/>.
    /// </summary>
    public interface IObjectScriptSource
    {
        /// <summary>
        /// True when <see cref="GetAsync"/> can script an object from the instance as it is now, rather than only read a
        /// snapshot - the tab offers to then.
        /// </summary>
        bool CanScriptFromInstance { get; }

        /// <summary>
        /// The object's definition.  With <paramref name="fromInstance"/> false the source answers the quickest way it
        /// can - a schema snapshot, where it has one - and goes to the instance itself when it has nothing else, or only
        /// an old snapshot (<see cref="SnapshotRefresh"/>).  True asks the instance for its current definition.  Throws, with a message for the reader, when it can't be had.
        /// </summary>
        Task<ObjectScriptResult> GetAsync(ObjectScriptRequest request, bool fromInstance, CancellationToken cancellationToken);
    }

    /// <summary>A table, view or function to script, named as the plan names it.</summary>
    public sealed record ObjectScriptRequest(string Database, string Schema, string Name)
    {
        public override string ToString() => Database + "." + Schema + "." + Name;
    }

    public enum ObjectScriptOrigin
    {
        /// <summary>From the repository's schema snapshots.</summary>
        Snapshot,

        /// <summary>Scripted from the instance just now.</summary>
        Instance
    }

    /// <summary>What <see cref="IObjectScriptSource.GetAsync"/> found.</summary>
    public sealed record ObjectScriptResult
    {
        /// <summary>The definition, or null when there is no such object - <see cref="Message"/> says why.</summary>
        public string Ddl { get; init; }

        /// <summary>Table, View, Function and the like, where known.</summary>
        public string TypeDescription { get; init; }

        public ObjectScriptOrigin Origin { get; init; }

        /// <summary>
        /// For a snapshot, when it was last taken and found current, in the time zone the host shows times in.  The
        /// object can have changed since.
        /// </summary>
        public DateTime? SnapshotValidated { get; init; }

        /// <summary>For a snapshot, how long ago <see cref="SnapshotValidated"/> was when it was read.</summary>
        public TimeSpan? SnapshotAge { get; init; }

        /// <summary>True for a definition from a snapshot old enough to warn about - see <see cref="SnapshotRefresh.WarnAfter"/>.</summary>
        public bool IsOldSnapshot => Ddl != null && Origin == ObjectScriptOrigin.Snapshot && SnapshotAge > SnapshotRefresh.WarnAfter;

        /// <summary>True when the reader needs warning: there is no definition, or it is from an old snapshot.</summary>
        public bool NeedsWarning => Ddl == null || IsOldSnapshot;

        /// <summary>For a snapshot, when it first saw this definition, in the host's time zone.</summary>
        public DateTime? DefinitionSince { get; init; }

        /// <summary>Anything to tell the reader: why there is no definition, or why it came from where it did.</summary>
        public string Message { get; init; }

        /// <summary>Where it was scripted from, for an instance script - the instance or connection.</summary>
        public string SourceDescription { get; init; }

        /// <summary>When it was fetched, local time.</summary>
        public DateTime Retrieved { get; init; } = DateTime.Now;

        /// <summary>Where the definition came from and how current it is, for the reader - or why there is none.</summary>
        public string Describe()
        {
            if (Ddl == null) return Message ?? "No definition was found.";

            var type = string.IsNullOrEmpty(TypeDescription) ? string.Empty : TypeDescription + " ";
            string from;
            if (Origin == ObjectScriptOrigin.Snapshot)
            {
                from = SnapshotValidated is { } validated
                    ? $"{type}from the schema snapshot taken {validated.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}"
                    : $"{type}from a schema snapshot";
                if (IsOldSnapshot) from += $" ({SnapshotRefresh.Age(SnapshotAge!.Value)} old - it can have changed since)";
                else if (DefinitionSince is { } since) from += $", unchanged since {since.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}";
            }
            else
            {
                from = $"{type}scripted from {SourceDescription ?? "the instance"} at {Retrieved.ToString("HH:mm:ss", CultureInfo.CurrentCulture)}";
            }

            from = char.ToUpper(from[0], CultureInfo.CurrentCulture) + from[1..];
            return Message == null ? from : Message + "  " + from;
        }
    }
}
