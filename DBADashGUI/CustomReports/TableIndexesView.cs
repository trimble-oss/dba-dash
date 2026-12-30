using DBADashGUI.SchemaCompare;
using DBADashGUI.Theme;
using DBADashGUI.Viewers;
using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Integration;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// The Table Indexes report with the table's script beside the grid: the indexes' sizes and usage on the left, what they
    /// are - keys, filters, storage, constraints - on the right.  Opened from a table in the index reports and Table Size.
    ///
    /// <para>The script is read as the plan viewer's Tables tab reads it - the latest schema snapshot, or the instance through
    /// the DBA Dash service where there is none or it is old - so it shows a note until it's in.  The bar above it says how
    /// current it is and can get it from the instance (<see cref="TableScriptLoader"/>).  Opened from Missing Indexes, the
    /// table's suggestions follow it, checked against its indexes (see <see cref="MissingIndexScriptLinkColumnInfo"/>).</para>
    /// </summary>
    internal class TableIndexesView : CustomReportView
    {
        private readonly CodeEditor editor = new() { IsReadOnly = true, Mode = CodeEditorModes.SQL };
        private readonly SplitContainer split;
        private bool splitPlaced;

        /// <summary>What the script shows - so a refresh of the same table doesn't read it again.</summary>
        private (int InstanceID, string Database, string Schema, string Table, MissingIndexTable MissingIndexes)? shown;

        /// <summary>Reads the script, with how current it is and a button to get it from the instance above it.</summary>
        private readonly TableScriptLoader loader;

        /// <summary>What the panel shows: the grid, the script or both.</summary>
        private enum Panes
        {
            Both,
            Indexes,
            Script
        }

        private static readonly (Panes Panes, string Text)[] PaneChoices =
        [
            (Panes.Both, "Indexes and script"),
            (Panes.Indexes, "Indexes only"),
            (Panes.Script, "Script only")
        ];

        /// <summary>A choice of three rather than two toggles: it says what is showing, and there is no "neither" to refuse.</summary>
        private readonly ToolStripDropDownButton tsShow = new()
        {
            Alignment = ToolStripItemAlignment.Right,
            ToolTipText = "Show the indexes grid, the table's script, or both"
        };

        public TableIndexesView()
        {
            split = ResultsSidePanel();
            var scriptBar = new ToolStrip { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
            loader = new TableScriptLoader(scriptBar, script => editor.Text = script);
            split.Panel2.Controls.Add(new EditorHost(editor) { Dock = DockStyle.Fill });
            split.Panel2.Controls.Add(scriptBar);

            foreach (var (panes, text) in PaneChoices)
            {
                var item = new ToolStripMenuItem(text) { Tag = panes };
                item.Click += (_, _) => ShowPanes(panes);
                tsShow.DropDownItems.Add(item);
            }
            ToolStrip.Items.Add(tsShow);
            ToolStrip.Items.Add(new ToolStripSeparator { Alignment = ToolStripItemAlignment.Right });
            ShowPanes(Panes.Both);
        }

        /// <summary>The grid, the script or both.  The script is read when it is shown, not while it is hidden.</summary>
        private void ShowPanes(Panes panes)
        {
            foreach (var item in tsShow.DropDownItems.OfType<ToolStripMenuItem>()) item.Checked = (Panes)item.Tag! == panes;
            tsShow.Text = "Show: " + PaneChoices.Single(c => c.Panes == panes).Text;

            // Shown before the other is hidden: a SplitContainer can't have both panels collapsed
            split.Panel1Collapsed = false;
            split.Panel2Collapsed = false;
            split.Panel1Collapsed = panes == Panes.Script;
            split.Panel2Collapsed = panes == Panes.Indexes;
            if (panes == Panes.Both) PlaceSplitter(force: true);
            if (panes != Panes.Indexes) _ = ShowScriptAsync();
        }

        protected override void OnPostGridRefresh()
        {
            base.OnPostGridRefresh();
            PlaceSplitter();
            _ = ShowScriptAsync();
        }

        /// <summary>The grid a little wider than the script - its columns are many, the script's lines long but few.</summary>
        private void PlaceSplitter(bool force = false)
        {
            if ((splitPlaced && !force) || split.Width <= 0 || split.Panel1Collapsed || split.Panel2Collapsed) return;
            try
            {
                split.SplitterDistance = Math.Max(split.Panel1MinSize, split.Width * 11 / 20);
                splitPlaced = true;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
        }

        private Task ShowScriptAsync()
        {
            if (split.Panel2Collapsed || reportDS == null) return Task.CompletedTask; // Hidden, or the grid isn't in yet: read when it is
            var missingIndexes = (Report as TableIndexesSystemReport)?.MissingIndexes;
            var table = missingIndexes != null
                ? (missingIndexes.InstanceID, missingIndexes.Database, missingIndexes.Schema, missingIndexes.Table, missingIndexes)
                : FromResults();
            if (table == null)
            {
                shown = null;
                loader.Clear("/* The table's indexes aren't collected - no definition to show. */\n");
                return Task.CompletedTask;
            }

            if (table.Equals(shown)) return Task.CompletedTask;
            shown = table;
            var (instanceId, database, schema, name, _) = table.Value;
            if (missingIndexes != null)
            {
                return loader.LoadAsync(fromInstance => MissingIndexScriptNavigator.ScriptAsync(missingIndexes, includeDefinition: true, fromInstance),
                    MissingIndexScriptNavigator.PendingScript(missingIndexes, includeDefinition: true));
            }

            var request = new ObjectScriptRequest(database, schema, name);
            return loader.LoadAsync(fromInstance => TableDefinitionNavigator.ScriptAsync(instanceId, request, fromInstance),
                TableDefinitionNavigator.PendingScript(schema + "." + name));
        }

        /// <summary>The table the grid is for, from its first row - null when it has none.</summary>
        private (int, string, string, string, MissingIndexTable)? FromResults()
        {
            if (reportDS == null || reportDS.Tables.Count == 0 || reportDS.Tables[0].Rows.Count == 0) return null;
            var row = reportDS.Tables[0].Rows[0];
            var columns = row.Table.Columns;
            if (!columns.Contains("InstanceID") || !columns.Contains("Database") || !columns.Contains("SchemaName") || !columns.Contains("ObjectName")) return null;
            if (row["InstanceID"] is not int instanceId || row["Database"] is not string database ||
                row["SchemaName"] is not string schema || row["ObjectName"] is not string name)
            {
                return null;
            }

            return (instanceId, database, schema, name, null);
        }

        /// <summary>The editor, themed with the rest of the view: the theme doesn't reach into an ElementHost's WPF content.</summary>
        private sealed class EditorHost : ElementHost, IThemedControl
        {
            private readonly CodeEditor hosted;

            public EditorHost(CodeEditor editor)
            {
                hosted = editor;
                Child = editor;
            }

            public void ApplyTheme(BaseTheme theme)
            {
                BackColor = theme.BackgroundColor;
                hosted.ApplyTheme(theme);
            }
        }
    }

    /// <summary>
    /// The Table Indexes report opened from a missing index suggestion: it carries the table's suggestions for the script
    /// beside the grid.  Not serialized - a report saved or copied goes without them, and shows the plain definition.
    /// </summary>
    internal class TableIndexesSystemReport : SystemReport
    {
        [Newtonsoft.Json.JsonIgnore]
        public MissingIndexTable MissingIndexes { get; init; }

        public static TableIndexesSystemReport For(MissingIndexTable missingIndexes) =>
            TableIndexesReport.Configure(new TableIndexesSystemReport { MissingIndexes = missingIndexes });
    }
}
