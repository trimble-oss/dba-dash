using DBADash;
using DBADash.Messaging;
using DBADashGUI.Messaging;
using Microsoft.Data.SqlClient;
using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// Table definitions for the plan viewer's Tables tab, from the DBA Dash GUI: the latest schema snapshot in the
    /// repository (dbo.SchemaSnapshotObject_Get), and the instance as it is now through the DBA Dash service
    /// (<see cref="ObjectScriptMessage"/>) where messaging is enabled.  Without being asked for the instance, a snapshot
    /// is shown when there is one - it is instant and needs no messaging - and the instance is asked only when there
    /// isn't.
    /// </summary>
    internal sealed class RepositoryObjectScriptSource : IObjectScriptSource
    {
        private readonly DBADashContext _context;

        private RepositoryObjectScriptSource(DBADashContext context)
        {
            _context = context;
        }

        /// <summary>A source for the instance, or null when there is no instance to look the tables up on.</summary>
        internal static IObjectScriptSource Create(DBADashContext context) =>
            context is { InstanceID: > 0 } ? new RepositoryObjectScriptSource(context) : null;

        public bool CanScriptFromInstance => _context.CanMessage;

        public async Task<ObjectScriptResult> GetAsync(ObjectScriptRequest request, bool fromInstance, CancellationToken cancellationToken)
        {
            if (fromInstance) return await FromInstanceAsync(request, null, cancellationToken);

            var snapshot = await FromSnapshotAsync(request, cancellationToken);
            if (snapshot.Ddl != null || !CanScriptFromInstance) return snapshot;

            // Nothing in the snapshots: the instance is the only place left to look, and the reader would ask for it next.
            return await FromInstanceAsync(request, snapshot.Message, cancellationToken);
        }

        private async Task<ObjectScriptResult> FromSnapshotAsync(ObjectScriptRequest request, CancellationToken cancellationToken)
        {
            await using var cn = new SqlConnection(Common.ConnectionString);
            await using var cmd = new SqlCommand("dbo.SchemaSnapshotObject_Get", cn)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = Config.DefaultCommandTimeout
            };
            cmd.Parameters.AddWithValue("InstanceID", _context.InstanceID);
            cmd.Parameters.AddWithValue("DatabaseName", request.Database);
            cmd.Parameters.AddWithValue("SchemaName", request.Schema);
            cmd.Parameters.AddWithValue("ObjectName", request.Name);

            await cn.OpenAsync(cancellationToken);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new ObjectScriptResult
                {
                    Origin = ObjectScriptOrigin.Snapshot,
                    Message = $"There are no schema snapshots of {request.Database} on {_context.InstanceName}."
                };
            }

            var validated = ((DateTime)reader["LastValidated"]).ToAppTimeZone();
            if (reader["DDL"] is not byte[] ddl)
            {
                return new ObjectScriptResult
                {
                    Origin = ObjectScriptOrigin.Snapshot,
                    SnapshotValidated = validated,
                    Message = $"{request} isn't in the schema snapshot taken {validated:yyyy-MM-dd HH:mm}.  It may have been created since."
                };
            }

            return new ObjectScriptResult
            {
                Origin = ObjectScriptOrigin.Snapshot,
                Ddl = SMOBaseClass.Unzip(ddl),
                TypeDescription = reader["TypeDescription"] as string,
                SnapshotValidated = validated,
                DefinitionSince = reader["SnapshotValidFrom"] is DateTime since ? since.ToAppTimeZone() : null
            };
        }

        private async Task<ObjectScriptResult> FromInstanceAsync(ObjectScriptRequest request, string snapshotMessage, CancellationToken cancellationToken)
        {
            if (!CanScriptFromInstance || _context.ImportAgentID is not { } importAgentId)
            {
                throw new InvalidOperationException("Messaging isn't enabled for this instance, so its current definitions can't be read.");
            }

            var message = new ObjectScriptMessage
            {
                ConnectionID = _context.ConnectionID,
                CollectAgent = _context.CollectAgent,
                ImportAgent = _context.ImportAgent,
                DatabaseName = request.Database,
                SchemaName = request.Schema,
                ObjectName = request.Name
            };

            string lastFailure = null;
            var outcome = await MessagingHelper.SendAndWaitAsync(message, importAgentId, (status, _, color) =>
            {
                if (color == DashColors.Fail) lastFailure = status;
            }, cancellationToken: cancellationToken);
            if (!outcome.Succeeded)
            {
                throw new InvalidOperationException(lastFailure ?? outcome.Error);
            }

            var table = outcome.Data is { Tables.Count: > 0 } ? outcome.Data.Tables[0] : null;
            var row = table is { Rows.Count: > 0 } ? table.Rows[0] : null;
            var prefix = snapshotMessage == null ? string.Empty : snapshotMessage + "  ";
            return new ObjectScriptResult
            {
                Origin = ObjectScriptOrigin.Instance,
                Ddl = row?["DDL"] as string,
                TypeDescription = row?["TypeDescription"] as string,
                SourceDescription = _context.InstanceName,
                Message = row == null
                    ? $"{prefix}There is no table, view or function {request} on {_context.InstanceName} that the DBA Dash service can see."
                    : snapshotMessage == null ? null : prefix + "Scripted from the instance instead."
            };
        }
    }
}
