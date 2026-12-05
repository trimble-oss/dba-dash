using DBADashGUI.Theme;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Checks
{
    /// <summary>
    /// Adds references to the security checks - e.g. the IDs of a compliance framework's controls that a check covers.  Several can be added at once,
    /// one per line, so a framework's mapping can be pasted from a spreadsheet.
    /// </summary>
    public class SecurityCheckReferenceDialog : Form
    {
        private readonly ComboBox cboFramework = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 450, MaxLength = 50 };
        private readonly TextBox txtReferences = new() { Width = 450, Height = 200, Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, WordWrap = false };
        private readonly CheckBox chkReplace = new() { Text = "Replace the existing references for this framework", AutoSize = true };
        private readonly Button bttnOK = new() { Text = "&Add", AutoSize = true };
        private readonly Button bttnCancel = new() { Text = "&Cancel", AutoSize = true };
        private HashSet<int> checkIDs = new();

        /// <summary>Check to start the list with</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int? CheckID { get; set; }

        public SecurityCheckReferenceDialog()
        {
            Text = "Add Security Check References";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);
            CancelButton = bttnCancel;

            var lblFrameworkHelp = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(450, 0),
                Text = "The standard or policy the references are from - optional."
            };
            var lblReferencesHelp = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(450, 0),
                Text = "One per line: the check ID and the reference, separated by a tab, comma or space - in either order, so two columns can be pasted from a spreadsheet.  A check can have more than one reference."
            };

            var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            AddRow(layout, "Framework", cboFramework);
            AddRow(layout, "", lblFrameworkHelp);
            AddRow(layout, "References", txtReferences);
            AddRow(layout, "", lblReferencesHelp);
            AddRow(layout, "", chkReplace);

            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
            buttons.Controls.AddRange(new Control[] { bttnOK, bttnCancel });
            layout.Controls.Add(buttons, 0, layout.RowCount);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);

            bttnOK.Click += (_, _) => Save();
            bttnCancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
            Load += (_, _) => LoadLists();

            this.ApplyTheme();
        }

        private static void AddRow(TableLayoutPanel layout, string label, Control control)
        {
            var row = layout.RowCount++;
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(3, 6, 3, 3) }, 0, row);
            layout.Controls.Add(control, 1, row);
        }

        private void LoadLists()
        {
            var checks = new DataTable();
            var references = new DataSet();
            using (var cn = new SqlConnection(Common.ConnectionString))
            {
                using (var cmd = new SqlCommand("dbo.SecurityCheckConfig_Get", cn) { CommandType = CommandType.StoredProcedure })
                {
                    new SqlDataAdapter(cmd).Fill(checks);
                }
                using (var cmd = new SqlCommand("dbo.SecurityCheckReferences_Get", cn) { CommandType = CommandType.StoredProcedure })
                {
                    new SqlDataAdapter(cmd).Fill(references);
                }
            }
            checkIDs = checks.Rows.Cast<DataRow>().Select(r => (int)r["CheckID"]).ToHashSet();
            cboFramework.Items.AddRange(references.Tables[1].Rows.Cast<DataRow>().Select(r => (object)(string)r["Framework"]).ToArray());
            if (CheckID.HasValue)
            {
                txtReferences.Text = CheckID + " ";
                txtReferences.SelectionStart = txtReferences.Text.Length;
            }
            txtReferences.Select();
        }

        /// <summary>
        /// Reads a check ID and reference from each line.  The ID is the first value if it's a check, otherwise the last.  Lines that are blank are skipped
        /// and lines without a check are returned as errors.
        /// </summary>
        public static (List<(int CheckID, string Reference)> References, List<string> Errors) Parse(string text, ICollection<int> checkIDs)
        {
            var references = new List<(int, string)>();
            var errors = new List<string>();
            foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var separators = line.Contains('\t') ? new[] { '\t' } : line.Contains(',') ? new[] { ',' } : new[] { ' ' };
                var values = line.Split(separators, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
                if (values.Count >= 2 && int.TryParse(values[0], out var first) && checkIDs.Contains(first))
                {
                    references.Add((first, string.Join(" ", values.Skip(1))));
                }
                else if (values.Count >= 2 && int.TryParse(values[^1], out var last) && checkIDs.Contains(last))
                {
                    references.Add((last, string.Join(" ", values.Take(values.Count - 1))));
                }
                else
                {
                    errors.Add(line);
                }
            }
            return (references, errors);
        }

        private void Save()
        {
            var framework = cboFramework.Text.Trim();
            var (parsed, errors) = Parse(txtReferences.Text, checkIDs);
            var references = parsed.Distinct().ToList();
            if (errors.Count > 0)
            {
                MessageBox.Show("These lines don't have a check ID and a reference:\n\n" + string.Join("\n", errors.Take(20)) + (errors.Count > 20 ? $"\n... and {errors.Count - 20} more" : ""),
                    "Add References", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (references.Count == 0)
            {
                MessageBox.Show("Enter a check ID and a reference on each line.", "Add References", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var tooLong = references.FirstOrDefault(r => r.Reference.Length > 100);
            if (tooLong.Reference != null)
            {
                MessageBox.Show($"References can be up to 100 characters: {tooLong.Reference}", "Add References", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (chkReplace.Checked && MessageBox.Show($"Delete the existing references for {(framework == "" ? "no framework" : framework)} and add these?", "Replace References",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            var tvp = new DataTable();
            tvp.Columns.Add("CheckID", typeof(int));
            tvp.Columns.Add("Framework", typeof(string));
            tvp.Columns.Add("Reference", typeof(string));
            foreach (var (checkID, reference) in references)
            {
                tvp.Rows.Add(checkID, framework, reference);
            }
            int added, deleted;
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckReferences_Add", cn) { CommandType = CommandType.StoredProcedure };
                var p = cmd.Parameters.AddWithValue("References", tvp);
                p.SqlDbType = SqlDbType.Structured;
                p.TypeName = "dbo.SecurityCheckReferenceList";
                cmd.Parameters.AddWithValue("ReplaceFrameworks", chkReplace.Checked);
                cn.Open();
                using var rdr = cmd.ExecuteReader();
                rdr.Read();
                added = rdr.GetInt32(0);
                deleted = rdr.GetInt32(1);
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error adding the references");
                return;
            }
            MessageBox.Show($"{added} added" + (deleted > 0 ? $", {deleted} deleted" : "") + (references.Count > added ? $".  {references.Count - added} already existed." : ""),
                "Add References", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
        }
    }
}
