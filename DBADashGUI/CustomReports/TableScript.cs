using DBADashGUI.Theme;
using DBADashGUI.Viewers;
using System;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.CustomReports
{
    /// <summary>A table's definition as the index reports read it, or why there is none.</summary>
    /// <param name="Result">What the source found.  Null when it couldn't be asked, or failed: <paramref name="Error"/> says why.</param>
    /// <param name="Error">Why there is no <paramref name="Result"/>.</param>
    /// <param name="CanScriptFromInstance">True when the instance can be asked for its current definition.</param>
    internal sealed record TableDefinitionRead(ObjectScriptResult Result, string Error, bool CanScriptFromInstance)
    {
        public bool HasDefinition => !string.IsNullOrWhiteSpace(Result?.Ddl);

        /// <summary>Why there is no definition.  Null when there is one.</summary>
        public string Missing => HasDefinition ? null : Error ?? Result?.Message ?? "It couldn't be scripted.";

        /// <summary>
        /// Reads a table's definition as the plan viewer's Tables tab does: the latest schema snapshot, or the instance
        /// through the DBA Dash service where there is none or it is over a week old (<see cref="SnapshotRefresh"/>).  Never throws.
        /// </summary>
        /// <param name="fromInstance">True to ask the instance, however new the snapshot is.</param>
        internal static async Task<TableDefinitionRead> GetAsync(int instanceId, ObjectScriptRequest request, bool fromInstance)
        {
            var canScript = false;
            try
            {
                var context = CommonData.Instances?.Rows.Cast<DataRow>().Any(r => r.Field<int>("InstanceID") == instanceId) == true
                    ? CommonData.GetDBADashContext(instanceId)
                    : null;
                if (RepositoryObjectScriptSource.Create(context) is not { } definitions || string.IsNullOrEmpty(request.Database))
                {
                    return new TableDefinitionRead(null, "Its instance or database is no longer listed, so its definition can't be read.", false);
                }

                canScript = definitions.CanScriptFromInstance;
                return new TableDefinitionRead(await definitions.GetAsync(request, fromInstance, CancellationToken.None), null, canScript);
            }
            catch (Exception ex)
            {
                Serilog.Log.Information(ex, "Definition of {Table} couldn't be read", request.Name);
                return new TableDefinitionRead(null, "Its definition couldn't be read: " + ex.Message, canScript);
            }
        }

        /// <summary>
        /// Where the definition came from, to go in a sentence: "the schema snapshot taken 2026-12-01 06:00, 16 days ago",
        /// "SQL01 just now".  Null when there is none.
        /// </summary>
        public string Source =>
            !HasDefinition ? null
            : Result.Origin == ObjectScriptOrigin.Instance ? (Result.SourceDescription ?? "the instance") + " just now"
            : Result.SnapshotValidated is { } taken
                ? "the schema snapshot taken " + taken.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) +
                  (Result.IsOldSnapshot ? $", {SnapshotRefresh.Age(Result.SnapshotAge!.Value)} ago" : string.Empty)
                : "the latest schema snapshot";
    }

    /// <summary>A script made from a table's definition, and what the definition was.</summary>
    /// <param name="Script">The script.  Null to leave what is shown as it is.</param>
    internal sealed record TableScript(string Script, TableDefinitionRead Definition);

    /// <summary>
    /// Shows a table's script and how current it is, with a button to get it from the instance: the toolbar items that go
    /// with the script beside the Table Indexes grid, and with the scripts the reports' links open in a window.
    /// </summary>
    internal sealed class TableScriptLoader
    {
        private readonly Action<string> show;
        private Func<bool, Task<TableScript>> reader;

        /// <summary>Counts the reads, so one that finishes after a later one started is dropped.</summary>
        private int reads;

        private readonly ToolStripButton refresh = new("Refresh from Instance")
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            ToolTipText = "Script the table as it is on the instance now, rather than as at the last schema snapshot",
            Visible = false
        };

        private readonly ToolStripLabel status = new();

        /// <param name="toolStrip">Where the button and the status go.</param>
        /// <param name="show">Shows a script.</param>
        public TableScriptLoader(ToolStrip toolStrip, Action<string> show)
        {
            this.show = show;
            refresh.Click += async (_, _) => await ReadAsync(fromInstance: true);

            // The button first: where there isn't room for both it is the status that moves to the overflow menu, and the
            // script says where it came from too
            toolStrip.Items.Add(refresh);
            toolStrip.Items.Add(status);
        }

        /// <summary>Reads a script and shows it, with <paramref name="pending"/> until it is in.</summary>
        /// <param name="read">Reads it - given true to ask the instance for the table's definition.</param>
        public Task LoadAsync(Func<bool, Task<TableScript>> read, string pending)
        {
            reader = read;
            refresh.Visible = false;
            show(pending);
            return ReadAsync(fromInstance: false);
        }

        /// <summary>Shows text with no table behind it, dropping any read on its way.</summary>
        public void Clear(string text)
        {
            reads++;
            reader = null;
            refresh.Visible = false;
            SetStatus(string.Empty, null, DashColors.Information);
            show(text);
        }

        private async Task ReadAsync(bool fromInstance)
        {
            if (reader == null) return;
            var thisRead = ++reads;
            refresh.Enabled = false;
            SetStatus(fromInstance ? "Scripting from the instance..." : "Reading the definition...", null, DashColors.Information);

            TableScript script;
            try
            {
                script = await reader(fromInstance);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Table script couldn't be written");
                script = new TableScript(null, new TableDefinitionRead(null, ex.Message, refresh.Visible));
            }

            if (thisRead != reads || status.IsDisposed) return;

            var definition = script.Definition;
            refresh.Enabled = true;
            refresh.Visible = definition.CanScriptFromInstance;
            if (!definition.HasDefinition)
            {
                // Asked for a newer script and there isn't one: the one shown is worth more than a note saying so
                if (!fromInstance && script.Script != null) show(script.Script);
                SetStatus(fromInstance ? "Refresh failed" : "No definition", definition.Missing, fromInstance ? DashColors.Fail : DashColors.Warning);
                return;
            }

            if (script.Script != null) show(script.Script);
            var result = definition.Result;
            SetStatus(Summary(result), result.Describe(), result.NeedsWarning ? DashColors.Warning : DashColors.Information);
        }

        /// <summary>What <see cref="ObjectScriptResult.Describe"/> says in full, short enough to go beside the button.</summary>
        private static string Summary(ObjectScriptResult result)
        {
            if (result.Origin == ObjectScriptOrigin.Instance) return $"From the instance at {result.Retrieved.ToString("HH:mm", CultureInfo.CurrentCulture)}";
            if (result.IsOldSnapshot) return $"Snapshot is {SnapshotRefresh.Age(result.SnapshotAge!.Value)} old";
            return result.SnapshotValidated is { } taken ? "Snapshot " + taken.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : "Schema snapshot";
        }

        private void SetStatus(string text, string toolTip, Color color)
        {
            status.Text = text;
            status.ToolTipText = toolTip ?? text;
            status.ForeColor = color;
        }
    }
}
