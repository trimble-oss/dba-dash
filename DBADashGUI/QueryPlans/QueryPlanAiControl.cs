using DBADashGUI.Viewers;
using DBADash.QueryPlan.Analysis;
using DBADash.QueryPlan.Model;
using DBADash;
using DBADashGUI.AI;
using DBADashAI.Mcp;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.QueryPlans
{
    /// <summary>
    /// AI analysis of the statement on screen, on the same principle as the deadlock viewer's: the user
    /// sees exactly what would be sent, and nothing goes until they press the button.
    ///
    /// The preview is not a description of the payload - it is the payload, rendered by the same object
    /// the client serialises, so the two cannot drift.  It is worth reading before pressing send: a plan
    /// carries the statement as it was compiled or ran, which means literal values, and for an actual
    /// plan the parameter values it ran with.
    ///
    /// One statement, not the document.  The tab follows the statement selector, because that is the
    /// statement the reader is looking at and a batch of ten sent as one produces an answer about
    /// whichever the model found most interesting.
    ///
    /// The answer is rarely the end of it.  A plan raises questions an analysis cannot anticipate - would
    /// that index help the other queries on the table, why is the estimate wrong when the statistics are
    /// fresh, what would this look like with a different join order - so the answer comes with a box to
    /// ask the next one, and the whole exchange is stored against the query and shown again next time it
    /// turns up.
    /// </summary>
    internal sealed class QueryPlanAiControl : UserControl, IPlanAiPanel
    {
        private readonly TextBox _preview;
        private readonly AiConversationView _conversation = new() { Dock = DockStyle.Fill };
        private readonly SplitContainer _split;

        private readonly ToolStripButton _submit;
        private readonly ToolStripDropDownButton _options;
        private readonly ToolStripMenuItem _showRequest;
        private readonly ToolStripMenuItem _includePlanXml;
        private readonly ToolStripMenuItem _includeTables;
        private readonly AiMasking.MaskToggles _masking;

        private const string IncludeTablesTip =
            "Send the definitions of the tables the statement reads - columns, indexes, constraints, triggers and " +
            "statistics - as the Tables tab shows them, so the model can check its index advice against the indexes " +
            "that exist.  Read from the schema snapshot, or the instance when there is none.  Literals in them are " +
            "masked with the rest.  It applies to the next analysis: a follow-up keeps what its conversation started with.";

        /// <summary>The viewer's Tables tab, where the table definitions come from.  Null when it has none, which hides the option.</summary>
        private IPlanTableDefinitions _tableSource;

        /// <summary>
        /// The definitions of the tables <see cref="_statement"/> reads, unmasked, most expensive first.  Null until they
        /// have been read - which waits for the tab to be shown, so that moving between statements with the tab closed
        /// reads nothing.
        /// </summary>
        private IReadOnlyList<PlanTableDefinition> _tableDefinitions;

        private CancellationTokenSource _tablesLoading;

        /// <summary>What reading the table definitions is worth saying on the status line - in progress, or some failed.</summary>
        private string _tablesNote;

        /// <summary>
        /// True while <see cref="_conversationPayload"/> is the payload as it stood when a stored conversation was restored,
        /// rather than the one an answer was given - so definitions that arrive afterwards can still join it.
        /// </summary>
        private bool _conversationPayloadIsProvisional;

        /// <summary>The options a restored conversation was opened with, for definitions that join it later.</summary>
        private bool _conversationIncludesXml;

        private bool _conversationIncludesTables;
        private readonly AIModelMenu _model = new();

        /// <summary>The masking <see cref="_payload"/> was built with, and the masking <see cref="_conversationPayload"/> was.</summary>
        private AiDataMask _payloadMask = AiDataMask.Default;

        private AiDataMask _conversationMask = AiDataMask.Default;
        private readonly ToolStripLabel _identity = new();

        /// <summary>Every stored conversation about this plan and this query, to pick from.  Hidden when there are none.</summary>
        private readonly ToolStripDropDownButton _history = new("Previous analyses")
        {
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            Visible = false,
            ToolTipText = "Conversations about this plan, then about the same query with a different plan, newest first."
        };

        private readonly ToolStripStatusLabel _status = new();

        private PlanAnalysisPayload _payload;
        private AIServiceDiscovery.ServiceInfo _service;

        /// <summary>Why <see cref="_service"/> is null - none configured, or no access to it.  Null until the lookup has run.</summary>
        private string _noServiceReason;
        private CancellationTokenSource _inFlight;

        /// <summary>The exchange on screen, which a follow-up continues.  Null until something is asked or restored.</summary>
        private AiConversation _current;

        /// <summary>
        /// The payload <see cref="_current"/> was given, which is what its follow-ups carry.
        ///
        /// Pinned rather than rebuilt, because the toggle above can change what a payload contains at
        /// any moment.  A follow-up built from the current one would hand the model a plan it had never
        /// been shown - or take away the one it had - while the exchange on screen reads as though
        /// nothing moved.
        /// </summary>
        private PlanAnalysisPayload _conversationPayload;

        /// <summary>
        /// False when what is on screen is a conversation about a different plan for the same query.
        ///
        /// Those are worth showing - the other half of a regression usually is - but not worth adding
        /// to.  A follow-up sends the plan in front of the reader along with the transcript, so
        /// continuing one of these would hand the model this plan and an exchange about another, and
        /// the answer would be about neither.  "Analyse again" starts a conversation about this one.
        /// </summary>
        private bool _currentIsThisPlan;

        // Held so the payload can be rebuilt when the XML is toggled, and so the preview always matches
        // what the toggle currently says.
        private ExecutionPlan _plan;

        private PlanStatement _statement;
        private string _instance;
        private int? _instanceId;
        private string _fileName;

        // The status line is composed from these: an answer note and a service note, each set by its own
        // async lookup, plus the colour the more important of the two deserves.
        private string _analysisNote;

        private string _serviceNote;

        /// <summary>What the size of this request is worth saying, where it is worth saying anything.</summary>
        private string _payloadNote;

        private Color _statusColour = DashColors.Information;

        /// <summary>The instance the plan came from, where known.  Null for a plan opened from a file.</summary>
        private readonly DBADashContext _context;

        internal QueryPlanAiControl(DBADashContext context)
        {
            _context = context;
            _preview = NewTextBox();

            // Image and text: the caption is what says whether this is the first run or another one, and
            // sending a plan out of the estate is not something to leave to an icon alone.
            _submit = new ToolStripButton("Submit for analysis", Properties.Resources.DeadlockAnalyse_16x, async (_, _) => await SubmitAsync())
            {
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Enabled = false,
                ToolTipText = "Send everything shown below to the AI service for analysis."
            };

            _options = new ToolStripDropDownButton("Options", Properties.Resources.SettingsOutline_16x, (EventHandler)null)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ToolTipText = "Options for the analysis request."
            };

            _showRequest = new ToolStripMenuItem("Show request", null, (_, _) => ShowRequest(_showRequest.Checked))
            {
                CheckOnClick = true,
                Checked = true,
                Visible = false, // Nothing to hide the request behind until an analysis exists
                ToolTipText = "Show what was sent to the AI service alongside the analysis."
            };

            _includePlanXml = new ToolStripMenuItem("Include plan XML", null, (_, _) => RebuildPayload())
            {
                CheckOnClick = true,
                Checked = true,
                ToolTipText = "Send the showplan XML as well as the summary.  It makes the analysis better and " +
                              "the request much larger, and it carries the statement's literal values.  It applies " +
                              "to the next analysis: a follow-up keeps the plan its conversation started with."
            };

            _includeTables = new ToolStripMenuItem("Include table definitions", null, (_, _) => TableOptionsChanged())
            {
                CheckOnClick = true,
                Checked = true,
                Visible = false, // Shown once the viewer says it has a Tables tab to read them from
                ToolTipText = IncludeTablesTip
            };

            _masking = AiMasking.Toggles(TableOptionsChanged);

            _options.DropDownItems.Add(_model.Item);
            _options.DropDownItems.Add(_showRequest);
            _options.DropDownItems.Add(_includePlanXml);
            _options.DropDownItems.Add(_includeTables);
            _options.DropDownItems.AddRange(_masking.Items);

            // Follow-up questions stay on this machine, which is what makes them private and also what
            // means they need moving by hand.  The dialog lives with the feature it belongs to.
            _options.DropDownItems.Add(new ToolStripSeparator());
            _options.DropDownItems.Add(new ToolStripMenuItem(
                "My AI conversations...", null,
                async (_, _) => await AiConversationsForm.OpenAsync(FindForm()))
            {
                ToolTipText = "Your follow-up questions and answers are saved on this computer only.  " +
                              "Export them before it is replaced."
            });

            var toolbar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            toolbar.Items.Add(_submit);
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(_options);
            toolbar.Items.Add(_history);
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(_identity);

            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                Panel2Collapsed = true // Nothing to show until an answer comes back
            };
            _split.Panel1.Controls.Add(_preview);
            _split.Panel2.Controls.Add(_conversation);

            // Spring, because a StatusStrip drops an item wider than itself rather than clipping it -
            // and the longest thing this line says is a failure, which is the one that has to be seen.
            // Clipped, the rest is in the tooltip.  No sizing grip: there is no window edge here to drag,
            // and at a high DPI the grip takes room the spring has already given to the label, which
            // then is not shown at all.
            _status.Spring = true;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            var statusBar = new StatusStrip { ShowItemToolTips = true, SizingGrip = false };
            statusBar.Items.Add(_status);

            Controls.Add(_split);
            Controls.Add(toolbar);
            Controls.Add(statusBar);

            _conversation.QuestionAsked += async (_, question) => await SubmitAsync(question);

            // The definitions are read when the tab is first looked at, not when the statement is picked.
            VisibleChanged += (_, _) =>
            {
                if (Visible) EnsureTableDefinitions();
            };
        }

        private static TextBox NewTextBox() => new()
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 9f)
        };

        /// <summary>
        /// Points the tab at a statement and shows what would be sent about it.  Deliberately does not
        /// contact anything: the tab can be opened, read and closed again without a byte leaving the
        /// machine.
        ///
        /// Called again whenever the reader picks a different statement, which makes it a different
        /// question - so anything on screen about the last one goes.
        /// </summary>
        Control IPlanAiPanel.Control => this;

        void IPlanAiPanel.Show(ExecutionPlan plan, PlanStatement statement, string fileName) =>
            Show(plan, statement, fileName, _context);

        internal void Show(ExecutionPlan plan, PlanStatement statement, string fileName, DBADashContext context)
        {
            _plan = plan;
            _statement = statement;
            _fileName = fileName;
            _instance = context?.InstanceName;
            _instanceId = context is { InstanceID: > 0 } ? context.InstanceID : null;

            // The XML goes by default - but not when it is large.  A plan of several megabytes is a real
            // thing to be looking at, and sending one is worth trying; it is just not what should happen
            // to somebody who pressed a button without reading.  So the expensive version is the one
            // they ask for, and the choice they make then holds until they pick another statement.
            _includePlanXml.Checked =
                (statement?.Xml?.Length ?? 0) <= PlanAnalysisPayload.LargePlanXmlLength;

            // Another statement reads other tables.  Read again when the tab is looked at - straight away if it is.
            _tablesLoading?.Cancel();
            _tablesLoading = null;
            _tableDefinitions = null;
            _tablesNote = null;
            _includeTables.Text = "Include table definitions";

            RebuildPayload();

            // A different statement means the previous conversation is about something else.
            _current = null;
            _conversationPayload = null;
            _conversationPayloadIsProvisional = false;
            _currentIsThisPlan = true;
            _conversation.Clear();
            _split.Panel1Collapsed = false;
            _split.Panel2Collapsed = true;
            _showRequest.Visible = false;
            _showRequest.Checked = true;
            _analysisNote = null;
            _statusColour = DashColors.Information;
            _submit.Text = "Submit for analysis";
            _history.DropDownItems.Clear();
            _history.Visible = false;

            // Found once per control rather than per statement: the service does not change while a plan
            // is open, and probing it again on every click of the statement list would be rude.
            if (_service is null && _serviceNote is null) _ = FindServiceAsync();
            UpdateStatus();
            UpdateCanAsk();
            EnsureTableDefinitions();

            _ = LoadHistoryAsync(showLatest: true);
        }

        void IPlanAiPanel.UseTableDefinitions(IPlanTableDefinitions definitions)
        {
            _tableSource = definitions;
            _includeTables.Visible = definitions is not null;
            UpdateSubmit();
            EnsureTableDefinitions();
        }

        /// <summary>
        /// True when the definitions are switched on, there is somewhere to read them from and masking doesn't withhold
        /// them - which is when a first analysis waits for them, so the request previewed is the one that goes.
        /// </summary>
        private bool WantsTableDefinitions =>
            _tableSource is not null && _includeTables.Checked && !_masking.Mask.MetadataOnly;

        /// <summary>A first analysis can't go yet: the definitions it would carry are still being read.</summary>
        private bool TableDefinitionsPending => WantsTableDefinitions && _statement is not null && _tableDefinitions is null;

        /// <summary>The include option or the masking changed: the request is rebuilt, and the definitions read if now wanted.</summary>
        private void TableOptionsChanged()
        {
            if (!WantsTableDefinitions)
            {
                // Not wanted after all - nothing to wait for.  Kept where they were read, for switching back.
                _tablesLoading?.Cancel();
                _tablesLoading = null;
                if (_tableDefinitions is null) _tablesNote = null;
            }

            RebuildPayload();
            EnsureTableDefinitions();
            UpdateSubmit();
        }

        /// <summary>Starts reading the statement's table definitions, when they are wanted, the tab is shown, and they aren't in or on their way.</summary>
        private void EnsureTableDefinitions()
        {
            if (!WantsTableDefinitions || _statement is null || _tableDefinitions is not null || _tablesLoading is not null) return;
            if (!Visible) return;

            _ = LoadTableDefinitionsAsync();
        }

        /// <summary>
        /// Reads the definition of each table the statement reads, through the Tables tab so each is read once for both.
        /// One that can't be read goes as a note saying why, so the model knows it wasn't shown it rather than that the
        /// table has no indexes.
        /// </summary>
        private async Task LoadTableDefinitionsAsync()
        {
            var statement = _statement;
            var source = _tableSource;
            var tables = PlanTables.In(statement).OrderByDescending(t => t.CostPercent).ToList();
            var loading = _tablesLoading = new CancellationTokenSource();

            if (tables.Count > 0)
            {
                _tablesNote = tables.Count == 1
                    ? $"Reading the definition of {tables[0].QualifiedName} for the request..."
                    : $"Reading the definitions of {tables.Count:N0} tables for the request...";
                _tablesNote += "  To send without them, untick Options > Include table definitions.";
                UpdateStatus();
                UpdateSubmit();
            }

            var definitions = await Task.WhenAll(tables.Select(async table =>
            {
                try
                {
                    var result = await source.GetAsync(table, loading.Token);
                    return ToDefinition(statement, table, result);
                }
                catch (OperationCanceledException) when (loading.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Unable to read the definition of {Table} for AI analysis", table.QualifiedName);
                    return PlanTableDefinition.Create(table.Database, table.SchemaQualifiedName, null, string.Empty, null,
                        "The definition couldn't be read: " + ex.Message);
                }
            }));

            // Another statement, switched off, or the tab closed while they were being read.
            if (IsDisposed || loading.IsCancellationRequested || !ReferenceEquals(statement, _statement)) return;

            _tablesLoading = null;
            loading.Dispose();
            _tableDefinitions = definitions;

            var failed = definitions.Count(d => !d.HasDdl);
            _tablesNote = failed == 0
                ? null
                : $"{failed:N0} of {definitions.Length:N0} table definitions couldn't be read - the request says why.";
            _includeTables.Text = definitions.Length == 0
                ? "Include table definitions"
                : $"Include table definitions ({definitions.Length - failed:N0})";

            RebuildPayload();

            // A restored conversation took the request as it stood when it was opened, which may have been before these
            // were in.  Nothing has been asked of it yet, so it can have them - with the options and the masking it was
            // opened with, not whatever the menu says now: switching masking off since then must not unmask a follow-up,
            // which isn't asked to confirm.
            if (_conversationPayloadIsProvisional && _conversationIncludesTables)
            {
                _conversationPayload = BuildPayload(_conversationIncludesXml, _conversationMask, includeTables: true);
            }

            UpdateSubmit();
        }

        /// <summary>A Tables tab result as it goes in the request, saying where it came from and how current it is.</summary>
        private static PlanTableDefinition ToDefinition(PlanStatement statement, PlanTable table, ObjectScriptResult result)
        {
            string source;
            if (result.Origin == ObjectScriptOrigin.Snapshot)
            {
                source = result.SnapshotValidated is { } validated
                    ? "schema snapshot taken " + validated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "schema snapshot";
                if (result.DefinitionSince is { } since)
                {
                    source += ", unchanged since " + since.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }
            }
            else
            {
                source = $"scripted from {result.SourceDescription ?? "the instance"} at " +
                         result.Retrieved.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }

            // The message only matters when there is no definition: alongside one it says how it was found.  The advice on
            // the table's missing index suggestions goes with a definition - it is worked out from one - numbered as the
            // viewer's Missing Indexes tab numbers them.
            var advice = result.Ddl is null ? null : TableDefinitionParser.Advise([statement], table, result.Ddl).ForTable(table.Key).Describe();
            return PlanTableDefinition.Create(table.Database, table.SchemaQualifiedName, result.TypeDescription, source,
                result.Ddl, result.Ddl is null ? result.Message : null, advice);
        }

        /// <summary>Submit is for a first analysis, which needs a service, a request, and the definitions it carries to be in.</summary>
        private void UpdateSubmit() =>
            _submit.Enabled = _service is not null && _payload is not null && _inFlight is null && !TableDefinitionsPending;

        /// <summary>
        /// The request for the statement shown with these options.  Built from the masked plan, so the preview is what
        /// goes, parameters and insights included; the definitions are masked the same way, and withheld by Metadata only.
        /// </summary>
        private PlanAnalysisPayload BuildPayload(bool includePlanXml, AiDataMask mask, bool includeTables)
        {
            var (plan, statement) = AiMasking.MaskPlan(_plan, _statement, mask);
            var tables = includeTables && _tableDefinitions is not null
                ? AiMasking.MaskTableDefinitions(_tableDefinitions, mask)
                : null;
            return PlanAnalysisPayload.Build(plan, statement, _instance, _fileName, includePlanXml, original: _statement,
                tableDefinitions: tables);
        }

        /// <summary>Rebuilds the payload and the preview from what is currently switched on.</summary>
        private void RebuildPayload()
        {
            if (_plan is null || _statement is null) return;

            _payloadMask = _masking.Mask;
            _payload = BuildPayload(_includePlanXml.Checked, _payloadMask, WantsTableDefinitions);

            // Metadata only withholds object definitions, so there are none to offer while it is on.
            _includeTables.Enabled = !_payloadMask.MetadataOnly;
            _includeTables.ToolTipText = _payloadMask.MetadataOnly
                ? "Metadata only withholds object definitions, so the table definitions are not sent."
                : IncludeTablesTip;

            _preview.Text = _payload.ToPreview().Replace("\n", Environment.NewLine);
            _identity.Text = $"Query {_payload.Signature}  Plan {_payload.PlanHash}";

            // The toggle carries the size, because the size is the whole of the decision it is asking
            // the reader to make - and in tokens as well as bytes, because tokens are what a model
            // refuses on.  A plan past anything says so; one that is merely large says how large and
            // stays theirs to send.
            var size = PlanAnalysisPayload.DescribeSize(_payload.PlanXmlLength);

            if (_payload.PlanXmlLength == 0)
            {
                _includePlanXml.Text = "Include plan XML";
            }
            else if (_includePlanXml.Checked && !_payload.PlanXmlIncluded)
            {
                _includePlanXml.Text = $"Include plan XML (too large to send: {size})";
            }
            else if (_payload.PlanXmlIsLarge)
            {
                _includePlanXml.Text = $"Include plan XML ({size})";
            }
            else
            {
                _includePlanXml.Text = "Include plan XML";
            }

            // The short version of it goes on the status line too.  The preview says the whole thing,
            // but it says it near the bottom of a long document, and this is the one part of it worth
            // having read before pressing Submit.
            _payloadNote = !_payload.PlanXmlIsLarge
                ? null
                : _payload.PlanXmlIncluded
                    ? $"Large plan: {size} of XML goes with this - the model may refuse it."
                    : $"The plan XML is {size} and is not being sent.";

            UpdateStatus();
        }

        /// <summary>
        /// Fills the Previous analyses drop-down, and when <paramref name="showLatest"/> shows the first
        /// entry - the newest conversation about this exact plan, or failing that the newest about the
        /// same query with a different plan.
        ///
        /// The fallback is worth having and worth labelling.  The same query with a different plan is
        /// often exactly what the reader needs to see - it is the other half of a regression - but an
        /// answer about a plan that is not the one on screen would be actively misleading if it were
        /// presented as one, so the status line says which it is.
        /// </summary>
        private async Task LoadHistoryAsync(bool showLatest)
        {
            var statement = _statement;
            var history = await PlanAnalysisHistory.FetchAsync(_payload?.Signature, _payload?.PlanHash);

            // A different statement was selected while this was in flight.
            if (IsDisposed || !ReferenceEquals(statement, _statement)) return;

            _history.DropDownItems.Clear();
            foreach (var entry in history)
            {
                var instance = string.IsNullOrEmpty(entry.Instance) ? string.Empty : $" on {entry.Instance}";
                var item = new ToolStripMenuItem(
                    $"{entry.GeneratedUtc.ToLocalTime():g}  {entry.Model}{instance}  ({entry.Scope}, {entry.Length})")
                {
                    Tag = entry
                };
                item.Click += async (_, _) => await ShowEntryAsync(entry);
                _history.DropDownItems.Add(item);
            }

            _history.Visible = history.Count > 0;
            if (history.Count == 0) return;

            // Once a conversation is on screen it stays: the reader is reading it, or has just asked for it.
            if (showLatest && _split.Panel2Collapsed && _inFlight is null)
            {
                await ShowEntryAsync(history[0]);
            }
        }

        /// <summary>
        /// Shows a stored conversation, saying what it is about and where it came from.  The reader can
        /// carry on adding to it: a conversation read back is a conversation, not a transcript.
        /// </summary>
        private async Task ShowEntryAsync(PlanAnalysisHistory.Entry entry)
        {
            if (_inFlight is not null) return;

            var statement = _statement;

            // A conversation stored before follow-ups existed has no id of its own.  Continuing it mints
            // one, so the answers added from here are stored as the exchange they are.
            var conversation = AiConversation.Restore(
                entry.ConversationId ?? Guid.NewGuid(),
                entry.Turns.Select(t => new AiConversation.Turn(t.Question, t.Analysis, t.Model, t.GeneratedUtc)));

            // The plan is not stored with its answer, so what a follow-up to this can carry is the
            // payload as it stands now.  Pinned at the moment it is restored for the same reason a
            // fresh one is: so the toggle cannot change it out from under the exchange.
            _conversationPayload = _payload;
            _conversationMask = _payloadMask;
            _conversationPayloadIsProvisional = true;

            // What _payload was built with: every change to these rebuilds it.
            _conversationIncludesXml = _includePlanXml.Checked;
            _conversationIncludesTables = WantsTableDefinitions;

            if (!await ShowConversationAsync(conversation, statement, entry.IsThisPlan)) return;

            foreach (var item in _history.DropDownItems.OfType<ToolStripMenuItem>())
            {
                item.Checked = ReferenceEquals(item.Tag, entry);
            }

            var age = entry.GeneratedUtc.ToLocalTime().ToString("g");
            var others = _history.DropDownItems.Count > 1
                ? $"  {_history.DropDownItems.Count} conversations are stored - see Previous analyses."
                : string.Empty;
            var thinner = entry.WithoutPlanXml
                ? "  It was produced from the summary alone, without the plan XML."
                : string.Empty;

            _analysisNote =
                $"Previous analysis of {entry.Scope}, by {entry.Model} on {age}.{thinner}{others}  " +
                "Generated advice - check it against the plan before acting on it.";
            _statusColour = entry.IsThisPlan ? DashColors.Information : DashColors.Warning;
            UpdateStatus();

            _submit.Text = "Analyse again";
            _submit.ToolTipText = "Start a new conversation about this plan.  Every answer is kept, and two runs over " +
                                  "the same plan rarely say quite the same thing.  To build on the analysis shown, ask " +
                                  "a follow-up instead.";
        }

        /// <summary>
        /// Composes the status line from the two things that arrive independently: what is on screen (a
        /// fresh answer, a stored one, or nothing yet) and whether a service is available to ask.  Both
        /// are found asynchronously, so whichever lands second must not erase the other.
        /// </summary>
        private void UpdateStatus()
        {
            // "Ready to submit" is only news before anything has been: once there is an answer, an error or
            // a request on its way, it says nothing.  The absence of a service is worth saying throughout -
            // it is why the button is disabled.
            var serviceNote = _service is not null && _analysisNote is not null ? null : _serviceNote;
            var parts = new[] { _analysisNote, serviceNote, _payloadNote, _tablesNote }.Where(p => !string.IsNullOrEmpty(p));

            _status.Text = string.Join("  ", parts);
            _status.ToolTipText = AIStatusText.ToolTip(parts);

            // The size note only colours the line while nothing more important is using it: an answer
            // that came back, or one that did not, is the more useful thing to be looking at by then.
            _status.ForeColor = _payloadNote is not null && _statusColour == DashColors.Information
                ? DashColors.Warning
                : _statusColour;
        }

        private async Task FindServiceAsync()
        {
            // Started from the UI thread, so the continuation comes back to it: no Invoke, and no handle
            // check either - the tab has usually never been shown at this point, and waiting for a handle
            // would leave the button disabled until it was.
            var service = await PlanAnalysisClient.FindServiceAsync();
            if (IsDisposed) return;

            // A service the user can't submit to - none configured, or no access to its API key - is no service
            // here: the request stays on screen, the buttons stay off, and the status line says why.
            _service = AIServiceAccess.Usable(service, out _noServiceReason);

            UpdateSubmit();

            _serviceNote = _service is null
                ? _noServiceReason
                : $"Ready to submit to {_service.ServiceUrl}.  Nothing is sent until you do.";

            UpdateStatus();
            UpdateCanAsk();

            // After the button, not before it: the list is a nicety, and a slow answer to it should not
            // keep the reader from submitting with the configured model.
            await _model.LoadAsync(_service);
        }

        /// <summary>
        /// Asks the model.  With no <paramref name="question"/> that starts a new conversation; with one it
        /// is the next turn of the conversation on screen, which goes up with the plan and everything said
        /// so far.
        /// </summary>
        private async Task SubmitAsync(string question = null)
        {
            if (_payload is null || _service is null || _inFlight is not null) return;

            // A follow-up with nothing to follow would be a first analysis with a question stuck on the
            // front, which is not what was asked for - and one that follows a conversation about another
            // plan would send this plan with that plan's transcript.  The ask box is disabled in both
            // cases; this is the belt to that braces.
            var continuing = question is null || !_currentIsThisPlan ? null : _current;
            if (question is not null && continuing is null) return;

            // A first analysis goes with the definitions the preview shows, so it waits for them - the button is
            // disabled meanwhile.  A follow-up carries what its conversation started with, so it needn't.
            if (continuing is null && TableDefinitionsPending) return;

            // What this conversation is about was settled when it started.  A first analysis sends what
            // is switched on now; a follow-up sends what the answer above it was given.
            var payload = continuing is null ? _payload : _conversationPayload ?? _payload;
            var mask = continuing is null || _conversationPayload is null ? _payloadMask : _conversationMask;
            if (continuing is null && !AiMasking.ConfirmUnmasked(mask, FindForm())) return;

            // Once something has been asked of a restored conversation, what it was given is settled: definitions that
            // arrive now don't change it under the question on its way.
            if (continuing is not null) _conversationPayloadIsProvisional = false;

            _inFlight = new CancellationTokenSource();
            _submit.Enabled = false;
            UpdateCanAsk();
            _analysisNote = question is null ? "Analysing..." : "Answering...";
            _statusColour = DashColors.Information;
            UpdateStatus();

            try
            {
                var statement = _statement;
                var result = await PlanAnalysisClient.AnalyseAsync(
                    payload, _service, _inFlight.Token, _instanceId, continuing, question, _model.SelectedModel, mask.Word);

                // The answer is stored either way; it just isn't shown against a statement selected while
                // it was coming.
                if (IsDisposed || !ReferenceEquals(statement, _statement)) return;

                if (!result.Success)
                {
                    _analysisNote = result.Error;
                    _statusColour = DashColors.Fail;
                    UpdateStatus();

                    // The question went nowhere, so it comes back rather than being lost with the attempt.
                    if (question is not null) _conversation.RestoreQuestion(question);
                    return;
                }

                // The service mints the conversation id when the caller had none, which is every first
                // analysis; a follow-up gets back the one it sent.
                var conversation = continuing ?? AiConversation.Restore(
                    result.ConversationId ?? Guid.NewGuid(),
                    Array.Empty<AiConversation.Turn>());

                conversation.Add(new AiConversation.Turn(
                    question,
                    result.Analysis ?? string.Empty,
                    result.Model,
                    result.GeneratedUtc ?? DateTime.UtcNow));

                // Held from here on, so that toggling the plan XML changes the next analysis rather
                // than the artifact this exchange is about.
                _conversationPayload = payload;
                _conversationMask = mask;
                _conversationPayloadIsProvisional = false;

                // A follow-up is the reader's own and is kept on their machine rather than in the
                // repository - see AiLocalConversationStore.  The opening analysis is shared and the
                // service has already recorded it.
                var storeNote = question is null
                    ? null
                    : await AiLocalConversationStore.AppendTurnAsync(
                        conversation.Id,
                        AiLocalConversationStore.Artifact.QueryPlan,
                        payload.Signature,
                        payload.PlanHash,
                        _instance,
                        payload.StatementText,
                        payload.Version,
                        new AiLocalConversationStore.StoredTurn(
                            question,
                            result.Analysis ?? string.Empty,
                            result.Model,
                            result.GeneratedUtc ?? DateTime.UtcNow));

                if (!await ShowConversationAsync(conversation, statement)) return;

                _analysisNote = $"Analysed by {result.Model ?? "the configured model"}.  " +
                                "Generated advice - check it against the plan before acting on it." +
                                (storeNote is null ? string.Empty : "  " + storeNote);
                _statusColour = storeNote is null ? DashColors.Success : DashColors.Warning;
                UpdateStatus();

                // The conversation just stored joins the list, alongside the ones it didn't replace.
                _submit.Text = "Analyse again";
                _ = LoadHistoryAsync(showLatest: false);
            }
            finally
            {
                _inFlight?.Dispose();
                _inFlight = null;

                if (!IsDisposed)
                {
                    UpdateSubmit();
                    UpdateCanAsk();

                    // Straight back to the box after a follow-up: the answer usually raises the next one.
                    if (question is not null) _conversation.FocusQuestion();
                }
            }
        }

        /// <summary>Puts a conversation on screen and makes it the one a follow-up continues.</summary>
        /// <returns>False when a different statement was selected while it was rendering, so the caller
        /// stops rather than describing this one over the top of that one.</returns>
        private async Task<bool> ShowConversationAsync(AiConversation conversation, PlanStatement statement, bool isThisPlan = true)
        {
            // Set before rendering, so a follow-up asked while it renders continues the right exchange.
            _current = conversation;
            _currentIsThisPlan = isThisPlan;

            if (!await _conversation.ShowAsync(conversation, () => !IsDisposed && ReferenceEquals(statement, _statement)))
            {
                return false;
            }

            // The request has done its job: the reader has either checked it or chosen not to, and the
            // answer is what they are here for.  One button brings it back.
            _split.Panel2Collapsed = false;
            _showRequest.Visible = true;
            _showRequest.Checked = false;
            ShowRequest(false);
            UpdateCanAsk();

            return true;
        }

        /// <summary>
        /// Whether a follow-up can be asked: there has to be something to follow, a service to ask it of,
        /// and nothing already in flight.
        /// </summary>
        private void UpdateCanAsk()
        {
            if (_service is null)
            {
                _conversation.SetCanAsk(false, _noServiceReason ?? AIServiceAccess.NotConfigured);
            }
            else if (_inFlight is not null)
            {
                _conversation.SetCanAsk(false, "Waiting for the model...");
            }
            else if (_current is { IsEmpty: false } && !_currentIsThisPlan)
            {
                _conversation.SetCanAsk(false,
                    "This conversation is about a different plan for the same query, so it cannot be added to.  " +
                    "Submit for analysis to start one about the plan on screen.");
            }
            else
            {
                _conversation.SetCanAsk(_current is { IsEmpty: false });
            }
        }

        private void ShowRequest(bool show)
        {
            _split.Panel1Collapsed = !show;
            if (!show) return;

            // A third to the request, the rest to the answer.
            var distance = _split.Height / 3;
            var maximum = _split.Height - _split.Panel2MinSize - _split.SplitterWidth;

            if (distance >= _split.Panel1MinSize && distance <= maximum) _split.SplitterDistance = distance;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inFlight?.Cancel();
                _tablesLoading?.Cancel();
            }
            base.Dispose(disposing);
        }
    }
}
