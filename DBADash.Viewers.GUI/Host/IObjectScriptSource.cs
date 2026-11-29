using System;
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
        /// can - a schema snapshot, where it has one - and goes to the instance itself when it has nothing else.  True
        /// asks the instance for its current definition.  Throws, with a message for the reader, when it can't be had.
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
    public sealed class ObjectScriptResult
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

        /// <summary>For a snapshot, when it first saw this definition, in the host's time zone.</summary>
        public DateTime? DefinitionSince { get; init; }

        /// <summary>Anything to tell the reader: why there is no definition, or why it came from where it did.</summary>
        public string Message { get; init; }

        /// <summary>Where it was scripted from, for an instance script - the instance or connection.</summary>
        public string SourceDescription { get; init; }

        /// <summary>When it was fetched, local time.</summary>
        public DateTime Retrieved { get; init; } = DateTime.Now;
    }
}
