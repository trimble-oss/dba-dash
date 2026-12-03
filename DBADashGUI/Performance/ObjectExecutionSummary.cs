using DBADash;
using DBADash.PerformanceInsights;
using DBADashGUI.Charts;
using DBADashGUI.Theme;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DBADashGUI.Performance
{
    public partial class ObjectExecutionSummary : UserControl, ISetContext, IRefreshData
    {
        public ObjectExecutionSummary()
        {
            InitializeComponent();
            dgv.RegisterClearFilter(tsClearFilter);
            dgv.GridFilterChanged += (sender, args) =>
            {
                if (dgv.RowFilter == string.Empty)
                {
                    txtSearch.Text = string.Empty;
                }
            };
            splitContainer1.Panel1Collapsed = true;
            // As the menu's other items, or it inherits the button's font - bold while there's a comparison
            tsBaselineSource.Font = ts4WeekBaseline.Font;
            tsCompare.DropDownItems.Insert(tsCompare.DropDownItems.IndexOf(ts4WeekBaseline) + 1, tsBaselineSource);
            tsBaselineSource.Click += (_, _) =>
            {
                // A change of source refreshes the baseline if it's already selected
                var selected = CompareBaseline;
                if (!BaselineSources.Pick(FindForm(), InstanceID) || selected) return;
                TsSetOffset_Click(ts4WeekBaseline, EventArgs.Empty);
            };
            // The baseline says where it comes from, which depends on the instance
            tsCompare.DropDownOpening += (_, _) =>
            {
                ts4WeekBaseline.Text = BaselineSources.CompareMenuText(InstanceID);
                tsBaselineSource.Enabled = InstanceID > 0;
            };
            baselineRefresh = new RefreshWhenShown(this, RefreshData);
            BaselineSources.OnChanged(this, instanceId =>
            {
                if (!IsDisposed && CurrentContext != null && instanceId == InstanceID && CompareBaseline) baselineRefresh.Request();
            });
        }

        /// <summary>For a baseline that now comes from somewhere else</summary>
        private readonly RefreshWhenShown baselineRefresh;

        private readonly ToolStripMenuItem tsBaselineSource = new("Another Server or Date...");

        /// <summary>Where the median baseline comes from.  Only for one instance - the source is an instance's</summary>
        private BaselineSource BaselineSource => InstanceID > 0 ? BaselineSources.For(InstanceID) : BaselineSource.Default;

        /// <summary>The ObjectID on the baseline's instance for each object in the grid, where the baseline is from another instance</summary>
        private readonly Dictionary<long, long> baselineObjectIDs = new();

        private string Instance => CurrentContext.InstanceName;
        private int InstanceID => CurrentContext.InstanceID;
        private int DatabaseID => CurrentContext.DatabaseID;
        private long ObjectID => CurrentContext.Type.IsQueryStoreObjectType() ? CurrentContext.ObjectID : -1;

        private string ObjectName => CurrentContext.Type.IsQueryStoreObjectType() ? CurrentContext.ObjectName : string.Empty;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool UseGlobalTime { get => hostDateRange == null && !tsDateRange.Visible; set => tsDateRange.Visible = !value && hostDateRange == null; }

        private DateRangeToolStripMenuItem hostDateRange;

        /// <summary>
        /// A date range owned by the window hosting the control, used instead of the control's own - e.g. the object detail
        /// window's, which all its tabs share.  The control's own picker is hidden.  The host refreshes the control when it
        /// changes.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public DateRangeToolStripMenuItem HostDateRange
        {
            get => hostDateRange;
            set
            {
                hostDateRange = value;
                if (value != null) tsDateRange.Visible = false;
            }
        }

        private DateTime FromUTC => hostDateRange?.DateFromUtc ?? (UseGlobalTime
            ? DateRange.FromUTC
            : tsDateRange.DateFromUtc);

        private DateTime ToUTC => hostDateRange?.DateToUtc ?? (UseGlobalTime
            ? DateRange.ToUTC
            : tsDateRange.DateToUtc);

        private TimeSpan SelectedTimeSpan => hostDateRange?.ActualTimeSpan ?? (UseGlobalTime
            ? DateRange.TimeSpan
            : tsDateRange.SelectedTimeSpan ?? TimeSpan.FromMinutes(60));

        private DBADashContext CurrentContext;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Types
        {
            get => tsType.DropDownItems.Cast<ToolStripMenuItem>().Where(mnu => mnu.Checked).Aggregate("", (current, mnu) => current + ((current.Length > 0 ? "," : "") + mnu.Tag));
            set
            {
                var types = value.Split(',');
                foreach (ToolStripMenuItem mnu in tsType.DropDownItems)
                {
                    mnu.Checked = types.Contains(mnu.Tag);
                }
            }
        }

        /// <summary>The offset in minutes of the Compare To choice, or 0 where it isn't an offset (None, Previous, Baseline, Custom)</summary>
        private int CompareOffset => int.TryParse(SelectedCompareOffsetItem.Tag?.ToString(), out var offset) ? offset : 0;

        /// <summary>The median of the same time in the previous weeks - a baseline on the chart, not a period to compare the grid to</summary>
        private bool CompareBaseline => SelectedCompareOffsetItem.Tag?.ToString() == ComparePeriods.Baseline;

        /// <summary>The grid has compare columns for a period compared to, or for the median of the baseline weeks</summary>
        private bool ShowCompareColumns => HasCompare || CompareBaseline;

        private DateTime _compareTo = DateTime.MinValue;
        private DateTime _compareFrom = DateTime.MinValue;

        /// <summary>The period choice that is checked.  The average line is a check too, but it isn't a period, so it's left out.</summary>
        private ToolStripMenuItem SelectedCompareOffsetItem => CompareMenuPeriods.FirstOrDefault(mnu => mnu.Checked, tsNoCompare);

        private IEnumerable<ToolStripMenuItem> CompareMenuPeriods => tsCompare.DropDownItems.OfType<ToolStripMenuItem>().Where(mnu => mnu != tsCompareAverage && mnu != tsBaselineSource);

        private DateTime CompareTo
        {
            get
            {
                if (tsPreviousPeriod.Checked)
                {
                    return FromUTC;
                }
                return CompareOffset > 0
                    ? ToUTC.AddMinutes(-CompareOffset)
                    : _compareTo;
            }
        }

        private DateTime CompareFrom
        {
            get
            {
                if (tsPreviousPeriod.Checked)
                {
                    return FromUTC.AddSeconds(-SelectedTimeSpan.TotalSeconds);
                }
                return CompareOffset > 0 ? FromUTC.AddMinutes(-CompareOffset) :
                    _compareFrom;
            }
        }

        private bool HasCompare => CompareFrom != DateTime.MinValue && CompareFrom != DateTime.MaxValue &&
                                   CompareTo != DateTime.MinValue && CompareTo != DateTime.MaxValue;

        private readonly List<DataGridViewColumn> StandardCols = new()
        {
            new DataGridViewTextBoxColumn() { Name = "DB", DataPropertyName = "DB",DisplayIndex=0 },
                                                                        new DataGridViewTextBoxColumn() { Name = "Schema", DataPropertyName = "SchemaName",DisplayIndex=1},
                                                                        new DataGridViewLinkColumn { Name = "Name", DataPropertyName = "ObjectName",DisplayIndex=2, SortMode = DataGridViewColumnSortMode.Automatic, LinkColor = DashColors.LinkColor},
                                                                        new DataGridViewTextBoxColumn() { Name = "Type", DataPropertyName = "TypeDescription",DisplayIndex=3}
        };

        private readonly List<DataGridViewColumn> Cols = new()
        { new DataGridViewTextBoxColumn()  { Name= "Total Duration (sec)",Visible=false, DataPropertyName = "total_duration_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.000" } },
                                                                        new DataGridViewTextBoxColumn()  { Name= "Total Duration (ms/sec)", DataPropertyName = "duration_ms_per_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.####" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Avg Duration (sec)", DataPropertyName = "avg_duration_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.000" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Executions", Visible=false, DataPropertyName = "execution_count" },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Executions /min", DataPropertyName = "execs_per_min", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###"} },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Max Executions /min", DataPropertyName = "max_execs_per_min", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###"} },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Total CPU (sec)",Visible=false, DataPropertyName = "total_cpu_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Total CPU (ms/sec)", DataPropertyName = "cpu_ms_per_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Avg CPU (sec)", DataPropertyName = "avg_cpu_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Total Physical Reads",Visible=false, DataPropertyName = "total_physical_reads", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Avg Physical Reads", DataPropertyName = "avg_physical_reads", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Total Logical Reads", DataPropertyName = "total_logical_reads", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Avg Logical Reads",Visible=false, DataPropertyName = "avg_logical_reads", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Total Writes", Visible=false,DataPropertyName = "total_writes", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Avg Writes",Visible=false, DataPropertyName = "avg_writes", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0" } },
                                                                        new DataGridViewTextBoxColumn()  { Name = "Period Time (sec)",Visible=false, DataPropertyName = "period_time_sec", DefaultCellStyle = new DataGridViewCellStyle() { Format = "#,##0.###" } },
                                                                        new DataGridViewLinkColumn() { Name = "Query Stats", Text = "Query Stats", UseColumnTextForLinkValue = true, ToolTipText = "Statement level stats for the object, in the object detail window" },
                                                                        new DataGridViewLinkColumn() { Name = "Query Store", Text = "Query Store", UseColumnTextForLinkValue = true }
        };

        private void TsColumn_Click(object sender, EventArgs e)
        {
            if (sender.GetType() != typeof(ToolStripMenuItem)) return;
            var mnu = (ToolStripMenuItem)sender;
            foreach (var name in new[] { mnu.Text, "Baseline " + mnu.Text })
            {
                if (dgv.Columns.Contains(name))
                {
                    dgv.Columns[name]!.Visible = mnu.Checked;
                }
            }
        }

        public List<DataGridViewColumn> Columns
        {
            get
            {
                var _cols = new List<DataGridViewColumn>();
                _cols.AddRange(StandardCols.ToArray());
                var displayIdx = _cols.Count;
                foreach (var col in Cols)
                {
                    col.DisplayIndex = displayIdx;
                    col.Visible = true;
                    _cols.Add(col);
                    displayIdx += 1;
                    if (!ShowCompareColumns || col is DataGridViewLinkColumn) continue; // A link has nothing to compare
                    var compareCol = new DataGridViewTextBoxColumn
                    {
                        Name = "Baseline " + col.Name,
                        DataPropertyName = "compare_" + col.DataPropertyName,
                        DisplayIndex = displayIdx,
                        DefaultCellStyle = col.DefaultCellStyle.Clone()
                    };
                    compareCol.DefaultCellStyle.BackColor = Color.BlanchedAlmond;
                    compareCol.DefaultCellStyle.ForeColor = DashColors.TrimbleBlue;
                    _cols.Add(compareCol);
                    displayIdx += 1;
                    if (col.DataPropertyName is "avg_duration_sec" or "avg_cpu_sec")
                    {
                        var diffCol = new DataGridViewTextBoxColumn() { Name = "Diff " + col.Name.Replace("sec", "%"), DataPropertyName = "diff_" + col.DataPropertyName.Replace("_sec", "_pct"), DisplayIndex = displayIdx };
                        diffCol.DefaultCellStyle.Format = "P2";
                        diffCol.DefaultCellStyle.BackColor = Color.AliceBlue;
                        _cols.Add(diffCol);
                        displayIdx += 1;
                    }
                }

                return _cols;
            }
        }

        public void SetContext(DBADashContext context) => SetContext(context, false);

        /// <summary>The instances the data is for.  Show Hidden changes them for the same context.</summary>
        private HashSet<int> loadedInstanceIDs;

        public void SetContext(DBADashContext context, bool forceRefresh)
        {
            // Going back to the tab keeps the data, scroll position and selection
            if (!forceRefresh && context == CurrentContext && loadedInstanceIDs?.SetEquals(context.InstanceIDs) == true) return;
            CurrentContext = context;
            // Hide menu items that are not applicable when an individual object is selected
            lblSearch.Visible = ObjectID <= 0;
            tsClearFilter.Visible = ObjectID <= 0;
            txtSearch.Visible = ObjectID <= 0;
            tsSep1.Visible = ObjectID <= 0;
            RefreshData();
        }

        public void RefreshData()
        {
            baselineRefresh.Refreshed();
            loadedInstanceIDs = CurrentContext?.InstanceIDs;
            if (CompareBaseline)
            {
                ts4WeekBaseline.Text = BaselineSources.CompareMenuText(InstanceID);
                tsCompare.Text = "Baseline: " + ts4WeekBaseline.Text;
            }
            var status = FromUTC.ToAppTimeZone() + " - " + ToUTC.ToAppTimeZone() + (HasCompare ? ", baseline: " + CompareFrom.ToAppTimeZone() + " - " + CompareTo.ToAppTimeZone()
                : CompareBaseline ? ", baseline: " + BaselineSource.DescribeBaseline(ComparePeriods.BaselineWeeks, DateHelper.AppTimeZone, (FromUTC, ToUTC)) : "");
            lblStatus.ForeColor = Color.Black;
            lblStatus.Text = "Refreshing Data...";
            Cursor = Cursors.WaitCursor;
            Application.DoEvents();
            try
            {
                if (objectExecutionLineChart1.InstanceID != InstanceID)
                {
                    splitContainer1.Panel1Collapsed = true;
                }
                var filter = dgv.RowFilter;
                dgv.DataSource = null;

                var dt = GetObjectExecutionStatsSummary();

                dgv.Columns.Clear();
                dgv.AutoGenerateColumns = false;
                UpdateCompareButtonFont();
                dgv.DataSource = new DataView(dt, filter, "total_duration_sec DESC", DataViewRowState.CurrentRows);
                dgv.Columns.AddRange(Columns.ToArray());
                dgv.Columns["Query Store"].Visible = CurrentContext.CanMessage && CurrentContext.InstanceSupportsQueryStore;
                dgv.ReplaceSpaceWithNewLineInHeaderTextToImproveColumnAutoSizing();
                dgv.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells);
                dgv.ApplyTheme();
                if (dgv.Rows.Count == 0)
                {
                    splitContainer1.Panel2Collapsed = true;
                    splitContainer1.Panel1Collapsed = true;
                }
                else if (dt.Rows.Count == 1)
                {
                    RefreshChart((long)dt.Rows[0]["ObjectID"], (string)dt.Rows[0]["ObjectName"]);
                }
                else if (splitContainer1.Panel1Collapsed == false)
                {
                    RefreshChart();
                }
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                CommonShared.ShowExceptionDialog(ex);
                status = "Error: " + ex.Message;
            }
            finally
            {
                Cursor = Cursors.Default;
            }
            lblStatus.Text = status;
        }

        private DataTable GetObjectExecutionStatsSummary()
        {
            baselineObjectIDs.Clear();
            var dt = GetObjectExecutionStatsSummary(FromUTC, ToUTC, HasCompare);
            if (CompareBaseline)
            {
                AddBaselineCompare(dt);
            }
            return dt;
        }

        /// <summary>
        /// The compare columns for the median baseline.  The summary is read for each of the baseline weeks, and each
        /// compare_ value is the median of the weeks' values for that object (where the object had activity in the week).
        /// The diff columns are then worked out from those medians, as the summary does for a single compare period.
        /// The weeks can be one day instead, where the median is just its value, and can be another instance's, where an object is the one with the
        /// same database, schema, name and type.
        /// </summary>
        private void AddBaselineCompare(DataTable dt)
        {
            var source = BaselineSource;
            var fromUtc = FromUTC;
            var weeks = ComparePeriods.Windows(ComparePeriods.Baseline, fromUtc, ToUTC, source)
                .Select(w => GetObjectExecutionStatsSummary(w.From, w.To, false, source.InstanceID, ComparePeriods.FilterUtcOffset(ComparePeriods.Baseline, fromUtc, w.From)))
                .ToList();

            string KeyOf(DataRow row) => source.IsOtherInstance
                ? string.Join('\0', row["DB"], row["SchemaName"], row["ObjectName"], row["ObjectType"])
                : $"{row["InstanceID"]}|{row["ObjectID"]}";
            static bool IsMeasure(DataColumn c) =>
                !c.ColumnName.StartsWith("compare_", StringComparison.Ordinal) && !c.ColumnName.StartsWith("diff_", StringComparison.Ordinal) &&
                c.ColumnName is not ("InstanceID" or "ObjectID" or "ConnectionID") &&
                c.DataType is var t && (t == typeof(double) || t == typeof(decimal) || t == typeof(long) || t == typeof(int) || t == typeof(float));

            var measures = weeks.SelectMany(w => w.Columns.Cast<DataColumn>()).Where(IsMeasure).Select(c => c.ColumnName).Distinct().ToList();
            foreach (var name in measures.Append("diff_avg_duration_pct").Append("diff_avg_cpu_pct"))
            {
                var compareName = name.StartsWith("diff_", StringComparison.Ordinal) ? name : "compare_" + name;
                // The summary always has compare_ columns, as integers for the counts.  A median can be fractional, so each is replaced as a double
                if (dt.Columns.Contains(compareName)) dt.Columns.Remove(compareName);
                dt.Columns.Add(compareName, typeof(double));
            }

            // Names are unique for an instance, unless the repository's collation is case sensitive - then it's the one that was used most
            var weekRows = weeks.Select(w => w.AsEnumerable()
                .GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.MaxBy(r => Convert.ToInt64(r["execution_count"])), StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (DataRow row in dt.Rows)
            {
                var key = KeyOf(row);
                if (source.IsOtherInstance && weekRows.Select(wr => wr.GetValueOrDefault(key)).FirstOrDefault(r => r != null) is { } match)
                {
                    baselineObjectIDs[Convert.ToInt64(row["ObjectID"])] = Convert.ToInt64(match["ObjectID"]);
                }
                foreach (var name in measures)
                {
                    var values = weekRows.Select(wr => wr.TryGetValue(key, out var wRow) && wRow.Table.Columns.Contains(name) && wRow[name] != DBNull.Value
                        ? Convert.ToDouble(wRow[name]) : (double?)null).Where(v => v.HasValue).Select(v => v!.Value).ToList();
                    row["compare_" + name] = values.Count == 0 ? DBNull.Value : ComparePeriods.Median(values);
                }
                AddDiff(row, "avg_duration_sec", "diff_avg_duration_pct");
                AddDiff(row, "avg_cpu_sec", "diff_avg_cpu_pct");
            }

            static void AddDiff(DataRow row, string measure, string diffName)
            {
                if (row["compare_" + measure] == DBNull.Value || row[measure] == DBNull.Value) return;
                var compare = Convert.ToDouble(row["compare_" + measure]);
                if (compare == 0) return;
                row[diffName] = (Convert.ToDouble(row[measure]) - compare) / compare;
            }
        }

        /// <param name="baselineInstanceID">Read another instance instead of the one in context, for the same database and object by name.  0: the context's</param>
        /// <param name="utcOffset">For the time of day and day of week filters.  Null: the app's</param>
        private DataTable GetObjectExecutionStatsSummary(DateTime fromUtc, DateTime toUtc, bool withCompare, int baselineInstanceID = 0, int? utcOffset = null)
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.ObjectExecutionStatsSummary_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Config.DefaultCommandTimeout };
            using var da = new SqlDataAdapter(cmd);
            cn.Open();

            if (baselineInstanceID > 0)
            {
                cmd.Parameters.AddWithValue("InstanceID", baselineInstanceID);
                if (DatabaseID > 0) cmd.Parameters.AddStringIfNotNullOrEmpty("DatabaseName", CurrentContext.DatabaseName);
            }
            else if (cmd.Parameters.AddIfGreaterThanZero("InstanceID", InstanceID) == null && cmd.Parameters.AddStringIfNotNullOrEmpty("InstanceGroupName", Instance) == null)
            {
                throw new Exception("Instance not provided to Object Execution Summary");
            }

            cmd.Parameters.AddStringIfNotNullOrEmpty("ObjectName", ObjectName);
            if (baselineInstanceID <= 0)
            {
                cmd.Parameters.AddIfGreaterThanZero("ObjectID", ObjectID);
                cmd.Parameters.AddIfGreaterThanZero("DatabaseID", DatabaseID);
            }

            if (withCompare)
            {
                cmd.Parameters.AddWithValue("CompareFrom", CompareFrom);
                cmd.Parameters.AddWithValue("CompareTo", CompareTo);
            }

            cmd.Parameters.AddStringIfNotNullOrEmpty("Types", Types);

            if (DateRange.HasDayOfWeekFilter && UseGlobalTime)
            {
                cmd.Parameters.AddWithValue("DaysOfWeek", DateRange.DayOfWeek.AsDataTable());
            }
            if (DateRange.HasTimeOfDayFilter && UseGlobalTime)
            {
                cmd.Parameters.AddWithValue("Hours", DateRange.TimeOfDay.AsDataTable());
            }

            cmd.Parameters.AddWithValue("FromDate", fromUtc);
            cmd.Parameters.AddWithValue("ToDate", toUtc);
            cmd.Parameters.AddWithValue("UTCOffset", utcOffset ?? DateHelper.UtcOffset);
            if (baselineInstanceID <= 0) cmd.Parameters.AddWithValue("InstanceIDs", CurrentContext.InstanceIDs.AsDataTable());
            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        private void TsRefresh_Click(object sender, EventArgs e)
        {
            RefreshData();
        }

        private void TsCopy_Click(object sender, EventArgs e)
        {
            dgv.CopyGrid();
        }

        private void TsSetOffset_Click(object sender, EventArgs e)
        {
            CheckCompareOffset((ToolStripMenuItem)sender);
            _compareFrom = DateTime.MinValue;
            _compareTo = DateTime.MinValue;
            RefreshData();
        }

        private void CheckCompareOffset(ToolStripItem ts)
        {
            foreach (var itm in CompareMenuPeriods)
            {
                itm.Checked = itm == ts;
            }
            tsCompare.Text = "Baseline: " + ts.Text;
            UpdateCompareButtonFont();
        }

        /// <summary>
        /// The Compare To button is bold while the grid has compare columns, so it's clear a comparison is in the grid.
        /// The average line isn't a comparison in the grid, so it doesn't make the button bold.
        /// </summary>
        private void UpdateCompareButtonFont()
        {
            tsCompare.Font = new Font(tsCompare.Font, ShowCompareColumns ? FontStyle.Bold : FontStyle.Regular);
        }

        private void ObjectExecutionSummary_Load(object sender, EventArgs e)
        {
            if (UseGlobalTime || hostDateRange != null) return;
            if (DateRange.SelectedTimeSpan.HasValue)
            {
                tsDateRange.SetTimeSpan(DateRange.SelectedTimeSpan.Value);
            }
            else
            {
                tsDateRange.SetDateRangeUtc(DateRange.FromUTC, DateRange.ToUTC);
            }
        }

        /// <summary>The average line changes how the comparison is drawn on the chart, so the chart is drawn again.  The grid doesn't change.
        /// Only an open chart is drawn: with no object selected the chart has no instance or object to load, and the next time it opens it takes the setting.</summary>
        private void TsCompareAverage_Click(object sender, EventArgs e)
        {
            if (splitContainer1.Panel1Collapsed == false)
            {
                RefreshChart();
            }
        }

        private void TsCustomCompare_Click(object sender, EventArgs e)
        {
            var frm = new CustomTimePicker
            {
                FromDate = CompareFrom > DateTime.MinValue && CompareFrom < DateTime.MaxValue ? CompareFrom.ToAppTimeZone() : FromUTC.ToAppTimeZone(),
                ToDate = CompareTo > DateTime.MinValue && CompareTo < DateTime.MaxValue ? CompareTo.ToAppTimeZone() : ToUTC.ToAppTimeZone()
            };
            frm.ShowDialog();
            if (frm.DialogResult != DialogResult.OK) return;
            _compareFrom = frm.FromDate.AppTimeZoneToUtc();
            _compareTo = frm.ToDate.AppTimeZoneToUtc();
            CheckCompareOffset(tsCustomCompare);
            RefreshData();
        }

        private void TsType_Click(object sender, EventArgs e)
        {
            int checkCount = 0;
            foreach (ToolStripMenuItem itm in tsType.DropDownItems)
            {
                itm.Font = new Font(itm.Font, itm.Checked ? FontStyle.Bold : FontStyle.Regular);
                if (itm.Checked)
                {
                    checkCount++;
                }
            }
            tsType.Font = new Font(tsType.Font, checkCount > 0 ? FontStyle.Bold : FontStyle.Regular);
            RefreshData();
        }

        private void Dgv_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            if (dgv.Columns.Contains("Diff Avg Duration (%)"))
            {
                for (var idx = e.RowIndex; idx < e.RowIndex + e.RowCount; idx += 1)
                {
                    var r = dgv.Rows[idx];
                    var row = (DataRowView)r.DataBoundItem;
                    var diffAvgDurationPct = row["diff_avg_duration_pct"] == DBNull.Value ? 0d : Convert.ToDouble(row["diff_avg_duration_pct"]);
                    var diffAvgCPUPct = row["diff_avg_cpu_pct"] == DBNull.Value ? 0d : Convert.ToDouble(row["diff_avg_cpu_pct"]);
                    r.Cells["Diff Avg Duration (%)"].SetColor(DiffColorFromDouble(diffAvgDurationPct));
                    r.Cells["Diff Avg CPU (%)"].SetColor(DiffColorFromDouble(diffAvgCPUPct));
                }
            }
        }

        private static Color DiffColorFromDouble(double value)
        {
            return value switch
            {
                > 0.5 => DashColors.Red,
                > 0.3 => DashColors.RedLight,
                < -0.5 => DashColors.Success,
                < -0.3 => DashColors.GreenLight,
                _ => DashColors.BlueLight
            };
        }

        private void RefreshChart()
        {
            // The comparison is drawn over the chart rather than in a chart of its own.  The baseline is the median of the previous weeks
            objectExecutionLineChart1.CompareFrom = HasCompare ? CompareFrom : DateTime.MinValue;
            objectExecutionLineChart1.CompareTo = HasCompare ? CompareTo : DateTime.MinValue;
            objectExecutionLineChart1.BaselineWeeks = CompareBaseline ? ComparePeriods.BaselineWeeks : 0;
            objectExecutionLineChart1.BaselineSource = BaselineSource;
            objectExecutionLineChart1.BaselineObjectID = baselineObjectIDs.GetValueOrDefault(objectExecutionLineChart1.ObjectID);
            objectExecutionLineChart1.CompareAverage = tsCompareAverage.Checked;
            objectExecutionLineChart1.FromDate = FromUTC;
            objectExecutionLineChart1.ToDate = ToUTC;
            objectExecutionLineChart1.RefreshData();
        }

        private void RefreshChart(long objectID, string title)
        {
            splitContainer1.Panel1Collapsed = false;

            objectExecutionLineChart1.InstanceID = InstanceID;
            objectExecutionLineChart1.Instance = Instance;
            objectExecutionLineChart1.ObjectID = objectID;
            objectExecutionLineChart1.Title = title;
            RefreshChart();
        }

        private void Dgv_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var row = (DataRowView)dgv.Rows[e.RowIndex].DataBoundItem;
            if (dgv.Columns[e.ColumnIndex].Name == "Name")
            {
                RefreshChart((long)row["ObjectID"], (string)row["ObjectName"]);
            }
            else if (dgv.Columns[e.ColumnIndex].Name == "Query Stats")
            {
                // Inside the object detail window this just brings its Query Stats tab to the front
                DetailForm.OpenObject((int)row["InstanceID"], (long)row["ObjectID"], tab: DetailControlBase.QueryStatsTab);
            }
            else if (dgv.Columns[e.ColumnIndex].Name == "Query Store")
            {
                var qs = new QueryStoreViewer();
                var context = CurrentContext.DeepCopy();
                context.ObjectName = (string)row["ObjectName"];
                context.ObjectID = (long)row["ObjectID"];
                context.DatabaseName = (string)row["DB"];
                context.Type = SQLTreeItem.TreeType.StoredProcedure;
                qs.Context = context;
                qs.ShowSingleInstance();
            }
        }

        private void TsExcel_Click(object sender, EventArgs e)
        {
            dgv.ExportToExcel();
        }

        private void TxtSearch_TextChanged(object sender, EventArgs e)
        {
            tmrSearch.Enabled = true;
            tmrSearch.Stop();
            tmrSearch.Start();
        }

        private void TmrSearch_Tick(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtSearch.Text.Trim()))
            {
                dgv.ClearFilter();
                lblSearch.Font = new Font(lblSearch.Font, FontStyle.Regular);
            }
            else
            {
                lblSearch.Font = new Font(lblSearch.Font, FontStyle.Bold);
                try
                {
                    dgv.SetFilter($"([SchemaName] LIKE '%{0}%' OR [ObjectName] LIKE '%{txtSearch.Text.SqlSingleQuote()}%'\n)");
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex, "Filter error", "Warning", TaskDialogIcon.Warning);
                    dgv.ClearFilter();
                }
            }
            tmrSearch.Enabled = false;
        }

        private void TsCols_Click(object sender, EventArgs e)
        {
            if (dgv.PromptColumnSelection() != DialogResult.OK) return;
            dgv.AutoResizeColumns();
            dgv.AutoResizeRows();
        }

        private void DateRangeChanged(object sender, EventArgs e)
        {
            RefreshData();
        }
    }
}