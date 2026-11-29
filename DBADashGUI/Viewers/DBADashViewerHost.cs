using DBADash;
using DBADashGUI.Deadlocks;
using DBADashGUI.Performance;
using DBADashGUI.QueryPlans;
using DBADashGUI.Viewers;
using System.Windows.Forms;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// Backs the plan and deadlock viewers with the DBA Dash GUI: AI analysis through the repository's AI service,
    /// collecting a statement's current plans from the source instance, and the Query Store lookup.
    ///
    /// <paramref name="context"/> is the instance the plan or graph came from.  It is null for one opened from a file or
    /// from a grid with no instance behind it, which still gets the AI analysis but not the lookups that need an
    /// instance to go back to.
    /// </summary>
    internal sealed class DBADashViewerHost : IViewerHost
    {
        private readonly DBADashContext _context;

        internal DBADashViewerHost(DBADashContext context = null)
        {
            _context = context;
        }

        /// <summary>A host for the instance, or null when there isn't one - the viewer then uses the default host.</summary>
        internal static IViewerHost Create(DBADashContext context) => context == null ? null : new DBADashViewerHost(context);

        public string InstanceName => _context?.InstanceName;

        public int? InstanceId => _context is { InstanceID: > 0 } ? _context.InstanceID : null;

        /// <summary>The Ask menu - see <see cref="DBADashGUI.AI.AskMenu"/>.  None when no AI tool is available.</summary>
        public ToolStripItem CreateAskButton(System.Func<ViewerAskRequest> request) =>
            DBADashGUI.AI.AskMenu.Create(() =>
            {
                var r = request();
                return r.Deadlock is { } graph
                    ? DBADashGUI.AI.AgentAsk.Deadlock(graph.Xml,
                        DBADash.Deadlock.Analysis.DeadlockHash.ToHex(DBADash.Deadlock.Analysis.DeadlockHash.Compute(graph)), InstanceName)
                    : DBADashGUI.AI.AgentAsk.Plan(r.PlanXml, r.Title, r.Statement);
            }, () => Form.ActiveForm);

        public IPlanAiPanel CreatePlanAiPanel() => new QueryPlanAiControl(_context);

        public IDeadlockAiPanel CreateDeadlockAiPanel() => new DeadlockAiControl(_context);

        /// <summary>Schema snapshots and, with messaging, the instance itself - none for a plan with no instance behind it.</summary>
        public IObjectScriptSource CreateObjectScriptSource() => RepositoryObjectScriptSource.Create(_context);

        public bool CanLookupPlans => DeadlockPlansControl.CanShow(_context);

        public IDeadlockPlansPanel CreateDeadlockPlansPanel(ToolStripStatusLabel status) =>
            new DeadlockPlansControl(_context, status);

        public bool CanShowQueryStore => CanLookupPlans;

        /// <summary>The detail window reads Query Stats from the repository, so it only needs the instance.</summary>
        public bool CanShowHashDetail => _context is { InstanceID: > 0 };

        public void ShowQueryStore(string databaseName, string objectName)
        {
            if (_context == null) return;

            var context = _context.DeepCopy();
            context.DatabaseName = databaseName;
            context.ObjectName = objectName;
            context.Type = SQLTreeItem.TreeType.StoredProcedure;

            var frm = new QueryStoreViewer { Context = context };
            frm.ShowSingleInstance();
        }

        /// <summary>
        /// Opens the detail window for the hash: its Query Stats, Running Queries and Query Store.
        /// The plan doesn't say which database it ran in, so Query Store is searched in the database the viewer was opened
        /// for where the context has one (Running Queries passes the session's database), and every database otherwise.
        /// </summary>
        public void ShowHashDetail(string queryHash, string queryPlanHash)
        {
            if (!CanShowHashDetail) return;

            if (!string.IsNullOrEmpty(queryHash))
            {
                DetailForm.OpenHash(QueryHashDetailControl.HashKind.QueryHash, _context.InstanceID, queryHash, _context.DatabaseName);
            }
            else if (!string.IsNullOrEmpty(queryPlanHash))
            {
                DetailForm.OpenHash(QueryHashDetailControl.HashKind.PlanHash, _context.InstanceID, queryPlanHash, _context.DatabaseName);
            }
        }
    }
}
