using DBADashGUI.Theme;
using Microsoft.Data.SqlClient;
using System;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    /// <summary>
    /// Excludes findings of a security check - for an instance or all instances.  The pattern is matched against the finding's item with LIKE.
    /// </summary>
    public class SecurityCheckExclusionDialog : Form
    {
        private readonly ComboBox cboCheck = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 450 };
        private readonly RadioButton optInstance = new() { AutoSize = true, Checked = true };
        private readonly RadioButton optAll = new() { Text = "All instances", AutoSize = true };
        private readonly TextBox txtPattern = new() { Width = 450, MaxLength = 400 };
        private readonly TextBox txtReason = new() { Width = 450, Height = 60, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, MaxLength = 1000 };
        private readonly Label lblItem = new() { AutoSize = true, MaximumSize = new Size(450, 0) };
        private readonly Button bttnOK = new() { Text = "&Exclude", AutoSize = true };
        private readonly Button bttnCancel = new() { Text = "&Cancel", AutoSize = true };

        /// <summary>The instance the exclusion is for.  -1 for all instances only.</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int InstanceID { get; set; } = -1;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int? CheckID { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ItemPattern { get; set; } = "";

        public SecurityCheckExclusionDialog()
        {
            Text = "Exclude Security Check Findings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);
            AcceptButton = bttnOK;
            CancelButton = bttnCancel;

            var scope = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
            scope.Controls.AddRange(new Control[] { optInstance, optAll });

            var lblPatternHelp = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(450, 0),
                Text = "Matched against the finding's item with LIKE - % for any characters, _ for any one character.  [%], [_] and [[] match the characters themselves."
            };

            var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            AddRow(layout, "Check", cboCheck);
            AddRow(layout, "For", scope);
            AddRow(layout, "Item Pattern", txtPattern);
            AddRow(layout, "", lblItem);
            AddRow(layout, "", lblPatternHelp);
            AddRow(layout, "Reason", txtReason);

            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
            buttons.Controls.AddRange(new Control[] { bttnOK, bttnCancel });
            layout.Controls.Add(buttons, 0, layout.RowCount);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);

            cboCheck.SelectedIndexChanged += (_, _) => lblItem.Text = cboCheck.SelectedItem is CheckItem check && !string.IsNullOrEmpty(check.ItemDescription) ? $"Item: {check.ItemDescription}" : "";
            bttnOK.Click += (_, _) => Save();
            bttnCancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
            Load += (_, _) => LoadChecks();

            this.ApplyTheme();
        }

        private static void AddRow(TableLayoutPanel layout, string label, Control control)
        {
            var row = layout.RowCount++;
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(3, 6, 3, 3) }, 0, row);
            layout.Controls.Add(control, 1, row);
        }

        /// <summary>A LIKE pattern that matches the text exactly.</summary>
        public static string EscapeLike(string text) =>
            text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

        private void LoadChecks()
        {
            var dt = new DataTable();
            using (var cn = new SqlConnection(Common.ConnectionString))
            using (var cmd = new SqlCommand("dbo.SecurityCheckConfig_Get", cn) { CommandType = CommandType.StoredProcedure })
            {
                new SqlDataAdapter(cmd).Fill(dt);
            }
            var checks = dt.Rows.Cast<DataRow>()
                .Where(r => r["IsManual"] is false)
                .Select(r => new CheckItem((int)r["CheckID"], (string)r["CheckName"], r["ItemDescription"] as string))
                .ToArray();
            cboCheck.Items.AddRange(checks);
            cboCheck.SelectedItem = checks.FirstOrDefault(c => c.CheckID == CheckID) ?? checks.FirstOrDefault();
            cboCheck.Enabled = CheckID == null;

            if (InstanceID > 0)
            {
                optInstance.Text = "This instance: " + (CommonData.Instances?.Rows.Cast<DataRow>()
                    .FirstOrDefault(r => r["InstanceID"] is int id && id == InstanceID)?["InstanceDisplayName"] as string ?? InstanceID.ToString());
            }
            else
            {
                optInstance.Visible = false;
                optAll.Checked = true;
            }
            txtPattern.Text = ItemPattern;
        }

        private void Save()
        {
            if (cboCheck.SelectedItem is not CheckItem check || string.IsNullOrWhiteSpace(txtPattern.Text))
            {
                MessageBox.Show("Select a check and enter an item pattern.", "Exclude", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckExclusion_Add", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("InstanceID", optAll.Checked ? -1 : InstanceID);
                cmd.Parameters.AddWithValue("CheckID", check.CheckID);
                cmd.Parameters.AddWithValue("ItemPattern", txtPattern.Text.Trim());
                cmd.Parameters.AddWithValue("Reason", string.IsNullOrWhiteSpace(txtReason.Text) ? DBNull.Value : txtReason.Text.Trim());
                cn.Open();
                cmd.ExecuteNonQuery();
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error adding the exclusion");
                return;
            }
            DialogResult = DialogResult.OK;
        }

        private sealed record CheckItem(int CheckID, string CheckName, string ItemDescription)
        {
            public override string ToString() => $"{CheckID} - {CheckName}";
        }
    }
}
