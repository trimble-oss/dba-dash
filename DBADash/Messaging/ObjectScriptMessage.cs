using DBADash.Scripting;
using Microsoft.Data.SqlClient;
using SerilogTimings;
using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Messaging
{
    /// <summary>
    /// Scripts the current definition of a table, view or function on a monitored instance - for the plan viewer's
    /// Tables tab, when the repository has no schema snapshot of it or the reader wants it as it is now rather than as at
    /// the last snapshot.  Read-only: SMO with the same options schema snapshots use (see <see cref="ObjectScripter"/>),
    /// or the service's own schema snapshot options where it has them.
    ///
    /// Replies with a "Script" table of one row - SchemaName, ObjectName, TypeDescription and DDL - or no rows when there
    /// is no such object.
    /// </summary>
    public class ObjectScriptMessage : MessageBase, IConnectionMessage
    {
        public string ConnectionID { get; set; }

        public string DatabaseName { get; set; }

        public string SchemaName { get; set; }

        public string ObjectName { get; set; }

        public override async Task<DataSet> Process(CollectionConfig cfg, Guid handle, CancellationToken cancellationToken)
        {
            ThrowIfExpired();
            if (string.IsNullOrWhiteSpace(DatabaseName) || string.IsNullOrWhiteSpace(SchemaName) || string.IsNullOrWhiteSpace(ObjectName))
            {
                throw new ArgumentException("The database, schema and object name are all required to script an object.");
            }

            using var op = Operation.Begin("Script {Database}.{Schema}.{Object} on {ConnectionID} from message {MessageId} with handle {Handle}",
                DatabaseName, SchemaName, ObjectName, ConnectionID, Id, handle);

            var src = await cfg.GetSourceConnectionAsync(ConnectionID)
                      ?? throw new Exception($"Source connection '{ConnectionID}' not found.");

            // In the object's own database, as the other per-database messages connect: an Azure SQL database can't be
            // read from another database's connection, and a login may only be able to use the one database.
            var builder = new SqlConnectionStringBuilder(src.SourceConnection.ConnectionString) { InitialCatalog = DatabaseName };
            await using var cn = new SqlConnection(builder.ConnectionString);
            await cn.OpenAsync(cancellationToken);

            var options = cfg.SchemaSnapshotOptions?.ScriptOptions() ?? ObjectScripter.DefaultOptions();
            // SMO is synchronous.  It can't be cancelled part way, but a message that has been cancelled isn't started.
            var script = await Task.Run(() => ObjectScripter.Script(cn, DatabaseName, SchemaName, ObjectName, options), cancellationToken);

            var dt = new DataTable("Script");
            dt.Columns.Add("SchemaName", typeof(string));
            dt.Columns.Add("ObjectName", typeof(string));
            dt.Columns.Add("TypeDescription", typeof(string));
            dt.Columns.Add("DDL", typeof(string));
            if (script != null) dt.Rows.Add(script.Schema, script.Name, script.TypeDescription, script.Ddl);

            var ds = new DataSet();
            ds.Tables.Add(dt);
            op.Complete();
            return ds;
        }
    }
}
