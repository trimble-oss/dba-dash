using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using DBADashGUI.Viewers;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// The advice on a statement's missing index suggestions (<see cref="PlanIndexAdvice"/>), the same wherever a suggestion
    /// is shown: the Missing Indexes tab, the properties panel and its insight cards, Copy Missing Index T-SQL and the
    /// Tables tab.  Weighed against the definitions the Tables tab has read, which are read for the Missing Indexes tab
    /// when it is opened and for a suggestion's T-SQL when it is asked for - not before, as from the instance each is a
    /// round trip.  When one comes in, what is shown is advised on again.
    /// </summary>
    public sealed partial class QueryPlanViewerControl
    {
        /// <summary>The advice on <paramref name="statement"/>'s suggestions, from the definitions to hand.  Reads nothing.</summary>
        private PlanIndexAdvice IndexAdviceFor(PlanStatement statement) =>
            statement == null ? PlanIndexAdvice.None : PlanIndexAdvice.For(statement, table => _tablesControl?.CachedDefinition(table));

        /// <summary>Hooks the places that show advice up to the definitions.  Called once the controls exist.</summary>
        private void WireIndexAdvice()
        {
            _properties.IndexAdvice = IndexAdviceFor;
            _properties.LoadIndexDefinitions = LoadIndexDefinitionsAsync;
            _properties.WorkStatusChanged += (_, text) => ShowWorkStatus(text);
            _tabs.SelectedIndexChanged += (_, _) =>
            {
                if (_tabs.SelectedTab == _missingIndexTab) _ = LoadIndexDefinitionsAsync(_current, null);
            };
        }

        /// <summary>
        /// Reads the definitions of the tables <paramref name="statement"/>'s suggestions are for - or only the one
        /// <paramref name="only"/> is for - that the Tables tab doesn't have yet.  Each comes back through
        /// <see cref="QueryPlanTablesControl.DefinitionLoaded"/>.  One that can't be read is left: the advice goes without it.
        /// </summary>
        private async Task LoadIndexDefinitionsAsync(PlanStatement statement, PlanMissingIndex only)
        {
            if (_tablesControl is not IPlanTableDefinitions definitions || statement == null) return;

            var tables = PlanTables.In(statement)
                .Where(t => t.MissingIndexes.Count > 0 && _tablesControl.CachedDefinition(t) == null)
                .Where(t => only == null || t.MissingIndexes.Any(m => SameSuggestion(m, only)))
                .ToList();

            await Task.WhenAll(tables.Select(async table =>
            {
                try
                {
                    await definitions.GetAsync(table, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Information(ex, "Missing index advice for {Table} goes without its definition", table.QualifiedName);
                }
            }));
        }

        /// <summary>What the viewer is waiting for, in the status bar - or nothing, with null.  A "couldn't" in the warning colour.</summary>
        private void ShowWorkStatus(string text)
        {
            if (IsDisposed) return;
            _workStatus.Text = text ?? string.Empty;
            _workStatus.ToolTipText = text;
            _workStatus.ForeColor = text?.StartsWith("Couldn't", StringComparison.Ordinal) == true ? DashColors.Warning : DashColors.Information;
            _workStatus.Visible = !string.IsNullOrEmpty(text);
        }

        /// <summary>True while Copy Missing Index T-SQL waits for definitions: choosing it again is the first choice repeated.</summary>
        private bool _copyPending;

        /// <summary>How long a "couldn't read" note stays in the status bar.</summary>
        private const int WorkStatusNoteMs = 8000;

        /// <summary>
        /// Copy Missing Index T-SQL: every suggestion of <paramref name="statement"/>, checked against the definitions of their
        /// tables - read first, where the Tables tab hasn't already, as the clipboard can't be corrected once it's copied.
        /// While they're read, a wait cursor and the tables named in the status bar; a table that couldn't be read is said so
        /// afterwards, so the reader knows its suggestions went unchecked.
        /// </summary>
        private async Task CopyMissingIndexesAsync(PlanStatement statement)
        {
            if (statement == null || _copyPending) return;

            var unread = Unread();
            var load = LoadIndexDefinitionsAsync(statement, null);
            var waited = !load.IsCompleted;
            if (waited)
            {
                _copyPending = true;
                UseWaitCursor = true;
                ShowWorkStatus($"Reading the definition{(unread.Count == 1 ? string.Empty : "s")} of {string.Join(", ", unread.Select(t => t.QualifiedName))} " +
                               "to check the missing indexes against their indexes...");
            }

            try
            {
                await load;
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Missing index T-SQL goes without the tables' definitions");
            }
            finally
            {
                _copyPending = false;
                if (waited && !IsDisposed) UseWaitCursor = false;
            }

            if (IsDisposed) return;
            var still = waited ? Unread() : [];
            var note = still.Count == 0
                ? null
                : $"Couldn't read the definition{(still.Count == 1 ? string.Empty : "s")} of {string.Join(", ", still.Select(t => t.QualifiedName))}: " +
                  "the T-SQL copied isn't checked against their indexes.";
            if (waited) ShowWorkStatus(note);
            CopyText(PlanScripts.MissingIndexes(statement, IndexAdviceFor(statement)));

            if (note is null) return;
            await Task.Delay(WorkStatusNoteMs);
            if (!_copyPending && _workStatus.Text == note) ShowWorkStatus(null);

            // The tables with suggestions whose definitions aren't to hand.
            System.Collections.Generic.List<PlanTable> Unread() =>
                PlanTables.In(statement).Where(t => t.MissingIndexes.Count > 0 && _tablesControl?.CachedDefinition(t) == null).ToList();
        }

        /// <summary>Set by <see cref="OpenMissingIndexes"/> before the control has loaded, for when it has.</summary>
        private bool _missingIndexesOnLoad;

        /// <summary>
        /// Opens the Missing Indexes tab, on the statement with the highest impact suggestion - for a link that is about the
        /// suggestion rather than the plan.  A plan without one is left as it is.  Can be called before the control is shown.
        /// </summary>
        public void OpenMissingIndexes()
        {
            if (_current == null)
            {
                _missingIndexesOnLoad = true;
                return;
            }

            var wanting = _plan.Statements.Where(s => s.MissingIndexes.Count > 0).MaxBy(s => s.MissingIndexes.Max(i => i.Impact));
            if (wanting == null) return;

            if (!ReferenceEquals(wanting, _current)) Show(wanting);
            _tabs.SelectedTab = _missingIndexTab;
        }

        private static bool SameSuggestion(PlanMissingIndex a, PlanMissingIndex b) =>
            ReferenceEquals(a, b) || string.Equals(a.CreateStatement, b.CreateStatement, StringComparison.Ordinal);

        /// <summary>A definition came in: the Missing Indexes tab and the properties panel are advised on again, where it matters to them.</summary>
        private void TablesControl_DefinitionLoaded(object sender, PlanTableKey key)
        {
            if (_current == null || IsDisposed) return;

            var suggestions = PlanTables.In(_current).FirstOrDefault(t => t.Key == key)?.MissingIndexes;
            if (suggestions is not { Count: > 0 }) return;

            ShowMissingIndexes(_current);

            // The panel only when it shows one of them: refreshed in place, so the reader keeps where they were.
            var node = _graphControl.SelectedNode;
            var shown = node?.Operator is { } op ? _current.MissingIndexesFor(op) : _current.MissingIndexes;
            if (shown.Any(m => suggestions.Any(s => SameSuggestion(s, m)))) _properties.ShowKeepingPlace(node, _current);
        }
    }
}
