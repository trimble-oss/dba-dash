using DBADash.QueryPlan.Model;
using DBADashGUI.Viewers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// The Tables tab: the definitions of the tables the plan reads, from wherever the host can script them - see
    /// <see cref="QueryPlanTablesControl"/>.  Reached from the tab itself, from an operator's Object row in the properties
    /// panel, and from an operator's right click menu.  Left out when the host has nowhere to script tables from - a plan
    /// opened from a file, or from SSMS without a query window's connection - or the plan reads none that can be.
    /// </summary>
    public sealed partial class QueryPlanViewerControl
    {
        private QueryPlanTablesControl _tablesControl;
        private TabPage _tablesTab;
        private IReadOnlyList<PlanTable> _planTables = [];

        /// <summary>
        /// A live plan's host while none of its captures has read a table yet - the query may be on a statement that only
        /// reads temp tables, and move on to one that reads permanent ones.  The tab is built from it when one does.
        /// </summary>
        private IViewerHost _tablesHostPending;

        /// <summary>Builds the tab, when there is one to build.  Called from the constructor, before the tabs are added.</summary>
        private void BuildTablesTab(IViewerHost host)
        {
            _planTables = PlanTables.In(_plan);
            if (_planTables.Count == 0)
            {
                if (_live != null) _tablesHostPending = host;
                return;
            }

            CreateTablesTab(host);
        }

        /// <summary>The control and tab, and the Script Table links into it.  False when the host has nowhere to script from.</summary>
        private bool CreateTablesTab(IViewerHost host)
        {
            IObjectScriptSource source;
            try
            {
                source = host?.CreateObjectScriptSource();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Unable to create the plan viewer's table script source");
                return false;
            }

            if (source == null) return false;

            // This statement by default, like the other tabs.  The choice is only offered when there is more than one.
            _tablesControl = new QueryPlanTablesControl(source) { Dock = DockStyle.Fill, ShowScopeChoice = HasStatementChoice };
            _tablesControl.OperatorRequested += (_, op) => RevealOperatorInPlan(op);
            _tablesControl.ScopeChanged += (_, _) => ShowTables(_current, force: true);
            _tablesControl.DefinitionLoaded += TablesControl_DefinitionLoaded;
            _tablesTab = NewPage("Tables", _tablesControl);
            _tablesTab.ToolTipText = "The tables the statement reads and writes, how it gets at them, and the definition of each - its columns, indexes, constraints and triggers.";

            _properties.ScriptObjectLink = reference =>
                PlanTables.Find(_planTables, reference) is { } table ? () => ShowTable(table, reference.Index) : null;

            // The AI Analysis tab sends the definitions the reader can see here, fetched once for both.
            _ai?.UseTableDefinitions(_tablesControl);
            return true;
        }

        /// <summary>
        /// Lists the tables of <paramref name="statement"/>, or of the whole plan when the reader chose All Statements.  Called
        /// as each statement is shown; with All Statements the list doesn't change with the statement, so it's left as it is.
        /// </summary>
        private void ShowTables(PlanStatement statement, bool force = false)
        {
            if (_tablesControl == null || statement == null) return;

            var all = _tablesControl.AllStatements;
            if (all && !force && _tablesShownForAll) return;

            var tables = all ? _planTables : PlanTables.In(statement);
            _tablesShownForAll = all;
            _tablesControl.Show(tables, _planTables.Count, all ? _plan.Statements : [statement],
                all ? null : _plan.Statements.TakeWhile(s => !ReferenceEquals(s, statement)).Count());
            _tablesTab.Text = tables.Count == 0 ? "Tables" : "Tables (" + tables.Count.ToString(CultureInfo.InvariantCulture) + ")";
        }

        private bool _tablesShownForAll;

        /// <summary>A live plan's newer capture: the tables are worked out again for its figures, keeping the one selected.</summary>
        private void ReplacePlanTables()
        {
            if (_tablesControl == null)
            {
                if (_tablesHostPending == null) return;

                _planTables = PlanTables.In(_plan);
                if (_planTables.Count == 0) return;

                // The first capture to read a table: the tab goes in after Missing Indexes, where it would have been.
                var host = _tablesHostPending;
                _tablesHostPending = null;
                if (!CreateTablesTab(host)) return;
                _orderedTabs.Insert(_orderedTabs.IndexOf(_missingIndexTab) + 1, _tablesTab);
                SetTabVisible(_tablesTab, true);
            }

            _planTables = PlanTables.In(_plan);
            _tablesShownForAll = false;
            _tablesControl.ShowScopeChoice = HasStatementChoice;
        }

        /// <summary>The scriptable table the operator touches first, or null when there is none or no Tables tab.</summary>
        private PlanTable TableFor(PlanOperator op) => _tablesControl == null ? null : PlanTables.For(_planTables, op);

        /// <summary>Opens the Tables tab on <paramref name="table"/>, scrolled to <paramref name="index"/> where it is given.</summary>
        private void ShowTable(PlanTable table, string index)
        {
            if (_tablesTab == null) return;

            _tabs.SelectedTab = _tablesTab;
            if (_tablesControl.Select(table, index)) return;

            // Not in the statement shown - an operator is always in the statement shown, so this is only a safety net.
            _tablesControl.AllStatements = true;
            ShowTables(_current, force: true);
            _tablesControl.Select(table, index);
        }

        /// <summary>The Script Table item on an operator's right click menu, for an operator that touches a scriptable table.</summary>
        private void AddScriptTableMenuItem(ToolStripItemCollection items, PlanOperator op)
        {
            if (TableFor(op) is not { } table) return;

            var index = op.Objects.FirstOrDefault(table.Matches)?.Index;
            items.Add(new ToolStripMenuItem("Script Table " + table.SchemaQualifiedName, null, (_, _) => ShowTable(table, index))
            {
                ToolTipText = "The definition of " + table.QualifiedName + " - its columns, indexes, constraints and triggers - on the Tables tab."
            });
        }

        private void RevealOperatorInPlan(PlanOperator op)
        {
            var statement = _plan.Statements.FirstOrDefault(s => s.Operators.Contains(op));
            if (statement != null && !ReferenceEquals(statement, _current)) Show(statement);
            _tabs.SelectedIndex = 0;
            _graphControl.RevealOperator(op);
        }
    }
}
