using DBADash;
using DBADash.Reports;
using DBADashGUI.CustomReports;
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
    /// Security check configuration for all instances (root) or an instance: whether each check is enabled, the severity of a failure, its
    /// threshold and notes - plus exclusions, and users' references for the checks (e.g. a compliance framework's control IDs).  Where they
    /// aren't set, an instance inherits the root's configuration, which inherits the check's default.  Changes are saved as they're made.
    /// </summary>
    public class SecurityCheckConfigForm : Form
    {
        private const string Inherit = "Inherit";
        private static readonly string[] EnabledOptions = { Inherit, "Yes", "No" };
        private static readonly string[] SeverityOptions = { Inherit, "Critical", "Warning" };

        private readonly ThemedTabControl tabs = new() { Dock = DockStyle.Fill };
        private readonly DBADashDataGridView dgvChecks = NewGrid();
        private readonly DBADashDataGridView dgvExclusions = NewGrid();
        private readonly DBADashDataGridView dgvReferences = NewGrid();
        private readonly ToolStripButton tsAllLevels = new("All Levels", Properties.Resources.Filter_16x)
        {
            CheckOnClick = true,
            Checked = true,
            ToolTipText = "Show the exclusions for each instance as well as those for all instances"
        };
        private readonly Label lblLevel = new() { AutoSize = true, Font = new Font(DefaultFont, FontStyle.Bold), Margin = new Padding(3, 8, 3, 8) };
        private bool loading;

        /// <summary>-1 for the root (all instances)</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int InstanceID { get; set; } = -1;

        /// <summary>Check to select when the form opens</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int? FocusCheckID { get; set; }

        /// <summary>0 for checks, 1 for exclusions, 2 for references</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int SelectedTab { get; set; }

        /// <summary>Whether anything was changed - the report needs refreshing</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool HasChanges { get; private set; }

        private bool IsRoot => InstanceID == -1;

        public SecurityCheckConfigForm()
        {
            Text = "Security Check Configuration";
            Size = new Size(1300, 750);
            StartPosition = FormStartPosition.CenterParent;
            ShowIcon = false;
            ShowInTaskbar = false;
            MinimizeBox = false;

            var tabChecks = new TabPage("Checks");
            var lblHelp = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(3),
                Text = "Inherit takes the value shown in brackets - the root configuration for an instance, or the check's default.  Changes are saved straight away."
            };
            tabChecks.Controls.Add(dgvChecks);
            tabChecks.Controls.Add(lblHelp);

            var tabExclusions = new TabPage("Exclusions");
            var exclusionsToolStrip = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            var tsAdd = new ToolStripButton("Add", Properties.Resources.NewRule_16x) { ToolTipText = "Exclude findings of a check" };
            tsAdd.Click += (_, _) => AddExclusion();
            exclusionsToolStrip.Items.Add(tsAdd);
            tsAllLevels.CheckedChanged += (_, _) => LoadExclusions();
            exclusionsToolStrip.Items.Add(tsAllLevels);
            tabExclusions.Controls.Add(dgvExclusions);
            tabExclusions.Controls.Add(exclusionsToolStrip);

            var tabReferences = new TabPage("References");
            var referencesToolStrip = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            var tsAddReference = new ToolStripButton("Add", Properties.Resources.NewRule_16x) { ToolTipText = "Add references to the checks, e.g. the IDs of a compliance framework's controls.  Paste a list to add several." };
            tsAddReference.Click += (_, _) => AddReferences();
            referencesToolStrip.Items.Add(tsAddReference);
            var lblReferencesHelp = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(3),
                Text = "References apply to all instances.  They're shown with the checks in the security report."
            };
            tabReferences.Controls.Add(dgvReferences);
            tabReferences.Controls.Add(lblReferencesHelp);
            tabReferences.Controls.Add(referencesToolStrip);

            tabs.TabPages.AddRange(new[] { tabChecks, tabExclusions, tabReferences });

            var bttnClose = new Button { Text = "&Close", AutoSize = true, Anchor = AnchorStyles.Right };
            bttnClose.Click += (_, _) => Close();
            CancelButton = bttnClose;
            var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom };
            footer.Controls.Add(bttnClose);

            Controls.Add(tabs);
            Controls.Add(lblLevel);
            lblLevel.Dock = DockStyle.Top;
            Controls.Add(footer);

            dgvChecks.CellValueChanged += DgvChecks_CellValueChanged;
            dgvChecks.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (dgvChecks.IsCurrentCellDirty && dgvChecks.CurrentCell is DataGridViewComboBoxCell) dgvChecks.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            dgvChecks.CellValidating += DgvChecks_CellValidating;
            dgvChecks.CellBeginEdit += (_, e) =>
            {
                if (dgvChecks.Columns[e.ColumnIndex].Name is not ("ThresholdSetting" or "CriticalThresholdSetting")) return;
                e.Cancel = ((DataRowView)dgvChecks.Rows[e.RowIndex].DataBoundItem).Row["HasThreshold"] is false;
            };
            dgvChecks.DataError += (_, e) => e.ThrowException = false;
            dgvExclusions.CellContentClick += DgvExclusions_CellContentClick;
            dgvReferences.CellContentClick += DgvReferences_CellContentClick;
            dgvChecks.CellDoubleClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && dgvChecks.Columns[e.ColumnIndex].Name == "ReferenceList") AddReferences((int)dgvChecks.Rows[e.RowIndex].Cells["CheckID"].Value);
            };

            Load += (_, _) =>
            {
                lblLevel.Text = IsRoot ? "Root - all instances" : "Instance: " + InstanceName(InstanceID);
                tsAllLevels.Visible = IsRoot;
                LoadChecks();
                LoadExclusions();
                LoadReferences();
                tabs.SelectedIndex = SelectedTab;
                this.ApplyTheme();
            };
        }

        private static DBADashDataGridView NewGrid() => new()
        {
            Dock = DockStyle.Fill,
            AutoGenerateColumns = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.CellSelect
        };

        private static string InstanceName(int instanceID) =>
            CommonData.Instances?.Rows.Cast<DataRow>().FirstOrDefault(r => r["InstanceID"] is int id && id == instanceID)?["InstanceDisplayName"] as string ?? instanceID.ToString();

        #region Checks

        private void LoadChecks()
        {
            loading = true;
            try
            {
                BindChecks(GetChecks());
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading the security checks");
            }
            finally
            {
                loading = false;
            }
        }

        private DataTable GetChecks()
        {
            var ds = new DataSet();
            using (var cn = new SqlConnection(Common.ConnectionString))
            using (var cmd = new SqlCommand("dbo.SecurityCheckConfig_Get", cn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("InstanceID", InstanceID);
                new SqlDataAdapter(cmd).Fill(ds);
            }
            var dt = ds.Tables[0];
            // The references come as rows, in number order here as everywhere they're shown
            SecurityReportReferences.SetReferenceList(dt, ds.Tables[1]);
            dt.Columns.Add("EnabledSetting", typeof(string));
            dt.Columns.Add("InheritedEnabled", typeof(string));
            dt.Columns.Add("SeveritySetting", typeof(string));
            dt.Columns.Add("InheritedSeverity", typeof(string));
            dt.Columns.Add("ThresholdSetting", typeof(string));
            dt.Columns.Add("InheritedThreshold", typeof(string));
            dt.Columns.Add("CriticalThresholdSetting", typeof(string));
            dt.Columns.Add("InheritedCriticalThreshold", typeof(string));
            dt.Columns.Add("NotesSetting", typeof(string));
            foreach (DataRow row in dt.Rows)
            {
                var level = IsRoot ? "Root" : "Instance";
                row["EnabledSetting"] = (row[level + "IsEnabled"].DBNullToNull() as bool?) switch { true => "Yes", false => "No", _ => Inherit };
                row["SeveritySetting"] = ToNullableInt(row[level + "Severity"]) switch { 1 => "Critical", 2 => "Warning", _ => Inherit };
                row["ThresholdSetting"] = ToNullableInt(row[level + "Threshold"])?.ToString() ?? "";
                row["CriticalThresholdSetting"] = ToNullableInt(row[level + "CriticalThreshold"])?.ToString() ?? "";
                row["NotesSetting"] = row[IsRoot ? "RootNotes" : "InstanceNotes"];
                SetInherited(row);
            }
            dt.AcceptChanges();
            return dt;
        }

        private void BindChecks(DataTable dt)
        {
            if (dgvChecks.Columns.Count == 0) AddCheckColumns();
            var firstDisplayed = dgvChecks.FirstDisplayedScrollingRowIndex;
            var currentRow = dgvChecks.CurrentCell?.RowIndex ?? -1;
            var currentColumn = dgvChecks.CurrentCell?.ColumnIndex ?? -1;
            dgvChecks.DataSource = new DataView(dt);
            if (firstDisplayed >= 0 && firstDisplayed < dgvChecks.RowCount) dgvChecks.FirstDisplayedScrollingRowIndex = firstDisplayed;
            if (currentRow >= 0 && currentRow < dgvChecks.RowCount) dgvChecks.CurrentCell = dgvChecks.Rows[currentRow].Cells[currentColumn];
            var focus = currentRow >= 0 ? null : dgvChecks.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => FocusCheckID.HasValue && (int)r.Cells["CheckID"].Value == FocusCheckID);
            if (focus != null)
            {
                dgvChecks.CurrentCell = focus.Cells["EnabledSetting"];
                dgvChecks.FirstDisplayedScrollingRowIndex = Math.Max(0, focus.Index - 5);
            }
        }

        private static int? ToNullableInt(object value) => value == DBNull.Value ? null : Convert.ToInt32(value);

        /// <summary>The values that apply when this level inherits - from the root for an instance, otherwise the check's default.</summary>
        private void SetInherited(DataRow row)
        {
            var fromRoot = !IsRoot;
            var rootEnabled = fromRoot ? row["RootIsEnabled"].DBNullToNull() as bool? : null;
            var rootSeverity = fromRoot ? ToNullableInt(row["RootSeverity"]) : null;
            var rootThreshold = fromRoot ? ToNullableInt(row["RootThreshold"]) : null;
            var rootCriticalThreshold = fromRoot ? ToNullableInt(row["RootCriticalThreshold"]) : null;
            row["InheritedEnabled"] = Describe((rootEnabled ?? (bool)row["DefaultIsEnabled"]) ? "Yes" : "No", rootEnabled.HasValue);
            row["InheritedSeverity"] = Describe((rootSeverity ?? Convert.ToInt32(row["DefaultSeverity"])) == 1 ? "Critical" : "Warning", rootSeverity.HasValue);
            row["InheritedThreshold"] = row["HasThreshold"] is true ? Describe((rootThreshold ?? (int)row["DefaultThreshold"]).ToString("N0"), rootThreshold.HasValue) : "";
            row["InheritedCriticalThreshold"] = row["HasThreshold"] is true
                ? Describe((rootCriticalThreshold ?? ToNullableInt(row["DefaultCriticalThreshold"]))?.ToString("N0") ?? "None", rootCriticalThreshold.HasValue)
                : "";
        }

        private static string Describe(string value, bool isRoot) => $"{value} ({(isRoot ? "root" : "default")})";

        private void AddCheckColumns()
        {
            dgvChecks.Columns.AddRange(
                new DataGridViewTextBoxColumn { Name = "CheckID", DataPropertyName = "CheckID", HeaderText = "ID", ReadOnly = true, Width = 50 },
                new DataGridViewTextBoxColumn { Name = "Category", DataPropertyName = "Category", HeaderText = "Category", ReadOnly = true, Width = 160 },
                new DataGridViewTextBoxColumn { Name = "CheckName", DataPropertyName = "CheckName", HeaderText = "Check", ReadOnly = true, Width = 330 },
                new DataGridViewTextBoxColumn { Name = "Tier", DataPropertyName = "Tier", HeaderText = "Tier", ReadOnly = true, Width = 70, ToolTipText = "Baseline checks apply to every instance.  Enhanced checks are a higher bar and are disabled by default." },
                new DataGridViewComboBoxColumn { Name = "EnabledSetting", DataPropertyName = "EnabledSetting", HeaderText = "Enabled", DataSource = EnabledOptions, Width = 80, FlatStyle = FlatStyle.Flat },
                new DataGridViewTextBoxColumn { Name = "InheritedEnabled", DataPropertyName = "InheritedEnabled", HeaderText = "Inherited Enabled", ReadOnly = true, Width = 110 },
                new DataGridViewComboBoxColumn { Name = "SeveritySetting", DataPropertyName = "SeveritySetting", HeaderText = "Severity", DataSource = SeverityOptions, Width = 90, FlatStyle = FlatStyle.Flat, ToolTipText = "Status of the check when it fails" },
                new DataGridViewTextBoxColumn { Name = "InheritedSeverity", DataPropertyName = "InheritedSeverity", HeaderText = "Inherited Severity", ReadOnly = true, Width = 120 },
                new DataGridViewTextBoxColumn { Name = "ThresholdSetting", DataPropertyName = "ThresholdSetting", HeaderText = "Threshold", Width = 80, ToolTipText = "Blank to inherit.  Only for checks with a threshold - see the check's tooltip." },
                new DataGridViewTextBoxColumn { Name = "InheritedThreshold", DataPropertyName = "InheritedThreshold", HeaderText = "Inherited Threshold", ReadOnly = true, Width = 120 },
                new DataGridViewTextBoxColumn { Name = "CriticalThresholdSetting", DataPropertyName = "CriticalThresholdSetting", HeaderText = "Critical Threshold", Width = 110, ToolTipText = "Findings beyond it are critical, whatever the severity.  Blank to inherit.  Only for checks with a threshold." },
                new DataGridViewTextBoxColumn { Name = "InheritedCriticalThreshold", DataPropertyName = "InheritedCriticalThreshold", HeaderText = "Inherited Critical Threshold", ReadOnly = true, Width = 160 },
                new DataGridViewTextBoxColumn { Name = "NotesSetting", DataPropertyName = "NotesSetting", HeaderText = "Notes", Width = 250, MaxInputLength = 1000, ToolTipText = IsRoot ? "Notes for the check, e.g. why it's configured this way" : "Notes for the check on this instance" },
                new DataGridViewTextBoxColumn { Name = "RootNotes", DataPropertyName = "RootNotes", HeaderText = "Root Notes", ReadOnly = true, Width = 200, Visible = !IsRoot, ToolTipText = "Notes for all instances.  The instance's notes are shown instead where there are some." },
                new DataGridViewTextBoxColumn { Name = "ReferenceList", DataPropertyName = "ReferenceList", HeaderText = "References", ReadOnly = true, Width = 180, ToolTipText = "References for the check.  Double-click to add one, or see the References tab." },
                new DataGridViewTextBoxColumn { Name = "ThresholdDescription", DataPropertyName = "ThresholdDescription", HeaderText = "Threshold Description", ReadOnly = true, Width = 300 },
                new DataGridViewTextBoxColumn { Name = "UpdatedBy", DataPropertyName = "UpdatedBy", HeaderText = "Updated By", ReadOnly = true, Width = 140, ToolTipText = "Who last changed the configuration at this level" },
                new DataGridViewTextBoxColumn { Name = "UpdatedDate", DataPropertyName = "UpdatedDate", HeaderText = "Updated (UTC)", ReadOnly = true, Width = 130 }
            );
            dgvChecks.CellToolTipTextNeeded += (_, e) =>
            {
                if (e.RowIndex < 0) return;
                var row = ((DataRowView)dgvChecks.Rows[e.RowIndex].DataBoundItem).Row;
                e.ToolTipText = dgvChecks.Columns[e.ColumnIndex].Name switch
                {
                    "CheckName" => ((string)row["Description"]).WrapToolTip(),
                    "NotesSetting" or "RootNotes" or "ReferenceList" => (row[dgvChecks.Columns[e.ColumnIndex].DataPropertyName] as string)?.WrapToolTip() ?? "",
                    _ => e.ToolTipText
                };
            };
        }

        /// <summary>The largest threshold dbo.SecurityCheckConfig_Upd accepts - 100 years, for the thresholds in days</summary>
        private const int MaxThreshold = 36500;

        private void DgvChecks_CellValidating(object sender, DataGridViewCellValidatingEventArgs e)
        {
            var column = dgvChecks.Columns[e.ColumnIndex];
            if (column.Name is not ("ThresholdSetting" or "CriticalThresholdSetting")) return;
            var value = Convert.ToString(e.FormattedValue)?.Trim();
            if (string.IsNullOrEmpty(value) || int.TryParse(value, out var threshold) && threshold is >= 0 and <= MaxThreshold) return;
            MessageBox.Show($"Enter a whole number from 0 to {MaxThreshold:N0}, or leave it blank to inherit.", column.HeaderText, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            e.Cancel = true;
        }

        private void DgvChecks_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (loading || e.RowIndex < 0) return;
            var name = dgvChecks.Columns[e.ColumnIndex].Name;
            if (name is not ("EnabledSetting" or "SeveritySetting" or "ThresholdSetting" or "CriticalThresholdSetting" or "NotesSetting")) return;
            var row = ((DataRowView)dgvChecks.Rows[e.RowIndex].DataBoundItem).Row;
            var isEnabled = (string)row["EnabledSetting"] switch { "Yes" => true, "No" => false, _ => (bool?)null };
            var severity = (string)row["SeveritySetting"] switch { "Critical" => 1, "Warning" => 2, _ => (int?)null };
            var threshold = int.TryParse(Convert.ToString(row["ThresholdSetting"])?.Trim(), out var t) ? t : (int?)null;
            var criticalThreshold = int.TryParse(Convert.ToString(row["CriticalThresholdSetting"])?.Trim(), out var ct) ? ct : (int?)null;
            var notes = Convert.ToString(row["NotesSetting"])?.Trim();
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckConfig_Upd", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("InstanceID", InstanceID);
                cmd.Parameters.AddWithValue("CheckID", (int)row["CheckID"]);
                cmd.Parameters.AddWithValue("IsEnabled", (object)isEnabled ?? DBNull.Value);
                cmd.Parameters.AddWithValue("Severity", (object)severity ?? DBNull.Value);
                cmd.Parameters.AddWithValue("Threshold", (object)threshold ?? DBNull.Value);
                cmd.Parameters.AddWithValue("CriticalThreshold", (object)criticalThreshold ?? DBNull.Value);
                cmd.Parameters.AddWithValue("Notes", string.IsNullOrEmpty(notes) ? DBNull.Value : notes);
                cn.Open();
                using (var rdr = cmd.ExecuteReader())
                {
                    var saved = rdr.Read();
                    row["UpdatedBy"] = saved ? rdr["UpdatedBy"] : DBNull.Value;
                    row["UpdatedDate"] = saved ? rdr["UpdatedDate"] : DBNull.Value;
                }
                HasChanges = true;
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error updating the security check configuration");
                BeginInvoke(LoadChecks);
            }
        }

        #endregion Checks

        #region Exclusions

        private void LoadExclusions()
        {
            var dt = new DataTable();
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckExclusions_Get", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("InstanceID", IsRoot && tsAllLevels.Checked ? DBNull.Value : (object)InstanceID);
                new SqlDataAdapter(cmd).Fill(dt);
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading the exclusions");
                return;
            }
            if (dgvExclusions.Columns.Count == 0)
            {
                dgvExclusions.Columns.AddRange(
                    new DataGridViewTextBoxColumn { Name = "ExclusionLevel", DataPropertyName = "ExclusionLevel", HeaderText = "Level", ReadOnly = true, Width = 70, ToolTipText = "Root exclusions apply to all instances.  Where an instance's exclusion matches a finding too, it's the one that excludes it." },
                    new DataGridViewTextBoxColumn { Name = "InstanceDisplayName", DataPropertyName = "InstanceDisplayName", HeaderText = "Instance", ReadOnly = true, Width = 180 },
                    new DataGridViewTextBoxColumn { Name = "CheckID", DataPropertyName = "CheckID", HeaderText = "ID", ReadOnly = true, Width = 50 },
                    new DataGridViewTextBoxColumn { Name = "CheckName", DataPropertyName = "CheckName", HeaderText = "Check", ReadOnly = true, Width = 300 },
                    new DataGridViewTextBoxColumn { Name = "ItemPattern", DataPropertyName = "ItemPattern", HeaderText = "Item Pattern", ReadOnly = true, Width = 250 },
                    new DataGridViewTextBoxColumn { Name = "ExcludedFindingCount", DataPropertyName = "ExcludedFindingCount", HeaderText = "Findings Excluded", ReadOnly = true, Width = 80, ToolTipText = "Current findings the exclusion matches" },
                    new DataGridViewTextBoxColumn { Name = "Reason", DataPropertyName = "Reason", HeaderText = "Reason", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 150 },
                    new DataGridViewTextBoxColumn { Name = "CreatedBy", DataPropertyName = "CreatedBy", HeaderText = "Created By", ReadOnly = true, Width = 140 },
                    new DataGridViewTextBoxColumn { Name = "CreatedDate", DataPropertyName = "CreatedDate", HeaderText = "Created (UTC)", ReadOnly = true, Width = 130 },
                    new DataGridViewLinkColumn { Name = "Delete", HeaderText = "", Text = "Delete", UseColumnTextForLinkValue = true, Width = 60 },
                    new DataGridViewTextBoxColumn { Name = "ExclusionID", DataPropertyName = "ExclusionID", Visible = false }
                );
            }
            dgvExclusions.DataSource = new DataView(dt);
        }

        private void AddExclusion()
        {
            var current = dgvChecks.CurrentRow?.DataBoundItem as DataRowView;
            using var frm = new SecurityCheckExclusionDialog { InstanceID = InstanceID };
            if (current != null && current.Row["IsManual"] is false)
            {
                frm.CheckID = (int)current.Row["CheckID"];
            }
            if (frm.ShowDialog(this) != DialogResult.OK) return;
            HasChanges = true;
            LoadExclusions();
        }

        private void DgvExclusions_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || dgvExclusions.Columns[e.ColumnIndex].Name != "Delete") return;
            var row = ((DataRowView)dgvExclusions.Rows[e.RowIndex].DataBoundItem).Row;
            if (MessageBox.Show($"Delete the exclusion of {row["ItemPattern"]} for {row["CheckName"]} ({row["InstanceDisplayName"]})?", "Delete Exclusion", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckExclusion_Del", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("ExclusionID", (int)row["ExclusionID"]);
                cn.Open();
                cmd.ExecuteNonQuery();
                HasChanges = true;
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error deleting the exclusion");
                return;
            }
            LoadExclusions();
        }

        #endregion Exclusions

        #region References

        private void LoadReferences()
        {
            var ds = new DataSet();
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckReferences_Get", cn) { CommandType = CommandType.StoredProcedure };
                new SqlDataAdapter(cmd).Fill(ds);
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading the references");
                return;
            }
            if (dgvReferences.Columns.Count == 0)
            {
                dgvReferences.Columns.AddRange(
                    new DataGridViewTextBoxColumn { Name = "Framework", DataPropertyName = "Framework", HeaderText = "Framework", ReadOnly = true, Width = 180 },
                    new DataGridViewTextBoxColumn { Name = "Reference", DataPropertyName = "Reference", HeaderText = "Reference", ReadOnly = true, Width = 150 },
                    new DataGridViewTextBoxColumn { Name = "CheckID", DataPropertyName = "CheckID", HeaderText = "ID", ReadOnly = true, Width = 50 },
                    new DataGridViewTextBoxColumn { Name = "Category", DataPropertyName = "Category", HeaderText = "Category", ReadOnly = true, Width = 160 },
                    new DataGridViewTextBoxColumn { Name = "CheckName", DataPropertyName = "CheckName", HeaderText = "Check", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 200 },
                    new DataGridViewTextBoxColumn { Name = "CreatedBy", DataPropertyName = "CreatedBy", HeaderText = "Created By", ReadOnly = true, Width = 140 },
                    new DataGridViewTextBoxColumn { Name = "CreatedDate", DataPropertyName = "CreatedDate", HeaderText = "Created (UTC)", ReadOnly = true, Width = 130 },
                    new DataGridViewLinkColumn { Name = "Delete", HeaderText = "", Text = "Delete", UseColumnTextForLinkValue = true, Width = 60 },
                    new DataGridViewTextBoxColumn { Name = "ReferenceID", DataPropertyName = "ReferenceID", Visible = false }
                );
            }
            dgvReferences.DataSource = new DataView(SortReferences(ds.Tables[0]));
        }

        /// <summary>By framework and reference in number order (1.2 before 1.10) - which a DataView's sort can't do.  Otherwise in the procedure's order (by check).</summary>
        private static DataTable SortReferences(DataTable references)
        {
            var sorted = references.Clone();
            foreach (var row in references.Rows.Cast<DataRow>()
                         .OrderBy(r => r["Framework"] as string, NaturalStringComparer.Instance)
                         .ThenBy(r => r["Reference"] as string, NaturalStringComparer.Instance))
            {
                sorted.ImportRow(row);
            }
            sorted.AcceptChanges();
            return sorted;
        }

        private void AddReferences(int? checkID = null)
        {
            using var frm = new SecurityCheckReferenceDialog { CheckID = checkID };
            if (frm.ShowDialog(this) != DialogResult.OK) return;
            ReferencesChanged();
        }

        private void ReferencesChanged()
        {
            HasChanges = true;
            LoadReferences();
            LoadChecks();
        }

        private void DgvReferences_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || dgvReferences.Columns[e.ColumnIndex].Name != "Delete") return;
            var row = ((DataRowView)dgvReferences.Rows[e.RowIndex].DataBoundItem).Row;
            if (MessageBox.Show($"Delete the reference {row["Framework"]} {row["Reference"]} for {row["CheckName"]}?", "Delete Reference", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                using var cn = new SqlConnection(Common.ConnectionString);
                using var cmd = new SqlCommand("dbo.SecurityCheckReference_Del", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("ReferenceID", (int)row["ReferenceID"]);
                cn.Open();
                cmd.ExecuteNonQuery();
            }
            catch (SqlException ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error deleting the reference");
                return;
            }
            ReferencesChanged();
        }

        #endregion References
    }
}
