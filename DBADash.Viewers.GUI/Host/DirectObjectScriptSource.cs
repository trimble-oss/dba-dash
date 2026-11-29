using DBADash.Scripting;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// Scripts the tables a plan from SSMS reads over the connection its query window was using
    /// (<see cref="PlanRequestFile"/>), as they are now on the instance - there are no snapshots to read without DBA Dash.
    /// SMO with the options schema snapshots use (<see cref="ObjectScripter"/>), so it reads the same as a snapshot would.
    /// Needs VIEW DEFINITION on the table.
    /// </summary>
    public sealed class DirectObjectScriptSource : IObjectScriptSource
    {
        private const string ApplicationName = "DBA Dash Visualizer";

        private readonly DirectLivePlanSource.Connection _connection;

        public DirectObjectScriptSource(DirectLivePlanSource.Connection connection)
        {
            _connection = connection;
        }

        /// <summary>A source for the connection a plan request came with.</summary>
        public static DirectObjectScriptSource From(PlanRequestFile request) =>
            new(DirectLivePlanSource.Connection.From(request.ConnectionString, request.Password, ApplicationName, "plan request"));

        /// <summary>A source for the connection a live plan request came with - the same instance the live plan is followed on.</summary>
        public static DirectObjectScriptSource From(LivePlanRequestFile request) =>
            new(DirectLivePlanSource.Connection.From(request.ConnectionString, request.Password, ApplicationName, "live plan request"));

        public string Server => _connection.Server;

        public bool CanScriptFromInstance => true;

        public Task<ObjectScriptResult> GetAsync(ObjectScriptRequest request, bool fromInstance, CancellationToken cancellationToken) =>
            Task.Run(async () =>
            {
                await using var cn = _connection.Open();
                await cn.OpenAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var script = ObjectScripter.Script(cn, request.Database, request.Schema, request.Name);
                return new ObjectScriptResult
                {
                    Origin = ObjectScriptOrigin.Instance,
                    Ddl = script?.Ddl,
                    TypeDescription = script?.TypeDescription,
                    SourceDescription = _connection.Server,
                    Message = script == null ? $"There is no table, view or function {request} on {_connection.Server} that the login can see." : null
                };
            }, cancellationToken);
    }

    /// <summary>
    /// The host for a plan opened from SSMS with its query window's connection: tables are scripted over that connection,
    /// and everything else is whatever the app's default host offers - AI analysis in the DBA Dash GUI, nothing in the
    /// stand-alone viewer.
    /// </summary>
    public sealed class DirectConnectionViewerHost : IViewerHost
    {
        private readonly IViewerHost _inner;
        private readonly DirectObjectScriptSource _scripts;

        public DirectConnectionViewerHost(IViewerHost inner, DirectObjectScriptSource scripts)
        {
            _inner = inner;
            _scripts = scripts;
        }

        public string InstanceName => _inner?.InstanceName ?? _scripts.Server;

        public int? InstanceId => _inner?.InstanceId;

        public IObjectScriptSource CreateObjectScriptSource() => _scripts;

        public IPlanAiPanel CreatePlanAiPanel() => _inner?.CreatePlanAiPanel();

        public IDeadlockAiPanel CreateDeadlockAiPanel() => _inner?.CreateDeadlockAiPanel();

        public bool CanLookupPlans => _inner?.CanLookupPlans ?? false;

        public IDeadlockPlansPanel CreateDeadlockPlansPanel(ToolStripStatusLabel status) => _inner?.CreateDeadlockPlansPanel(status);

        public bool CanShowQueryStore => _inner?.CanShowQueryStore ?? false;

        public void ShowQueryStore(string databaseName, string objectName) => _inner?.ShowQueryStore(databaseName, objectName);

        public bool CanShowHashDetail => _inner?.CanShowHashDetail ?? false;

        public void ShowHashDetail(string queryHash, string queryPlanHash) => _inner?.ShowHashDetail(queryHash, queryPlanHash);

        public ToolStripItem CreateAskButton(System.Func<ViewerAskRequest> request) => _inner?.CreateAskButton(request);
    }
}
