using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Model;
using DBADashGUI.CustomReports;
using DBADashGUI.SchemaCompare;
using DBADashGUI.Theme;
using DBADashGUI.Viewers;
using DBADashSharedGUI;
using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Integration;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// The plan viewer's Tables tab: every table, view and function the plan reads or writes (<see cref="PlanTables"/>),
    /// and below it the definition of the one selected - its columns, indexes, constraints and triggers - from wherever
    /// the host can get it (<see cref="IObjectScriptSource"/>): a schema snapshot in the DBA Dash repository, or the
    /// instance itself.
    ///
    /// A definition is fetched when its table is selected, not before: from the instance each one is a round trip, and
    /// most plans have one or two tables worth reading.  What was fetched is kept for as long as the viewer is open.
    /// </summary>
    internal sealed class QueryPlanTablesControl : UserControl, IPlanTableDefinitions
    {
        private readonly IObjectScriptSource _source;

        private readonly DBADashDataGridView _grid = new()
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            RowHeadersVisible = false
        };

        private readonly CodeEditor _script = new()
        {
            Mode = CodeEditor.CodeEditorModes.SQL,
            IsReadOnly = true,
            WordWrap = false
        };

        private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        private readonly ToolStrip _scriptBar = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripLabel _status = new();
        private readonly ToolStripButton _fromInstance;
        private readonly ToolStripButton _copy;

        /// <summary>
        /// What has been fetched, by table and by whether it was asked of the instance, with the load it came from.  By
        /// <see cref="PlanTableKey"/> as the tables are worked out again whenever the scope or the statement changes.
        /// </summary>
        private readonly Dictionary<(PlanTableKey Table, bool FromInstance), (ObjectScriptResult Result, long Load)> _cache = new();

        private IReadOnlyList<PlanTable> _tables = [];
        private CancellationTokenSource _loading;
        private (PlanTableKey Table, bool FromInstance) _loadingKey;

        /// <summary>Counts loads as they start, so an older one that finishes last can be told from a newer one.</summary>
        private long _loadSequence;

        /// <summary>The index to show once the selected table's script is in - the one used by the operator it was opened from.</summary>
        private string _pendingIndex;

        public QueryPlanTablesControl(IObjectScriptSource source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));

            _fromInstance = new ToolStripButton("Get Current from Instance")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = "Script the table as it is on the instance now, rather than as at the last schema snapshot.",
                Visible = false
            };
            _fromInstance.Click += async (_, _) => await LoadSelectedAsync(fromInstance: true);

            _copy = new ToolStripButton("Copy")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = "Copy the script.",
                Enabled = false
            };
            _copy.Click += (_, _) => CopyScript();

            _scriptBar.Items.Add(_status);
            _scriptBar.Items.Add(_copy);
            _scriptBar.Items.Add(_fromInstance);

            var scriptPanel = new Panel { Dock = DockStyle.Fill };
            scriptPanel.Controls.Add(new ElementHost { Dock = DockStyle.Fill, Child = _script });
            scriptPanel.Controls.Add(_scriptBar);

            _thisStatement = ScopeButton("This Statement", "The tables the statement shown on the Plan tab touches, like the other tabs.", allStatements: false);
            _allStatements = ScopeButton("All Statements", "Every table the plan touches, across all its statements.", allStatements: true);
            _thisStatement.Checked = true;
            _scopeBar.Items.Add(new ToolStripLabel("Tables in:"));
            _scopeBar.Items.Add(_thisStatement);
            _scopeBar.Items.Add(_allStatements);
            _scopeBar.Items.Add(_emptyLabel);

            _split.Panel1.Controls.Add(_grid);
            _split.Panel1.Controls.Add(_scopeBar);
            _split.Panel2.Controls.Add(scriptPanel);

            // The list rarely has more than a few rows; the script is what is read.
            var placed = false;
            _split.SizeChanged += (_, _) =>
            {
                if (placed || _split.Height <= 0) return;
                _split.SplitterDistance = Math.Max(_split.Panel1MinSize, _split.Height / 4);
                placed = true;
            };

            Controls.Add(_split);

            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Table", HeaderText = "Table", Width = 220 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Database", HeaderText = "Database", Width = 120 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Indexes", HeaderText = "Indexes Used", Width = 260,
                ToolTipText = "The indexes the plan uses.  Hover over one to see how each is used." });
            AddNumberColumn("EstimatedRows", "Est. Rows", typeof(double), "N0",
                "The rows the optimizer believed the table had when it compiled the plan - in an estimated plan too.  As at compile time, so it can be out of date.");
            AddNumberColumn("Seeks", "Seeks", typeof(int), "N0", "Index seeks - lookups not included.");
            AddNumberColumn("Scans", "Scans", typeof(int), "N0", "Scans of the table or one of its indexes.");
            AddNumberColumn("Lookups", "Lookups", typeof(int), "N0", "Key and RID lookups - columns the index read didn't cover.");
            AddNumberColumn("Writes", "Writes", typeof(int), "N0", "Operators that insert, update, delete or merge rows.");
            AddNumberColumn("Cost", "Cost %", typeof(double), "0.0", "The table's share of the plan's estimated cost - its operators' own cost, not their subtrees.");
            AddNumberColumn("Executions", "Executions", typeof(long), "N0", "How many times the table's operators ran, added up.", actualOnly: true);
            AddNumberColumn("RowsRead", "Rows Read", typeof(long), "N0", "Rows its seeks, scans and lookups read, before a residual predicate threw any away.", actualOnly: true);
            AddNumberColumn("LogicalReads", "Logical Reads", typeof(long), "N0", "Pages read, as STATISTICS IO reports them.", actualOnly: true);
            _grid.Columns.Add(new DataGridViewLinkColumn
            {
                Name = "MissingIndexes",
                HeaderText = "Missing Indexes",
                Width = 80,
                ValueType = typeof(int),
                TrackVisitedState = false,
                ToolTipText = "Indexes the optimizer suggested for the table.  They are listed, commented out, at the end of its script - checked against the indexes it has, with any that could be widened instead.",
                DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleRight }
            });
            AddNumberColumn("Operators", "Operators", typeof(int), "N0", null);
            AddNumberColumn("Statements", "Statements", typeof(int), "N0", null);

            // Only while the tab is shown: the grid selects its first row as soon as it is filled, and nothing is fetched
            // for a tab the reader hasn't opened.
            _grid.SelectionChanged += async (_, _) =>
            {
                if (Visible && !_filling) await LoadSelectedAsync(fromInstance: false);
            };
            VisibleChanged += async (_, _) =>
            {
                if (Visible) await LoadSelectedAsync(fromInstance: false);
            };
            _grid.CellDoubleClick += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex == _grid.Columns["MissingIndexes"].Index) return;
                if (_grid.Rows[e.RowIndex].Tag is PlanTable table && table.Operators.Count > 0)
                {
                    OperatorRequested?.Invoke(this, table.Operators[0]);
                }
            };
            _grid.CellContentClick += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != _grid.Columns["MissingIndexes"].Index) return;
                if (_grid.Rows[e.RowIndex].Tag is not PlanTable { MissingIndexes.Count: > 0 } table) return;

                // The click selects the row first, so its script is in already or on its way.
                if (IsSelected(table) && _loading == null) ScrollToMissingIndexes();
                else _pendingMissingIndexes = true;
            };
        }

        private readonly List<DataGridViewColumn> _actualOnlyColumns = [];

        private void AddNumberColumn(string name, string header, Type type, string format, string toolTip, bool actualOnly = false)
        {
            var column = new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                ValueType = type,
                Width = actualOnly ? 95 : 70,
                ToolTipText = toolTip,
                DefaultCellStyle = { Format = format, Alignment = DataGridViewContentAlignment.MiddleRight }
            };
            _grid.Columns.Add(column);
            if (actualOnly) _actualOnlyColumns.Add(column);
        }

        /// <summary>Set when the Missing Indexes link was clicked before the table's script was in.</summary>
        private bool _pendingMissingIndexes;

        /// <summary>Raised when the reader double clicks a table, to see the first operator that touches it.</summary>
        public event EventHandler<PlanOperator> OperatorRequested;

        private readonly ToolStrip _scopeBar = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Visible = false };
        private readonly ToolStripButton _thisStatement;
        private readonly ToolStripButton _allStatements;
        private readonly ToolStripLabel _emptyLabel = new() { ForeColor = DashColors.Warning, Visible = false };

        private ToolStripButton ScopeButton(string text, string toolTip, bool allStatements)
        {
            var button = new ToolStripButton(text) { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = toolTip };
            button.Click += (_, _) =>
            {
                if (AllStatements == allStatements) return;
                _thisStatement.Checked = !allStatements;
                _allStatements.Checked = allStatements;
                ScopeChanged?.Invoke(this, EventArgs.Empty);
            };
            return button;
        }

        /// <summary>Offers the choice of this statement or all of them - only worth offering for a plan with more than one.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool ShowScopeChoice
        {
            get => _scopeBar.Visible;
            set => _scopeBar.Visible = value;
        }

        /// <summary>True to list the tables every statement touches, false for the statement shown - the default, like the other tabs.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool AllStatements
        {
            get => _allStatements.Checked;
            set
            {
                _allStatements.Checked = value;
                _thisStatement.Checked = !value;
            }
        }

        /// <summary>Raised when the reader switches between this statement and all of them, for the tables to be worked out again.</summary>
        public event EventHandler ScopeChanged;

        /// <summary>
        /// Lists the tables of the statement shown, or of the whole plan with <see cref="AllStatements"/>.  The table that was
        /// selected stays selected where it is still listed.  Nothing is fetched until one is selected.
        /// </summary>
        /// <param name="statements">The statements the tables are from - for numbering their missing index suggestions as the rest of the viewer does.</param>
        /// <param name="scope">
        /// Which statements those are: a statement's place in the plan, or null for all of them.  The same for a live plan's newer
        /// capture of the same statement, which keeps the script as it is.
        /// </param>
        public void Show(IReadOnlyList<PlanTable> tables, int planTableCount, IReadOnlyCollection<PlanStatement> statements, int? scope = null)
        {
            _statements = statements ?? [];
            var scopeChanged = scope != _scope;
            _scope = scope;
            var allStatements = AllStatements;
            var columnsChanged = SetColumnVisible(_grid.Columns["Statements"], allStatements);
            _grid.Columns["Cost"].ToolTipText = allStatements
                ? "The table's share of the plan's estimated cost - its operators' own cost, not their subtrees."
                : "The table's share of the statement's estimated cost - its operators' own cost, not their subtrees.";

            _emptyLabel.Visible = tables.Count == 0;
            _emptyLabel.Text = $"This statement reads no tables that can be scripted.  The plan reads {planTableCount.ToString(CultureInfo.CurrentCulture)}.";

            // Actual figures for an actual plan only - an estimated plan has none to show.
            var hasRuntime = tables.Any(t => t.HasRuntime);
            foreach (var column in _actualOnlyColumns) columnsChanged |= SetColumnVisible(column, hasRuntime);

            // The same tables - a live plan's newer figures, or another scope that lists the same ones: the rows are
            // updated where they are, so the reader keeps the selection, the sort, the column widths and their place in
            // the script.  A live plan refreshes every few seconds.
            if (tables.Count > 0 && tables.Count == _grid.Rows.Count && tables.All(t => RowFor(t.Key) != null))
            {
                UpdateRowsInPlace(tables, columnsChanged, scopeChanged);
                return;
            }

            // Remembered through a statement with no tables, so coming back to one that has them reselects it.
            var selected = _selectedName = SelectedTable?.Key ?? _selectedName;
            var sortedBy = _grid.SortedColumn;
            var sortOrder = _grid.SortOrder;
            _tables = tables;
            // The grid selects its first row as it is added, before the row says which table it is: the selection is
            // set once the rows are all in, below.
            _filling = true;
            _grid.Rows.Clear();

            if (tables.Count == 0)
            {
                // Not left as the one loading: switching back to its statement fetches it again rather than waiting for
                // an answer that this cancelled load won't show.
                _loading?.Cancel();
                _loading = null;
                _shown = null;
                _script.Text = string.Empty;
                _copy.Enabled = false;
                SetStatus(string.Empty, DashColors.Information);
            }

            try
            {
                foreach (var table in tables)
                {
                    Fill(_grid.Rows[_grid.Rows.Add()], table);
                }

                if (sortedBy is { Visible: true } && sortOrder != SortOrder.None)
                {
                    _grid.Sort(sortedBy, sortOrder == SortOrder.Ascending ? System.ComponentModel.ListSortDirection.Ascending : System.ComponentModel.ListSortDirection.Descending);
                }
            }
            finally
            {
                _filling = false;
            }

            // Sized to what's in them once the grid is shown - the tab is usually filled before it's opened.
            _grid.AutoResizeColumnsWithMaxColumnWidthWhenDisplayed();

            // The table selected before, where it is still listed, or the first.
            var keep = (selected is { } selectedKey ? RowFor(selectedKey) : null) ?? (_grid.Rows.Count > 0 ? _grid.Rows[0] : null);
            if (keep == null) return;

            if (keep.Selected)
            {
                // Selected while the rows went in, which loaded nothing.
                if (Visible) _ = LoadSelectedAsync(fromInstance: false);
                return;
            }

            _grid.ClearSelection();
            keep.Selected = true;
            _grid.CurrentCell = keep.Cells[0];
        }

        /// <summary>True while the rows are being put in, when a change of selection isn't the reader's.</summary>
        private bool _filling;

        /// <summary>The statements the listed tables are from.</summary>
        private IReadOnlyCollection<PlanStatement> _statements = [];

        /// <summary>Which statements they are - see <see cref="Show"/>.</summary>
        private int? _scope;

        /// <summary>The table last selected, by name.</summary>
        private PlanTableKey? _selectedName;

        private static bool SetColumnVisible(DataGridViewColumn column, bool visible)
        {
            if (column.Visible == visible) return false;
            column.Visible = visible;
            return true;
        }

        /// <summary>
        /// Newer figures for the tables already listed.  Columns are only widened, where a figure has outgrown its column -
        /// never narrowed back from a width the reader chose.  The script is left as it is unless the selected table's
        /// missing index suggestions changed, as they are part of it - or they are another statement's: the same suggestion
        /// is advised on by that statement's reads and numbered among its suggestions.
        /// </summary>
        private void UpdateRowsInPlace(IReadOnlyList<PlanTable> tables, bool columnsChanged, bool scopeChanged)
        {
            var selectedBefore = SelectedTable;
            _tables = tables;
            foreach (var table in tables) Fill(RowFor(table.Key), table);

            if (columnsChanged)
            {
                _grid.AutoResizeColumnsWithMaxColumnWidthWhenDisplayed();
            }
            else
            {
                foreach (DataGridViewColumn column in _grid.Columns)
                {
                    if (!column.Visible) continue;
                    var wanted = column.GetPreferredWidth(DataGridViewAutoSizeColumnMode.AllCells, true);
                    if (wanted > column.Width) column.Width = wanted;
                }
            }

            if (selectedBefore != null && SelectedTable is { } selectedNow && _loading == null &&
                (!SameMissingIndexes(selectedBefore.MissingIndexes, selectedNow.MissingIndexes) ||
                 (scopeChanged && selectedNow.MissingIndexes.Count > 0)))
            {
                if (_shown != null) ShowResult(_shown);
                else if (_shownError != null) ShowError(selectedNow, _shownError);
            }
        }

        private static bool SameMissingIndexes(IReadOnlyList<PlanMissingIndex> a, IReadOnlyList<PlanMissingIndex> b) =>
            a.Count == b.Count && a.Zip(b).All(pair =>
                string.Equals(pair.First.CreateStatement, pair.Second.CreateStatement, StringComparison.Ordinal) &&
                pair.First.Impact.Equals(pair.Second.Impact));

        private void Fill(DataGridViewRow row, PlanTable table)
        {
            row.Tag = table;
            var cells = row.Cells;
            cells["Table"].Value = table.SchemaQualifiedName;
            cells["Table"].ToolTipText = table.QualifiedName;
            cells["Database"].Value = table.Database;
            cells["Indexes"].Value = table.Indexes.Count == 0 ? string.Empty : string.Join(", ", table.Indexes);
            cells["Indexes"].ToolTipText = table.DescribeAccess();
            cells["EstimatedRows"].Value = table.EstimatedRows;
            cells["Seeks"].Value = table.Seeks;
            cells["Scans"].Value = table.Scans;
            cells["Lookups"].Value = table.Lookups;
            cells["Writes"].Value = table.Writes;
            cells["Cost"].Value = table.CostPercent * 100;
            cells["Executions"].Value = table.Executions;
            cells["RowsRead"].Value = table.RowsRead;
            cells["LogicalReads"].Value = table.LogicalReads;
            cells["LogicalReads"].ToolTipText = table.LobLogicalReads is { } lob and > 0
                ? $"Plus {lob.ToString("N0", CultureInfo.CurrentCulture)} LOB logical reads."
                : string.Empty;
            cells["MissingIndexes"].Value = table.MissingIndexes.Count == 0 ? null : table.MissingIndexes.Count;
            cells["Operators"].Value = table.Operators.Count;
            cells["Statements"].Value = table.StatementCount;
        }

        /// <summary>The script shown - kept to show it again when the selected table's missing indexes change.</summary>
        private ObjectScriptResult _shown;

        /// <summary>The error shown in place of a script, for the same.</summary>
        private string _shownError;

        public IReadOnlyList<PlanTable> Tables => _tables;

        private DataGridViewRow RowFor(PlanTableKey key) =>
            _grid.Rows.Cast<DataGridViewRow>()
                .FirstOrDefault(r => r.Tag is PlanTable t && t.Key == key);

        /// <summary>
        /// Selects a table and shows its script, scrolled to <paramref name="index"/> when it is given and in the script.
        /// Matched by name, as the list is worked out again for each statement.  False when it isn't listed.
        /// </summary>
        public bool Select(PlanTable table, string index)
        {
            var row = RowFor(table.Key);
            if (row == null) return false;

            _pendingIndex = index;
            if (row.Selected)
            {
                _ = LoadSelectedAsync(fromInstance: false);
                return true;
            }

            _grid.ClearSelection();
            row.Selected = true;
            _grid.CurrentCell = row.Cells[0];
            return true;
        }

        private PlanTable SelectedTable => _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Tag as PlanTable : null;

        private bool IsSelected(PlanTable table) =>
            SelectedTable is { } selected && selected.Key == table.Key;

        private async Task LoadSelectedAsync(bool fromInstance)
        {
            var table = SelectedTable;
            if (table == null) return;

            // Once the instance has been asked, its answer is the one to show, without asking again - unless asked again.
            var refresh = fromInstance;
            if (!fromInstance && _cache.ContainsKey((table.Key, true))) fromInstance = true;
            var key = (table.Key, fromInstance);

            if (!refresh && _cache.TryGetValue(key, out var cached))
            {
                _loading?.Cancel();
                _loading = null;
                ShowResult(cached.Result);
                return;
            }

            // Selecting the row that is already loading - the tab shown while its first row is fetched - doesn't start again.
            if (!refresh && _loading is { IsCancellationRequested: false } && _loadingKey == key) return;

            _loading?.Cancel();
            var loading = _loading = new CancellationTokenSource();
            var load = ++_loadSequence;
            _loadingKey = key;

            SetStatus(fromInstance ? $"Scripting {table.QualifiedName} from the instance..." : $"Reading the definition of {table.QualifiedName}...",
                DashColors.Information);
            _fromInstance.Enabled = false;
            _copy.Enabled = false;
            _script.Text = string.Empty;
            _shown = null;
            _shownError = null;
            try
            {
                ObjectScriptResult result;
                if (fromInstance)
                {
                    // Asked for: always the instance, now, whatever else is on its way.
                    result = await _source.GetAsync(new ObjectScriptRequest(table.Database, table.Schema, table.Name), true, loading.Token);

                    // Kept even when another table has been selected since, for when it is selected again - unless a newer
                    // load of the same table has answered first.  SMO can't be stopped part way, so a load moved away from
                    // (A, B, then A again) or refreshed again carries on, and can finish after the one that replaced it.
                    if (!_cache.TryGetValue((table.Key, true), out var newer) || newer.Load < load)
                    {
                        _cache[(table.Key, true)] = (result, load);
                        DefinitionLoaded?.Invoke(this, table.Key);
                    }
                }
                else
                {
                    // The same load as the AI Analysis tab's, when it is already reading this table: one read, one answer
                    // for both.  It keeps what it reads, and carries on when this is moved away from.
                    result = await SharedDefinitionAsync(table).WaitAsync(loading.Token);
                }
                if (loading.IsCancellationRequested || IsDisposed || !IsSelected(table)) return;
                ShowResult(result);
            }
            catch (OperationCanceledException) when (loading.IsCancellationRequested)
            {
                // Another table was selected.
            }
            catch (Exception ex)
            {
                if (loading.IsCancellationRequested || IsDisposed) return;
                Log.Warning(ex, "Unable to script {Table}", table.QualifiedName);
                ShowError(table, ex.Message);
            }
            finally
            {
                if (ReferenceEquals(_loading, loading)) _loading = null;
                loading.Dispose();
            }
        }

        /// <summary>
        /// Definitions being read the quick way - a snapshot, or the instance when there is none - by this tab or the AI
        /// Analysis tab, so asking twice while the first is out reads once.
        /// </summary>
        private readonly Dictionary<PlanTableKey, Task<ObjectScriptResult>> _definitionLoads = new();

        /// <summary>
        /// For the AI Analysis tab: what this tab has, the instance's answer first, or else the quickest the source can
        /// give - kept here as if the table had been selected, so selecting it later shows it without asking again.  UI
        /// thread only, like the rest of the cache.
        /// </summary>
        async Task<ObjectScriptResult> IPlanTableDefinitions.GetAsync(PlanTable table, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(table);

            if (_cache.TryGetValue((table.Key, true), out var fromInstance)) return fromInstance.Result;
            if (_cache.TryGetValue((table.Key, false), out var snapshot)) return snapshot.Result;

            return await SharedDefinitionAsync(table).WaitAsync(cancellationToken);
        }

        /// <summary>The quick read of a table's definition already on its way, or a new one.</summary>
        private Task<ObjectScriptResult> SharedDefinitionAsync(PlanTable table)
        {
            // A completed one is a failure left behind by a source that answered before its first await - a success is in
            // the cache by now - and is asked again.
            if (!_definitionLoads.TryGetValue(table.Key, out var load) || load.IsCompleted)
            {
                // Not stopped when a caller gives up: SMO can't be stopped part way anyway, and the answer is worth keeping.
                load = _definitionLoads[table.Key] = FetchDefinitionAsync(table);
            }

            return load;
        }

        private async Task<ObjectScriptResult> FetchDefinitionAsync(PlanTable table)
        {
            var load = ++_loadSequence;
            try
            {
                var result = await _source.GetAsync(new ObjectScriptRequest(table.Database, table.Schema, table.Name), false, CancellationToken.None);
                var cacheKey = (table.Key, result.Origin == ObjectScriptOrigin.Instance);
                if (!_cache.TryGetValue(cacheKey, out var newer) || newer.Load < load)
                {
                    _cache[cacheKey] = (result, load);
                    DefinitionLoaded?.Invoke(this, table.Key);
                }

                return result;
            }
            finally
            {
                _definitionLoads.Remove(table.Key);
            }
        }

        /// <summary>
        /// Raised when a table's definition comes in - read for this tab, for the AI Analysis tab or for the rest of the
        /// viewer - so the missing index advice shown elsewhere can be checked against it.  On the UI thread.
        /// </summary>
        public event EventHandler<PlanTableKey> DefinitionLoaded;

        /// <summary>Each definition read into a table's columns and indexes, once.</summary>
        private readonly ConditionalWeakTable<ObjectScriptResult, StrongBox<TableDefinitionModel>> _models = new();

        /// <summary>
        /// The table's columns and indexes from the definition this tab has for it - the instance's, when it was asked,
        /// over a snapshot's - or null when it has none yet.  Reads nothing.
        /// </summary>
        public TableDefinitionModel CachedDefinition(PlanTable table)
        {
            if (table == null) return null;
            if (!_cache.TryGetValue((table.Key, true), out var found) && !_cache.TryGetValue((table.Key, false), out found)) return null;
            return Model(found.Result, table);
        }

        private TableDefinitionModel Model(ObjectScriptResult result, PlanTable table) =>
            result?.Ddl == null
                ? null
                : _models.GetValue(result, r => new StrongBox<TableDefinitionModel>(TableDefinitionParser.TryParse(r.Ddl, table.QualifiedName))).Value;

        /// <summary>The missing index section for <paramref name="table"/>, numbered and advised on as the rest of the viewer does.</summary>
        private string WithMissingIndexes(string ddl, PlanTable table, ObjectScriptResult result)
        {
            ddl = PlanScripts.TableDefinition(ddl, table?.Database);
            if (table is not { MissingIndexes.Count: > 0 }) return ddl;

            var definition = Model(result, table);
            var advice = PlanIndexAdvice.For(_statements, t => t.Key == table.Key ? definition : CachedDefinition(t));
            var tableAdvice = advice.ForTable(table.Key);

            // Advice is for the statements given; a table whose suggestions they don't hold - none given - is still listed.
            if (tableAdvice.Suggestions.Count == 0) tableAdvice = TableIndexAdvisor.Advise(table, definition);

            return TableScriptIndex.AppendMissingIndexes(ddl, tableAdvice, advice, AllStatements ? "its statement" : "this statement");
        }

        private void ShowResult(ObjectScriptResult result)
        {
            _shown = result;
            _shownError = null;

            // The missing index suggestions go after the definition, checked against its indexes - and are worth seeing without one.
            _script.Text = WithMissingIndexes(result.Ddl, SelectedTable, result);
            _copy.Enabled = !string.IsNullOrEmpty(_script.Text);
            _fromInstance.Visible = _source.CanScriptFromInstance;
            _fromInstance.Enabled = true;
            _fromInstance.Text = result.Origin == ObjectScriptOrigin.Instance ? "Refresh from Instance" : "Get Current from Instance";

            var status = Describe(result);
            SetStatus(status, result.Ddl == null ? DashColors.Warning : DashColors.Information);
            _status.ToolTipText = result.Message ?? status;

            if (_pendingMissingIndexes)
            {
                ScrollToMissingIndexes();
            }
            else if (_pendingIndex != null && result.Ddl != null && TableScriptIndex.Find(_script.Text, _pendingIndex) is { } found)
            {
                _script.SelectAndScrollTo(found.Offset, found.Length);
            }

            _pendingIndex = null;
            _pendingMissingIndexes = false;
        }

        private void ScrollToMissingIndexes()
        {
            _pendingMissingIndexes = false;
            if (TableScriptIndex.FindMissingIndexes(_script.Text) is { } found) _script.SelectAndScrollTo(found.Offset, found.Length);
        }

        private void ShowError(PlanTable table, string message)
        {
            _pendingIndex = null;
            _pendingMissingIndexes = false;
            _shown = null;
            _shownError = message;
            _script.Text = WithMissingIndexes(null, table, null);
            _copy.Enabled = !string.IsNullOrEmpty(_script.Text);
            _fromInstance.Visible = _source.CanScriptFromInstance;
            _fromInstance.Enabled = true;
            SetStatus($"Unable to script {table.QualifiedName}: {message}", DashColors.Fail);
            _status.ToolTipText = message;
        }

        /// <summary>Where the script came from and how current it is - a snapshot can be days old.</summary>
        private static string Describe(ObjectScriptResult result)
        {
            if (result.Ddl == null) return result.Message ?? "No definition was found.";

            var type = string.IsNullOrEmpty(result.TypeDescription) ? string.Empty : result.TypeDescription + " ";
            string from;
            if (result.Origin == ObjectScriptOrigin.Snapshot)
            {
                from = result.SnapshotValidated is { } validated
                    ? $"{type}from the schema snapshot taken {validated.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}"
                    : $"{type}from a schema snapshot";
                if (result.DefinitionSince is { } since) from += $", unchanged since {since.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}";
            }
            else
            {
                from = $"{type}scripted from {result.SourceDescription ?? "the instance"} at {result.Retrieved.ToString("HH:mm:ss", CultureInfo.CurrentCulture)}";
            }

            from = char.ToUpper(from[0], CultureInfo.CurrentCulture) + from[1..];
            return result.Message == null ? from : result.Message + "  " + from;
        }

        private void SetStatus(string text, System.Drawing.Color color)
        {
            _status.Text = text;
            _status.ForeColor = color;
        }

        private void CopyScript()
        {
            if (string.IsNullOrEmpty(_script.Text)) return;
            try
            {
                Clipboard.SetText(_script.Text);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error copying the script");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _loading?.Cancel();
                _loading?.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
