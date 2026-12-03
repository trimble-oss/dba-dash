using DBADash.PerformanceInsights;
using DBADashGUI.Theme;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    /// <summary>
    /// Picks where an instance's baseline comes from: the instance itself or another - a deleted one too, as it's most useful for the server
    /// this one replaced - and when: the previous weeks, the weeks before a date (the migration, say) or one day.
    /// </summary>
    internal sealed class BaselineSourceForm : Form
    {
        private sealed record Server(int InstanceID, string Name, bool IsActive, DateTime? LastCollectionUtc)
        {
            public override string ToString() => IsActive ? Name : Name + " (deleted)";
        }

        /// <summary>A server that hasn't been collected from for this long has no recent weeks to use, so the date is set to when it stopped</summary>
        private static readonly TimeSpan StoppedAfter = TimeSpan.FromDays(1);

        private readonly int viewedInstanceId;
        private readonly BaselineSource current;
        private List<Server> servers = new();
        private int? selectedInstanceId;

        /// <summary>The date was set for the selected server rather than by the user, so it changes with the server</summary>
        private bool dateSetForServer;

        private bool settingDate;

        private readonly TextBox txtFilter = new() { Dock = DockStyle.Fill, PlaceholderText = "Filter..." };
        private readonly ListBox lstServers = new() { Dock = DockStyle.Fill, IntegralHeight = false };
        private readonly RadioButton optPrevious = new() { Text = "&Previous 4 weeks (median)", AutoSize = true, Anchor = AnchorStyles.Left };
        private readonly RadioButton optBefore = new() { Text = "4 weeks &before (median):", AutoSize = true, Anchor = AnchorStyles.Left };
        private readonly RadioButton optDay = new() { Text = "Same times on a &day:", AutoSize = true, Anchor = AnchorStyles.Left };
        private readonly DateTimePicker dtpBefore = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "dd MMM yyyy HH:mm", Anchor = AnchorStyles.Left | AnchorStyles.Right, Enabled = false };
        private readonly DateTimePicker dtpDay = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "ddd dd MMM yyyy", Anchor = AnchorStyles.Left | AnchorStyles.Right, Enabled = false };
        private readonly Button bttnOK = new() { Text = "&OK", AutoSize = true, Enabled = false };
        private readonly Button bttnCancel = new() { Text = "&Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };

        /// <summary>The source picked - once the dialog is closed with OK</summary>
        public BaselineSource Source { get; private set; }

        public BaselineSourceForm(int instanceId, BaselineSource current)
        {
            viewedInstanceId = instanceId;
            this.current = current;

            Text = "Baseline Server and Date";
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            ShowIcon = false;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            ClientSize = new Size(LogicalToDeviceUnits(460), LogicalToDeviceUnits(520));
            MinimumSize = new Size(LogicalToDeviceUnits(380), LogicalToDeviceUnits(400));
            AcceptButton = bttnOK;
            CancelButton = bttnCancel;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 7, Padding = new Padding(LogicalToDeviceUnits(8)) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var lblHelp = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(LogicalToDeviceUnits(430), 0),
                Margin = new Padding(3, 3, 3, LogicalToDeviceUnits(8)),
                Text = "Compare with another server - the one this server replaced, for example - with the weeks before a migration, upgrade or release, or with a day when it was fine."
            };
            layout.Controls.Add(lblHelp, 0, 0);
            layout.SetColumnSpan(lblHelp, 2);
            layout.Controls.Add(txtFilter, 0, 1);
            layout.SetColumnSpan(txtFilter, 2);
            layout.Controls.Add(lstServers, 0, 2);
            layout.SetColumnSpan(lstServers, 2);
            layout.Controls.Add(optPrevious, 0, 3);
            layout.SetColumnSpan(optPrevious, 2);
            layout.Controls.Add(optBefore, 0, 4);
            layout.Controls.Add(dtpBefore, 1, 4);
            layout.Controls.Add(optDay, 0, 5);
            layout.Controls.Add(dtpDay, 1, 5);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
            buttons.Controls.Add(bttnCancel);
            buttons.Controls.Add(bttnOK);
            layout.Controls.Add(buttons, 0, 6);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);

            dtpBefore.Value = RoundToMinute((current.BeforeUtc ?? DateTime.UtcNow.Date).ToAppTimeZone());
            dtpDay.Value = current.Day?.ToDateTime(TimeOnly.MinValue) ?? DefaultDay(null);
            foreach (var opt in new[] { optPrevious, optBefore, optDay })
            {
                opt.CheckedChanged += (_, _) =>
                {
                    dtpBefore.Enabled = optBefore.Checked;
                    dtpDay.Enabled = optDay.Checked;
                    if (!settingDate) dateSetForServer = false;
                };
            }
            (current.Day != null ? optDay : current.BeforeUtc != null ? optBefore : optPrevious).Checked = true;
            dtpBefore.ValueChanged += (_, _) =>
            {
                if (!settingDate) dateSetForServer = false;
            };
            txtFilter.TextChanged += (_, _) => ShowServers(selectedInstanceId);
            lstServers.SelectedIndexChanged += (_, _) => ServerSelected();
            lstServers.DoubleClick += (_, _) => bttnOK.PerformClick();
            bttnOK.Click += (_, _) => Accept();
            Load += async (_, _) => await LoadServersAsync();
            this.ApplyTheme();
        }

        private async Task LoadServersAsync()
        {
            try
            {
                var connectionString = Common.ConnectionString;
                // Deleted instances too
                var instances = CommonData.GetInstancesAsync(Active: null);
                var lastCollections = Task.Run(() => GetLastCollections(connectionString));
                await Task.WhenAll(instances, lastCollections);
                if (IsDisposed) return;
                servers = instances.Result.Rows.Cast<DataRow>()
                    .GroupBy(r => (int)r["InstanceID"])
                    .Select(g => g.First())
                    .Select(r => new Server((int)r["InstanceID"], r["InstanceDisplayName"].ToString(), r["IsActive"] is true,
                        lastCollections.Result.TryGetValue(r["ConnectionID"].ToString() ?? string.Empty, out var last) ? last : null))
                    .OrderByDescending(s => s.InstanceID == viewedInstanceId)
                    .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                selectedInstanceId = current.InstanceFor(viewedInstanceId);
                ShowServers(selectedInstanceId);
                txtFilter.Focus();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading servers");
            }
        }

        private static Dictionary<string, DateTime> GetLastCollections(string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("dbo.MaxCollectionDateByInstance_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Config.DefaultCommandTimeout };
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            var dates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            while (rdr.Read())
            {
                if (!rdr.IsDBNull(1)) dates[rdr.GetString(0)] = rdr.GetDateTime(1);
            }
            return dates;
        }

        private void ShowServers(int? instanceId)
        {
            var filter = txtFilter.Text.Trim();
            var shown = servers.Where(s => filter.Length == 0 || s.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            lstServers.BeginUpdate();
            lstServers.Items.Clear();
            lstServers.Items.AddRange(shown.Cast<object>().ToArray());
            lstServers.SelectedItem = shown.FirstOrDefault(s => s.InstanceID == instanceId);
            lstServers.EndUpdate();
            bttnOK.Enabled = lstServers.SelectedItem != null;
        }

        private void ServerSelected()
        {
            bttnOK.Enabled = lstServers.SelectedItem != null;
            // Filtering the list selects the same server again, which must leave the date as the user has it
            if (lstServers.SelectedItem is not Server server || server.InstanceID == selectedInstanceId) return;
            selectedInstanceId = server.InstanceID;
            var stoppedAt = server.LastCollectionUtc is { } last && DateTime.UtcNow - last >= StoppedAfter ? last.ToAppTimeZone() : (DateTime?)null;
            if (!optDay.Checked) dtpDay.Value = DefaultDay(stoppedAt);
            if (!optPrevious.Checked && !dateSetForServer) return;
            settingDate = true;
            if (stoppedAt != null) dtpBefore.Value = RoundToMinute(stoppedAt.Value);
            (stoppedAt != null ? optBefore : optPrevious).Checked = true;
            dateSetForServer = stoppedAt != null;
            settingDate = false;
        }

        /// <summary>The same day of the week as the start of the date range, the week before - or the last one the server was collected from in full</summary>
        private static DateTime DefaultDay(DateTime? stoppedAt)
        {
            var day = DateRange.FromUTC.ToAppTimeZone().Date.AddDays(-7);
            while (day >= stoppedAt?.Date) day = day.AddDays(-7);
            return day;
        }

        private static DateTime RoundToMinute(DateTime d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0);

        private void Accept()
        {
            if (lstServers.SelectedItem is not Server server) return;
            DateTime? before = null;
            if (optBefore.Checked)
            {
                if (!dtpBefore.Value.TryAppTimeZoneToUtc(out var utc))
                {
                    MessageBox.Show(this, "That time doesn't exist - the clocks went forward.  Choose another.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                before = utc;
            }
            var day = optDay.Checked ? DateOnly.FromDateTime(dtpDay.Value) : (DateOnly?)null;
            Source = server.InstanceID == viewedInstanceId
                ? new BaselineSource(0, null, before, day)
                : new BaselineSource(server.InstanceID, server.Name, before, day);
            DialogResult = DialogResult.OK;
        }
    }
}
