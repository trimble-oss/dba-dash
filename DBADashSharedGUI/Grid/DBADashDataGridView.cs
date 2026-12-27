using DBADashSharedGUI;
using DBADash;
using DBADashGUI.SchemaCompare;
using DBADashGUI.Theme;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using Font = System.Drawing.Font;
using Resources = DBADashSharedGUI.Properties.Resources;

namespace DBADashGUI.CustomReports
{
    public partial class DBADashDataGridView : DataGridView
    {
        public ContextMenuStrip CellContextMenu;
        public ContextMenuStrip ColumnContextMenu;
        public ContextMenuStrip TableContextMenu;
        public EventHandler<DataGridViewCellEventArgs> CellContextMenuOpening;
        public EventHandler<DataGridViewCellEventArgs> ColumnContextMenuOpening;
        public EventHandler GridFilterChanged;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int ResultSetID { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ResultSetName { get; set; }

        /// <summary>
        /// Optional hook to pre-configure a column's Group By aggregations when the Group By dialog is opened
        /// (e.g. auto-select Sum/Avg/Min/Max for known metric columns).  Invoked once per candidate column.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Action<GroupByColumnConfig> GroupByColumnInitializer { get; set; }

        /// <summary>When true, the Group By dialog opens with "Count % of Total" pre-checked.</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool GroupByDefaultCountPercent { get; set; }

        private ToolStripMenuItem GetCopyGridMenuItem() =>
            new("Grid", Resources.Table_16x, (_, _) => CopyGrid());

        private ToolStripMenuItem GetCopyColumnMenuItem() =>
            new("Column", Resources.SelectColumns, (_, _) => CopyColumn());

        private ToolStripMenuItem GetCopySelectedMenuItem() =>
            new("Selected", Resources.SelectRows, (_, _) => CopySelected());

        private ToolStripMenuItem GetExportToExcelMenuItem() => new("Export Excel", Resources.excel16x16,
            (_, _) => ExportToExcel());

        private ToolStripMenuItem GetExportToFileMenuItem()
        {
            var menuItem = new ToolStripMenuItem("Export File", Resources.Save_16x)
            { ToolTipText = "Save the grid data to a JSON or XML file that can be re-opened" };
            menuItem.DropDownItems.AddRange(new ToolStripItem[]
            {
                // Re-loadable data formats (round-trip back into a grid via the XE file viewer).
                new ToolStripMenuItem("As JSON", Resources.JsonFile, (_, _) => ExportToFile(GridSerializer.JsonExtension)),
                new ToolStripMenuItem("As Compressed JSON", Resources.zippedFile, (_, _) => ExportToFile(GridSerializer.CompressedJsonExtension)),
                new ToolStripMenuItem("As XML", Resources.XmlFile, (_, _) => ExportToFile(GridSerializer.XmlExtension)),
                new ToolStripMenuItem("As Compressed XML", Resources.zippedFile, (_, _) => ExportToFile(GridSerializer.CompressedXmlExtension)),
                new ToolStripSeparator(),
                // Presentational formats (export only - the same content the Copy / Script actions produce).
                new ToolStripMenuItem("As SQL (INSERT)", Resources.SQLScript_16x,
                    (_, _) => ExportTextToFile(() => ScriptTable(false, true, "#DBADashGrid"), ".sql", "SQL script")),
                new ToolStripMenuItem("As Markdown", Resources.MarkdownFile,
                    (_, _) => ExportTextToFile(() => ConvertToMarkdown(true), ".md", "Markdown")),
                new ToolStripMenuItem("As HTML", Resources.WebURL_16x,
                    (_, _) => ExportTextToFile(ConvertToHtml, ".html", "HTML"))
            });
            return menuItem;
        }

        private ToolStripMenuItem GetCopyAsMarkdownMenuItem()
        {
            var menuItem = new ToolStripMenuItem("As Markdown", Resources.MarkdownFile);
            menuItem.DropDownItems.AddRange(new ToolStripItem[] {
                new ToolStripMenuItem("Standard", Resources.TextLeft, (_, _) => CopyAsMarkdown()),
                new ToolStripMenuItem("Prettified", Resources.PrettyCode, (_, _) => CopyAsMarkdown(true))
            });
            return menuItem;
        }

        private ToolStripMenuItem GetSaveTableMenuItem()
        {
            var tsSave = new ToolStripMenuItem("Save Table", Resources.SaveTable_16x) { ToolTipText = "Save to table in SQL Server database" };
            tsSave.DropDownItems.AddRange(new[]{
                new ToolStripMenuItem("From Data Table", Resources.DataTable_16x,
                    (_, _) => SaveTable(false)) {ToolTipText = "Save underlying DataTable to table in SQL Server database"},
                new ToolStripMenuItem("From Grid", Resources.Table_16x,
                (_, _) => SaveTable(true)){ ToolTipText = "Save grid to table in SQL Server database" },
                new ToolStripMenuItem("Script Data Table", Resources.SQLScript_16x,
                    (_, _) => ScriptTable(false)) {ToolTipText = "Script underlying DataTable AS INSERT"},
                new ToolStripMenuItem("Script Grid", Resources.TableScript_16x,
                    (_, _) => ScriptTable(true)){ ToolTipText = "Script grid as INSERT" }
            });
            return tsSave;
        }

        private ToolStripMenuItem GetClearFilterMenuItem() => new("Clear Filters", Resources.Eraser_16x,
            (_, _) => ClearFilter());

        private ToolStripMenuItem GetColumnsMenuItem() => new("Columns", Resources.Column_16x,
            (_, _) => this.PromptColumnSelection());

        private ToolStripMenuItem GetEditFilterMenuItem() => new("Edit Filter", Resources.EditFilter_16x,
            (_, _) => PromptFilter());

        private ToolStripMenuItem GetAutoResizeColumns()
        {
            var tsAutoResize = new ToolStripMenuItem("Auto Resize Columns", Resources.AutosizeStretch_16x);
            tsAutoResize.DropDownItems.AddRange(new[] {
                    new ToolStripMenuItem("[Smart] All", null,
                        (_, _) => this.AutoResizeColumnsWithMaxColumnWidth(DataGridViewAutoSizeColumnsMode.AllCells)),
                    new ToolStripMenuItem("[Smart] All Except Header",null,
                        (_, _) => this.AutoResizeColumnsWithMaxColumnWidth(DataGridViewAutoSizeColumnsMode.AllCellsExceptHeader)),
                    new ToolStripMenuItem("[Smart] Displayed", null,
                        (_, _) => this.AutoResizeColumnsWithMaxColumnWidth(DataGridViewAutoSizeColumnsMode.DisplayedCells)),
                    new ToolStripMenuItem("[Smart] Displayed Except Header", null,
                        (_, _) => this.AutoResizeColumnsWithMaxColumnWidth(DataGridViewAutoSizeColumnsMode.DisplayedCellsExceptHeader)),
                    new ToolStripMenuItem("All", null,
                        (_, _) => this.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.AllCells)),
                    new ToolStripMenuItem("All Except Header", null,
                        (_, _) => this.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.AllCellsExceptHeader)),
                    new ToolStripMenuItem("Displayed", null,
                        (_, _) => this.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells)),
                    new ToolStripMenuItem("Displayed Except Header", null,
                        (_, _) => this.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCellsExceptHeader)),
            });
            return tsAutoResize;
        }

        /// <summary>How the row header - the margin down the left of the rows - is shown.</summary>
        public enum RowHeaderModes
        {
            /// <summary>No row header: the most room for the data.</summary>
            Hidden,

            /// <summary>The row header, blank but for the current row marker - somewhere to click to select a row.</summary>
            Visible,

            /// <summary>The row header with each row's number in it, counted down the rows as they're shown.</summary>
            Numbered
        }

        private bool _rowNumbers;

        /// <summary>
        /// Hidden, visible or numbered row headers - see <see cref="RowHeaderModes"/>.  Offered on the context menus, so
        /// it's the reader's choice; a grid starts with whatever RowHeadersVisible it was given.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public RowHeaderModes RowHeaderMode
        {
            get => !RowHeadersVisible ? RowHeaderModes.Hidden : _rowNumbers ? RowHeaderModes.Numbered : RowHeaderModes.Visible;
            set
            {
                _rowNumbers = value == RowHeaderModes.Numbered;
                RowHeadersVisible = value != RowHeaderModes.Hidden;
                SizeRowHeadersForNumbers();
                Invalidate();
            }
        }

        private ToolStripMenuItem GetRowHeadersMenuItem()
        {
            var menuItem = new ToolStripMenuItem("Row Headers", Resources.RowHeaders_16x);
            var options = new[]
            {
                (Mode: RowHeaderModes.Hidden, Text: "Hide"),
                (Mode: RowHeaderModes.Visible, Text: "Show"),
                (Mode: RowHeaderModes.Numbered, Text: "Show with Row Numbers")
            }.Select(o => new ToolStripMenuItem(o.Text, null, (_, _) => RowHeaderMode = o.Mode) { Tag = o.Mode }).ToArray();

            menuItem.DropDownItems.AddRange(options);
            menuItem.DropDownOpening += (_, _) =>
            {
                foreach (var option in options) option.Checked = (RowHeaderModes)option.Tag == RowHeaderMode;
            };
            return menuItem;
        }

        /// <summary>
        /// Widens the row header to fit the largest row number, and no wider - it's the room the numbers exist to use
        /// well.  Left alone when the numbers are off, so a grid's own width is kept.
        /// </summary>
        private void SizeRowHeadersForNumbers()
        {
            if (!_rowNumbers || !RowHeadersVisible) return;

            var widest = TextRenderer.MeasureText(new string('9', Math.Max(1, Rows.Count.ToString().Length)),
                RowHeadersDefaultCellStyle.Font ?? Font).Width;
            // Room for the current row marker the grid draws on the left, and a little padding.
            var width = Math.Max(widest + 24, 30);

            if (RowHeadersWidthSizeMode is not (DataGridViewRowHeadersWidthSizeMode.EnableResizing or
                DataGridViewRowHeadersWidthSizeMode.DisableResizing))
            {
                RowHeadersWidthSizeMode = DataGridViewRowHeadersWidthSizeMode.EnableResizing;
            }
            RowHeadersWidth = width;
        }

        private void DrawRowNumber(object sender, DataGridViewRowPostPaintEventArgs e)
        {
            if (!_rowNumbers || !RowHeadersVisible) return;

            var bounds = new Rectangle(e.RowBounds.Left, e.RowBounds.Top, RowHeadersWidth - 4, e.RowBounds.Height);
            TextRenderer.DrawText(e.Graphics, (e.RowIndex + 1).ToString("N0"),
                RowHeadersDefaultCellStyle.Font ?? Font, bounds,
                RowHeadersDefaultCellStyle.ForeColor.IsEmpty ? ForeColor : RowHeadersDefaultCellStyle.ForeColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }

        private ToolStripMenuItem GetFreezeColumnMenuItem() => new("Freeze Column", Resources.FreezeColumn_16x, (_, _) => FreezeColumn());

        private void FreezeColumn()
        {
            var applyFreeze = !Columns[ClickedColumnIndex].Frozen;

            var colIndex = applyFreeze ? ClickedColumnIndex : Columns.GetFirstColumn(DataGridViewElementStates.Visible)!.Index;

            // If column is being frozen then freeze it and highlight all frozen columns (incl all to the left)
            // If column is being unfrozen, then remove highlighting and unfreeze the first visible column (effectively removing frozen status from all columns)
            Columns[colIndex].Frozen = applyFreeze;

            foreach (DataGridViewColumn column in Columns)
            {
                column.HeaderCell.Style.BackColor = column.Frozen ? DashColors.BluePale : Color.Empty;
                column.HeaderCell.Style.ForeColor = column.Frozen ? DashColors.TrimbleBlueDark : Color.Empty;
            }
        }

        private readonly ToolStripMenuItem CellRowColCountToolStripMenuItem = new ToolStripMenuItem();
        private readonly ToolStripMenuItem RowColumnCountToolStripMenuItem = new ToolStripMenuItem();
        private readonly ToolStripMenuItem CellColumnStatsToolStripMenuItem = new ToolStripMenuItem() { Visible = false };
        private readonly ToolStripMenuItem SelectedCellsStatsToolStripMenuItem = new ToolStripMenuItem() { Visible = false };
        private readonly ToolStripMenuItem ColumnStatsToolStripMenuItem = new ToolStripMenuItem() { Visible = false };

        public int ClickedColumnIndex { get; private set; } = -1;
        public int ClickedRowIndex { get; private set; } = -1;

        private bool _disposed = false;

        // True when the grid has been filtered to a single Group By group via <see cref="FilterToGroup"/>
        // (row-visibility based, so it works whether or not the grid is bound to a DataView).
        private bool _groupDrillFilterActive;

        public DBADashDataGridView()
        {
            CellFormatting += DBADashDataGridView_CellFormatting;
            MouseUp += Dgv_MouseUp;
            DataSourceChanged += Dgv_DataSourceChanged;
            ColumnAdded += Dgv_ColumnsAdded;
            RowPostPaint += DrawRowNumber;
            // The widest number changes as rows come and go - a filter, or a new data source.
            DataBindingComplete += (_, _) => SizeRowHeadersForNumbers();
            EnableDoubleBuffering();
            AddCellContextMenuItems();
            AddColumnContextMenuItems();
            WireDataBars();
            DateTimeFormatChanged += DateFormat_Changed;
            this.ApplyTheme();
            this.AllowUserToOrderColumns = true;
            this.DataError += DBADashDataGridView_DataError;
        }

        private void DBADashDataGridView_DataError(object sender, DataGridViewDataErrorEventArgs e)
        {
            // Not every error belongs to a cell (e.g. a column header), and there is no cell to flag then.
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            this.Rows[e.RowIndex].Cells[e.ColumnIndex].ErrorText =
                $"Grid Data Error on `{e.Context.ToString()}`: {e.Exception}";
        }

        private const int WM_MOUSEHWHEEL = 0x020E;
        private const int WheelDelta = 120;
        private const int HorizontalScrollPixelsPerNotch = 40;

        // DataGridView doesn't natively handle the horizontal wheel/tilt-wheel message (WM_MOUSEHWHEEL),
        // so horizontal scrolling via a mouse's tilt wheel or a trackpad's horizontal swipe does nothing without this.
        // Only mark the message as handled when a scroll was actually applied so it still bubbles to the
        // parent chain (standard WM_MOUSEHWHEEL behavior) when this grid has nothing to scroll.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEHWHEEL)
            {
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (ScrollHorizontal(delta))
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        // HorizontalScrollingOffset already clamps to the valid range internally, so there's no need
        // to pre-compute the usable viewport width here.
        private bool ScrollHorizontal(short delta)
        {
            var previousOffset = HorizontalScrollingOffset;
            var pixels = delta * HorizontalScrollPixelsPerNotch / WheelDelta;
            HorizontalScrollingOffset = Math.Max(0, previousOffset + pixels);
            return HorizontalScrollingOffset != previousOffset;
        }

        private static void Dgv_ColumnsAdded(object sender, DataGridViewColumnEventArgs e)
        {
            e.Column.ApplyTheme();
        }

        private void Dgv_DataSourceChanged(object sender, EventArgs e)
        {
            FormatFilteredColumns();
        }

        private void AddColumnContextMenuItems()
        {
            ColumnContextMenu = new();
            var hideColumn = new ToolStripMenuItem("Hide Column", Resources.DeleteColumn_16x, (_, _) => Columns[ClickedColumnIndex].Visible = false);
            var clearFilter = GetClearFilterMenuItem();
            var editFilter = GetEditFilterMenuItem();
            var saveTable = GetSaveTableMenuItem();
            var freezeColumn = GetFreezeColumnMenuItem();
            var copy = new ToolStripMenuItem("Copy", Resources.ASX_Copy_blue_16x);
            copy.DropDownItems.AddRange(new ToolStripItem[]
            {
                GetCopyGridMenuItem(),
                GetCopyColumnMenuItem(),
                GetCopySelectedMenuItem(),
                GetCopyAsMarkdownMenuItem(),
                GetCopyAsJsonMenuItem()
            });
            var colGroupByMenuItem = GetGroupByMenuItem();
            ColumnContextMenu.Items.AddRange(
                new ToolStripItem[]
                {
                    copy,
                    GetExportToExcelMenuItem(),
                    GetExportToFileMenuItem(),
                    saveTable,
                    new ToolStripSeparator(),
                    GetColumnsMenuItem(),
                    GetAutoResizeColumns(),
                    GetRowHeadersMenuItem(),
                    GetDateTimeFormatMenuItem(),
                    hideColumn,
                    freezeColumn,
                    new ToolStripSeparator(),
                    colGroupByMenuItem,
                    GetDataBarMenuItem(),
                    new ToolStripSeparator(),
                    editFilter,
                    clearFilter,
                    new ToolStripSeparator(),
                    RowColumnCountToolStripMenuItem,
                    ColumnStatsToolStripMenuItem,
                    new ToolStripSeparator(),
                }
            );
            ColumnContextMenuOpening += (sender, e) =>
            {
                var isDataView = DataSource is DataView;
                clearFilter.Enabled = HasFilter || _groupDrillFilterActive || (!isDataView);
                editFilter.Visible = isDataView;
                saveTable.DropDownItems[0].Enabled = DataSource is DataTable or DataView;
                hideColumn.Visible = ClickedColumnIndex >= 0;
                RowColumnCountToolStripMenuItem.Text = GetRowColCount;
                var stats = GetColumnStats(ClickedColumnIndex);
                ColumnStatsToolStripMenuItem.Text = stats;
                ColumnStatsToolStripMenuItem.Visible = !string.IsNullOrEmpty(stats);
                freezeColumn.Text = ClickedColumnIndex >= 0 && Columns[ClickedColumnIndex].Frozen ? "Unfreeze Column" : "Freeze Column";
                freezeColumn.Visible = ClickedColumnIndex >= 0;
                freezeColumn.Checked = ClickedColumnIndex >= 0 && Columns[ClickedColumnIndex].Frozen;
                colGroupByMenuItem.Enabled = HasGroupByColumns;
            };
        }

        private void AddCellContextMenuItems()
        {
            CellContextMenu = new();
            var cellClearFilterMenuItem = GetClearFilterMenuItem();
            var filterByValue =
                new ToolStripMenuItem("Filter By Value", Resources.Filter_16x, FilterByValue_Click)
                { Tag = "=" };
            var excludeValue =
                new ToolStripMenuItem("Exclude Value", Resources.StopFilter_16x, FilterByValue_Click)
                { Tag = "<>" };
            var inFilter = new ToolStripMenuItem("IN", Resources.Filter_16x, (_, _) => InFilter());
            var notInFilter =
                new ToolStripMenuItem("NOT IN", Resources.StopFilter_16x, (_, _) => NotInFilter());
            var copyCell = new ToolStripMenuItem("Cell", Resources.SelectCell_16x, CopyCell);
            var copyRow = new ToolStripMenuItem("Row", Resources.SelectRows, CopyRow);
            var editFilter = GetEditFilterMenuItem();
            var filterSeparator = new ToolStripSeparator();

            var allFilters = new ToolStripMenuItem("All Filters", Resources.FilterDropdown_16x);
            var filterLike = new ToolStripMenuItem("Like", null, (_, _) => FilterLike());
            var filterNotLike = new ToolStripMenuItem("Not Like", null, (_, _) => FilterNotLike());
            var greaterThan = new ToolStripMenuItem(">", null, (_, _) => FilterByValueWithPrompt(">"));
            var lessThan = new ToolStripMenuItem("<", null, (_, _) => FilterByValueWithPrompt("<"));
            var greaterThanEqual = new ToolStripMenuItem(">=", null, (_, _) => FilterByValueWithPrompt(">="));
            var lessThanEqual = new ToolStripMenuItem("<=", null, (_, _) => FilterByValueWithPrompt("<="));
            var equal = new ToolStripMenuItem("=", null, (_, _) => FilterByValueWithPrompt("="));
            var notEqual = new ToolStripMenuItem("<>", null, (_, _) => FilterByValueWithPrompt("<>"));

            var transpose = GetTransposeMenuItem(includeContextRow: true);

            allFilters.DropDownItems.AddRange(new ToolStripItem[]
                { filterLike, filterNotLike, equal, notEqual, greaterThan, lessThan, greaterThanEqual, lessThanEqual });
            var saveTable = GetSaveTableMenuItem();

            var select = new ToolStripMenuItem("Select", Resources.Select);
            var selectRow = new ToolStripMenuItem("Row", Resources.SelectRows,
                (_, _) => this.Rows[ClickedRowIndex].Selected = true);
            var selectColumn = new ToolStripMenuItem("Column", Resources.SelectColumns,
                (_, _) =>
                {
                    foreach (var row in Rows.OfType<DataGridViewRow>())
                    {
                        row.Cells[ClickedColumnIndex].Selected = true;
                    }
                });
            var selectAll = new ToolStripMenuItem("All", Resources.SelectTable, (_, _) => SelectAll());
            select.DropDownItems.AddRange(new ToolStripItem[] { selectRow, selectColumn, selectAll });
            var copy = new ToolStripMenuItem("Copy", Resources.ASX_Copy_blue_16x);
            copy.DropDownItems.AddRange(new ToolStripItem[]
            {
                GetCopyGridMenuItem(),
                GetCopyColumnMenuItem(),
                copyCell,
                copyRow,
                GetCopySelectedMenuItem(),
                GetCopyAsMarkdownMenuItem(),
                GetCopyAsJsonMenuItem()
            });

            var cellGroupByMenuItem = GetGroupByMenuItem();
            CellContextMenu.Items.AddRange(
                new ToolStripItem[]
                {
                    copy,
                    GetExportToExcelMenuItem(),
                    GetExportToFileMenuItem(),
                    saveTable,
                    new ToolStripSeparator(),
                    transpose,
                    new ToolStripSeparator(),
                    select,
                    GetColumnsMenuItem(),
                    GetAutoResizeColumns(),
                    GetRowHeadersMenuItem(),
                    GetDateTimeFormatMenuItem(),
                    cellGroupByMenuItem,
                    GetDataBarMenuItem(),
                    new ToolStripSeparator(),
                    inFilter,
                    notInFilter,
                    filterByValue,
                    excludeValue,
                    allFilters,
                    editFilter,
                    cellClearFilterMenuItem,
                    filterSeparator,
                    CellRowColCountToolStripMenuItem,
                    CellColumnStatsToolStripMenuItem,
                    SelectedCellsStatsToolStripMenuItem,
                    new ToolStripSeparator(),
                }
            );

            CellContextMenuOpening += (sender, e) =>
            {
                var dgv = (DataGridView)sender;
                if (dgv == null) return;
                var columnType = dgv.Columns[ClickedColumnIndex].ValueType;
                var isDataView = DataSource is DataView;
                var columnFilterSupported = columnType != typeof(byte[]) &&
                                            columnType != typeof(object) &&
                                            (!(string.IsNullOrEmpty(dgv.Columns[ClickedColumnIndex].DataPropertyName) && isDataView));
                var inFilterSupported = AreMultipleCellsSelectedFromTheSameColumnOnlyAndMatchClickedColumnIndex() &&
                                        columnFilterSupported && isDataView;
                var likeFilterSupported = columnFilterSupported && columnType == typeof(string) && isDataView;
                allFilters.Visible = isDataView && columnFilterSupported;
                inFilter.Visible = inFilterSupported;
                notInFilter.Visible = inFilterSupported;
                filterLike.Visible = likeFilterSupported;
                filterNotLike.Visible = likeFilterSupported;
                cellClearFilterMenuItem.Enabled = HasFilter || _groupDrillFilterActive || (!isDataView);
                filterByValue.Visible = columnFilterSupported;
                excludeValue.Visible = columnFilterSupported;
                editFilter.Visible = isDataView;
                saveTable.DropDownItems[0].Enabled = DataSource is DataTable or DataView;
                CellRowColCountToolStripMenuItem.Text = GetRowColCount;
                var stats = GetColumnStats(ClickedColumnIndex);
                CellColumnStatsToolStripMenuItem.Text = stats;
                CellColumnStatsToolStripMenuItem.Visible = !string.IsNullOrEmpty(stats);
                var selectedStats = GetSelectedCellsStats();
                SelectedCellsStatsToolStripMenuItem.Text = selectedStats;
                SelectedCellsStatsToolStripMenuItem.Visible = !string.IsNullOrEmpty(selectedStats);
                cellGroupByMenuItem.Enabled = HasGroupByColumns;
            };
        }

        public List<DataGridViewRow> SelectedCellRows =>
            SelectedCells.Cast<DataGridViewCell>().Select(cell => cell.RowIndex).Distinct().Select(rowIndex => Rows[rowIndex]).ToList();

        // Right click row
        private void TransposeContextRow()
        {
            var rows = new DataGridViewRow[] { Rows[ClickedRowIndex] };
            ShowTransposedRows(rows);
        }

        private void TransposeSelected() => ShowTransposedRows(SelectedCellRows);

        private void TransposeGrid()
        {
            ShowTransposedRows(Rows.Cast<DataGridViewRow>().ToList());
        }

        /// <summary>
        /// Allow user to update the header text of the selected row in the transposed grid.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="args"></param>
        private static void TransposedGrid_CellContentClick(object sender, DataGridViewCellEventArgs args)
        {
            if (args.RowIndex < 0 || args.ColumnIndex != 0) return;
            if (MessageBox.Show("Update header text to selected row?", "Update Header", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            var newGrid = (DataGridView)sender;
            var existingHeaders = new HashSet<string>();
            for (var colIndex = 1; colIndex < newGrid.Columns.Count; colIndex++)
            {
                var cellValue = newGrid.Rows[args.RowIndex].Cells[colIndex].FormattedValue;
                var headerTextBase = cellValue?.ToString() ?? newGrid.Columns[colIndex].Name;
                if (string.IsNullOrEmpty(headerTextBase))
                {
                    headerTextBase = "{empty}";
                }
                var headerText = headerTextBase;
                var i = 1;
                // Ensure column header is unique
                while (existingHeaders.Contains(headerText))
                {
                    headerText = headerTextBase + $" [{i}]";
                    i++;
                }
                existingHeaders.Add(headerText);
                newGrid.Columns[colIndex].HeaderText = headerText;
            }
        }

        /// <summary>
        /// Convert rows to columns and columns to rows.  This is used for transposing the grid.
        /// </summary>
        /// <param name="grid"></param>
        /// <param name="rows"></param>
        /// <returns></returns>
        public static DBADashDataGridView TransposeRows(DataGridView grid, IReadOnlyCollection<DataGridViewRow> rows)
        {
            const int maxRows = 65535;
            if (rows.Count > maxRows)
            {
                throw new ArgumentException($"Maximum row count {maxRows} exceeded");
            }
            const string UpdateHeaderTextToolTipText = "Click to update header text";
            var newGrid = new DBADashDataGridView() { Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, ReadOnly = true, RowHeadersVisible = false };
            newGrid.Columns.Add(new DataGridViewLinkColumn() { HeaderText = "Column", ToolTipText = UpdateHeaderTextToolTipText, FillWeight = 1, SortMode = DataGridViewColumnSortMode.Automatic });

            newGrid.CellContentClick += TransposedGrid_CellContentClick;

            foreach (DataGridViewColumn col in grid.Columns)
            {
                newGrid.Rows.Add(col.HeaderText.Replace("\n", " "));
                if (!col.Visible)
                {
                    newGrid.Rows[^1].Visible = false;
                }
                newGrid.Rows[^1].Cells[0].ToolTipText = UpdateHeaderTextToolTipText;
            }

            var rowIndex = 0;
            foreach (var row in rows)
            {
                newGrid.Columns.Add(new DataGridViewTextBoxColumn() { HeaderText = $"{$"Row {rowIndex + 1}"}", Name = (rowIndex + 1).ToString(), FillWeight = 1, SortMode = DataGridViewColumnSortMode.Automatic });
                var newColIndex = rowIndex + 1;
                for (var colIndex = 0; colIndex < grid.Columns.Count; colIndex++)
                {
                    var newCell = newGrid[newColIndex, colIndex];
                    var oldCell = row.Cells[colIndex];
                    newCell.Value = row.Cells[colIndex].FormattedValue?.ToString();
                    newCell.Style = oldCell.Style;
                }
                rowIndex++;
            }

            return newGrid;
        }

        private void ShowTransposedRows(IReadOnlyCollection<DataGridViewRow> rows)
        {
            try
            {
                var newGrid = TransposeRows(this, rows);
                ShowGridInNewForm(newGrid, $"Transposed {ResultSetName}");
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        // =====================================================================
        //  Group By
        // =====================================================================

        /// <summary>
        /// Returns true when the grid has at least one visible column that can be grouped.
        /// All visible columns are usable regardless of whether they have a DataPropertyName set.
        /// </summary>
        private bool HasGroupByColumns =>
            Columns.Cast<DataGridViewColumn>().Any(c => c.Visible);

        private ToolStripMenuItem GetGroupByMenuItem() =>
            new("Group By", Resources.GroupBy_16x, (_, _) => ShowGroupBy());

        private void ShowGroupBy()
        {
            try
            {
                if (!HasGroupByColumns)
                {
                    MessageBox.Show("Group By is not available for this grid — no visible columns.",
                        "Group By", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                // Build the column config list; pre-select the right-clicked column as the initial group key.
                // All visible columns are included regardless of DataPropertyName — cells are accessed by index.
                var configs = Columns.Cast<DataGridViewColumn>()
                    .Where(c => c.Visible)
                    .Select(c => new GroupByColumnConfig
                    {
                        ColumnIndex = c.Index,
                        HeaderText = c.HeaderText.Replace("\n", " "),
                        IsGroupKey = c.Index == ClickedColumnIndex,
                        IsNumeric = c.ValueType != null && c.ValueType.IsNumericType(),
                        IsComparable = c.ValueType != null && typeof(IComparable).IsAssignableFrom(c.ValueType),
                        ValueType = c.ValueType
                    })
                    .ToList();

                if (GroupByColumnInitializer != null)
                {
                    foreach (var cfg in configs) GroupByColumnInitializer(cfg);
                }

                using var dlg = new GroupByDialog(configs) { DefaultCountPercentOfTotal = GroupByDefaultCountPercent };
                var title = string.IsNullOrEmpty(ResultSetName) ? "Group By" : $"Group By — {ResultSetName}";
                dlg.Text = title;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                var resultGrid = BuildGroupByResult(dlg.Columns, dlg.IncludeCount, dlg.IncludePercentOfTotal);
                ShowGridInNewForm(resultGrid, title) ;
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private DBADashDataGridView BuildGroupByResult(IReadOnlyList<GroupByColumnConfig> configs, bool includeCount, bool includePercentOfTotal)
        {
            var groupKeys = configs.Where(c => c.IsGroupKey).ToList();
            var aggregations = configs.Where(c => !c.IsGroupKey &&
                                                   (c.IncludeCountDistinct || c.IncludeSum || c.IncludeSumPercent || c.IncludeAvg ||
                                                    (c.IncludeMin && c.IsComparable) || (c.IncludeMax && c.IsComparable))).ToList();

            if (groupKeys.Count == 0)
                throw new InvalidOperationException("At least one Group By column must be selected.");

            // Collect visible, non-new rows from the current grid view
            var rows = Rows.Cast<DataGridViewRow>()
                .Where(r => !r.IsNewRow && r.Visible)
                .ToList();

            // Group by the key columns, using the formatted (display) cell values as group keys
            var keyComparer = StringComparer.Ordinal;
            var groups = rows
                .GroupBy(r => new DataGroupKey(
                    groupKeys.Select(k =>
                    {
                        var cell = r.Cells[k.ColumnIndex];
                        var value = cell.OwningColumn?.ValueType == typeof(string) ? cell.Value : cell.FormattedValue;
                        return value?.ToString() ?? string.Empty;
                    }).ToArray(),
                    keyComparer))
                .OrderBy(g => g.Key, DataGroupKey.Comparer)
                .ToList();

            long totalCount = groups.Sum(g => g.Count());

            // Build result DataTable
            var dt = new DataTable();
            foreach (var key in groupKeys)
                dt.Columns.Add(key.HeaderText, typeof(string));
            if (includeCount)
                dt.Columns.Add("Count", typeof(long));
            
            if (includePercentOfTotal)
                dt.Columns.Add("Count %", typeof(decimal));

            foreach (var agg in aggregations)
            {
                if (agg.IncludeCountDistinct) dt.Columns.Add($"{agg.HeaderText} | Count Distinct", typeof(long));
                if (agg.IncludeSum) dt.Columns.Add($"{agg.HeaderText} | Sum", typeof(decimal));
                if (agg.IncludeSumPercent) dt.Columns.Add($"{agg.HeaderText} | Sum %", typeof(decimal));
                if (agg.IncludeAvg) dt.Columns.Add($"{agg.HeaderText} | Avg", typeof(decimal));
                // Min/Max use the source column type so dates etc. sort/display correctly
                var minMaxType = agg.IsNumeric ? typeof(decimal) : (agg.ValueType ?? typeof(string));
                if (agg.IncludeMin) dt.Columns.Add($"{agg.HeaderText} | Min", minMaxType);
                if (agg.IncludeMax) dt.Columns.Add($"{agg.HeaderText} | Max", minMaxType);
            }

            // Pre-compute grand-total sums for columns that need a Sum % column
            var grandTotalSums = aggregations.Where(a => a.IncludeSumPercent)
                .ToDictionary(
                    agg => agg.ColumnIndex,
                    agg => rows
                        .Select(r => r.Cells[agg.ColumnIndex].Value)
                        .Where(v => v is not null and not DBNull)
                        .Select(v => TryConvertToDecimal(v, out var d) ? d : (decimal?)null)
                        .Where(v => v.HasValue)
                        .Select(v => v!.Value)
                        .DefaultIfEmpty(0m)
                        .Sum());

            // For each group-key column, map every FORMATTED key value to the DISTINCT underlying values that render to
            // it across the whole (filtered) row set, so the drill-through can build a RowFilter on the source grid.
            // The group key is the FORMATTED value, so one formatted value can span several underlying values (e.g. a
            // date-only display over full timestamps) - and, for a single-column drill, those underlying values can be
            // spread across several groups.  Mapping over ALL rows (not just the clicked group) means a single-column
            // drill matches every row sharing the formatted value; an IN list over the whole set reproduces it exactly.
            var keyColumnUnderlyingValues = groupKeys
                .Select(k => rows
                    .GroupBy(r =>
                    {
                        var cell = r.Cells[k.ColumnIndex];
                        var value = cell.OwningColumn?.ValueType == typeof(string) ? cell.Value : cell.FormattedValue;
                        return value?.ToString() ?? string.Empty;
                    }, keyComparer)
                    .ToDictionary(g => g.Key, g => g.Select(r => r.Cells[k.ColumnIndex].Value).Distinct().ToArray(), keyComparer))
                .ToArray();

            foreach (var group in groups)
            {
                var row = dt.NewRow();
                var colOffset = 0;

                // Group key values
                for (int i = 0; i < groupKeys.Count; i++)
                    row[colOffset + i] = group.Key.Values[i];
                colOffset += groupKeys.Count;

                long groupCount = group.Count();

                // Count
                if (includeCount)
                {
                    row[colOffset++] = groupCount;
                }
                if (includePercentOfTotal)
                {
                    row[colOffset++] = totalCount > 0
                        ? Math.Round((decimal)groupCount / totalCount * 100m, 2)
                        : (object)DBNull.Value;
                }

                // Aggregations
                foreach (var agg in aggregations)
                {
                    var cellIndex = agg.ColumnIndex;

                    if (agg.IncludeCountDistinct)
                    {
                        var distinctCount = group
                            .Select(r =>
                            {
                                var cell = r.Cells[cellIndex];
                                var value = cell.OwningColumn?.ValueType == typeof(string) ? cell.Value : cell.FormattedValue;
                                return value?.ToString() ?? string.Empty;
                            })
                            .Distinct(StringComparer.Ordinal)
                            .LongCount();
                        row[colOffset++] = distinctCount;
                    }

                    if (agg.IncludeSum || agg.IncludeSumPercent || agg.IncludeAvg)
                    {
                        var numericValues = group
                            .Select(r => r.Cells[cellIndex].Value)
                            .Where(v => v is not null and not DBNull)
                            .Select(v => TryConvertToDecimal(v, out var d) ? d : (decimal?)null)
                            .Where(v => v.HasValue)
                            .Select(v => v!.Value)
                            .ToList();

                        decimal? sum = numericValues.Count > 0 ? numericValues.Sum() : null;
                        decimal? avg = numericValues.Count > 0 ? numericValues.Average() : null;

                        if (agg.IncludeSum) row[colOffset++] = (object)sum ?? DBNull.Value;
                        if (agg.IncludeSumPercent)
                        {
                            var grandTotal = grandTotalSums[agg.ColumnIndex];
                            row[colOffset++] = sum.HasValue && grandTotal != 0
                                ? (object)Math.Round(sum.Value / grandTotal * 100m, 2)
                                : DBNull.Value;
                        }
                        if (agg.IncludeAvg) row[colOffset++] = (object)avg ?? DBNull.Value;
                    }

                    if (agg.IncludeMin || agg.IncludeMax)
                    {
                        if (agg.IsNumeric)
                        {
                            // Numeric path — use decimal for precision
                            var numericValues = group
                                .Select(r => r.Cells[cellIndex].Value)
                                .Where(v => v is not null and not DBNull)
                                .Select(v => TryConvertToDecimal(v, out var d) ? d : (decimal?)null)
                                .Where(v => v.HasValue)
                                .Select(v => v!.Value)
                                .ToList();

                            if (agg.IncludeMin) row[colOffset++] = numericValues.Count > 0 ? (object)numericValues.Min() : DBNull.Value;
                            if (agg.IncludeMax) row[colOffset++] = numericValues.Count > 0 ? (object)numericValues.Max() : DBNull.Value;
                        }
                        else
                        {
                            // Comparable path — use IComparable so dates, strings etc. work natively
                            var comparableValues = group
                                .Select(r => r.Cells[cellIndex].Value)
                                .Where(v => v is not null and not DBNull && v is IComparable)
                                .Cast<IComparable>()
                                .ToList();

                            if (agg.IncludeMin) row[colOffset++] = comparableValues.Count > 0 ? (object)comparableValues.Min() : DBNull.Value;
                            if (agg.IncludeMax) row[colOffset++] = comparableValues.Count > 0 ? (object)comparableValues.Max() : DBNull.Value;
                        }
                    }
                }

                dt.Rows.Add(row);
            }

            var resultGrid = new DBADashDataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                AutoGenerateColumns = false,
                ResultSetName = ResultSetName
            };

            // The Count column (when present) sits immediately after the group-key columns.
            var countColumnIndex = includeCount ? groupKeys.Count : -1;

            // Build the columns manually so the Group By key columns - and the Count column - can be rendered as
            // clickable links that drill back to the source grid.  A group-key link filters the source by that one
            // column's value; the Count link filters to the whole group (all group-key columns combined).  The
            // remaining (aggregate) columns are plain text columns.
            for (var i = 0; i < dt.Columns.Count; i++)
            {
                var dtCol = dt.Columns[i];
                var isKeyColumn = i < groupKeys.Count;
                var isCountColumn = i == countColumnIndex;
                DataGridViewColumn gridCol = isKeyColumn || isCountColumn
                    ? new DataGridViewLinkColumn
                    {
                        TrackVisitedState = false,
                        ToolTipText = isCountColumn
                            ? "Click to filter the source grid to the rows in this group"
                            : "Click to filter the source grid by this value"
                    }
                    : new DataGridViewTextBoxColumn();
                gridCol.Name = dtCol.ColumnName;
                gridCol.HeaderText = dtCol.ColumnName;
                gridCol.DataPropertyName = dtCol.ColumnName;
                gridCol.ValueType = dtCol.DataType;
                gridCol.SortMode = DataGridViewColumnSortMode.Automatic;
                resultGrid.Columns.Add(gridCol);
            }
            resultGrid.DataSource = dt.DefaultView;

            // Wire the drill-through.  The source grid is captured directly - the result grid is never
            // re-parented/copied.  A group-key link filters the source by that one column; the Count link filters
            // to the whole group.  The underlying key values (captured above) let this be expressed as a RowFilter.
            var sourceGrid = this;
            var keyColumnIndexes = groupKeys.Select(k => k.ColumnIndex).ToArray();
            var keyColumnNames = groupKeys.Select(k => Columns[k.ColumnIndex].DataPropertyName).ToArray();
            // Preserve whatever filter was active when the group was produced - the group counts were computed over
            // exactly that filtered set, so the drill ANDs onto it rather than replacing it.
            var baseFilter = RowFilter;
            // baseVisibleRows is only consulted by the row-visibility fallback in FilterToGroup.  Capturing it when the
            // RowFilter path will be taken would needlessly pin every source row in this closure for the result grid's
            // lifetime, so only capture it when the fallback can actually run.
            var canUseRowFilter = DataSource is DataView && keyColumnNames.All(n => !string.IsNullOrEmpty(n));
            var baseVisibleRows = canUseRowFilter ? null : rows.ToHashSet();
            resultGrid.CellContentClick += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || sourceGrid.IsDisposed) return;
                var gridRow = resultGrid.Rows[e.RowIndex];

                GroupFilterKey Key(int j)
                {
                    var formatted = gridRow.Cells[j].Value?.ToString() ?? string.Empty;
                    var underlying = keyColumnUnderlyingValues[j].TryGetValue(formatted, out var u) ? u : Array.Empty<object>();
                    return new(keyColumnIndexes[j], keyColumnNames[j], underlying, formatted);
                }

                List<GroupFilterKey> keys;
                if (e.ColumnIndex < keyColumnIndexes.Length)
                {
                    keys = new List<GroupFilterKey> { Key(e.ColumnIndex) }; // single clicked column
                }
                else if (e.ColumnIndex == countColumnIndex)
                {
                    keys = Enumerable.Range(0, keyColumnIndexes.Length).Select(Key).ToList(); // whole group
                }
                else
                {
                    return;
                }
                sourceGrid.FilterToGroup(keys, baseFilter, baseVisibleRows);
                sourceGrid.FindForm()?.Activate();
            };

            resultGrid.DataBindingComplete += (_, _) =>
             {
                 // --- Format Aggregate Columns dynamically after binding the DataSource ---
                 foreach (DataGridViewColumn col in resultGrid.Columns)
                 {
                     // Whole numbers / counts (e.g., 1,234,567)
                     if (col.Name == "Count" || col.Name.EndsWith("| Count Distinct"))
                     {
                         col.DefaultCellStyle.Format = "N0";
                         col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                     }
                     // Percentage columns (e.g., 98.45)
                     else if (col.Name == "Count %" || col.Name.EndsWith("| Sum %"))
                     {
                         col.DefaultCellStyle.Format = "N2";
                         col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                     }
                     // Decimals/Financial aggregates (e.g., 1,234.50) — only for decimal-typed columns
                     else if ((col.Name.EndsWith("| Sum") || col.Name.EndsWith("| Avg") ||
                               col.Name.EndsWith("| Min") || col.Name.EndsWith("| Max"))
                              && col.ValueType == typeof(decimal))
                     {
                         col.DefaultCellStyle.Format = "#,##0.######";
                         col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                     }
                 }
                 resultGrid.AutoResizeColumnsWithMaxColumnWidth();
                 resultGrid.AutoResizeColumnHeadersHeight();
             };

            return resultGrid;
        }

        /// <summary>
        /// Composite group key that supports value-by-value string comparison for ordered grouping.
        /// </summary>
        private sealed class DataGroupKey : IEquatable<DataGroupKey>
        {
            public readonly string[] Values;
            private readonly int _hash;
            private static readonly DataGroupKeyComparer _comparer = new();

            public static IComparer<DataGroupKey> Comparer => _comparer;

            public DataGroupKey(string[] values, StringComparer elementComparer)
            {
                Values = values;
                var hc = new HashCode();
                foreach (var v in values)
                    hc.Add(v, elementComparer);
                _hash = hc.ToHashCode();
            }

            public bool Equals(DataGroupKey other)
            {
                if (other is null || Values.Length != other.Values.Length) return false;
                for (int i = 0; i < Values.Length; i++)
                    if (!string.Equals(Values[i], other.Values[i], StringComparison.Ordinal)) return false;
                return true;
            }

            public override bool Equals(object obj) => Equals(obj as DataGroupKey);
            public override int GetHashCode() => _hash;

            private sealed class DataGroupKeyComparer : IComparer<DataGroupKey>
            {
                public int Compare(DataGroupKey x, DataGroupKey y)
                {
                    if (x is null) return y is null ? 0 : -1;
                    if (y is null) return 1;
                    var len = Math.Min(x.Values.Length, y.Values.Length);
                    for (int i = 0; i < len; i++)
                    {
                        var cmp = string.Compare(x.Values[i], y.Values[i], StringComparison.Ordinal);
                        if (cmp != 0) return cmp;
                    }
                    return x.Values.Length.CompareTo(y.Values.Length);
                }
            }
        }

        /// <summary>
        /// Identifies one group-key column for a drill-through: the source column (by index and bound name), the set of
        /// distinct underlying values that map into the group (used to build an IN filter), and the formatted key string
        /// (used for the row-visibility fallback).  The value set - rather than a single value - is required because a
        /// group is keyed on the formatted value, so several underlying values can share one group.
        /// </summary>
        public readonly record struct GroupFilterKey(int ColumnIndex, string ColumnName, object[] UnderlyingValues, string FormattedKey);

        /// <summary>
        /// Filters this grid to the rows identified by the supplied Group By keys.  When the grid is bound to a
        /// DataView and every key has a bound column name, the drill is expressed as a DataView RowFilter so the
        /// grid's row counts update and the standard Clear Filters action removes it.  Otherwise (unbound grid, or a
        /// column without a data property) it falls back to toggling row visibility, matching the same formatted-value
        /// semantics used to build the groups.  Use <see cref="ClearFilter"/> to restore all rows.
        /// </summary>
        /// <param name="keys">The group-key columns/values to drill into.</param>
        /// <param name="baseFilter">The RowFilter that was active when the group was produced.  The drill is AND'd
        /// onto it (rather than replacing it) so the drilled rows match the group's counts.</param>
        /// <param name="baseVisibleRows">For the row-visibility fallback, the rows that were visible when the group
        /// was produced.  Rows outside this set stay hidden so the base filter is preserved.</param>
        public void FilterToGroup(IReadOnlyList<GroupFilterKey> keys, string baseFilter = null,
            IReadOnlyCollection<DataGridViewRow> baseVisibleRows = null)
        {
            if (keys == null || keys.Count == 0) return;
            try
            {
                if (DataSource is DataView && keys.All(k => !string.IsNullOrEmpty(k.ColumnName)))
                {
                    var drillFilter = string.Join(Environment.NewLine + " AND ",
                        keys.Select(k => FormatInFilterExpression(k.ColumnName, k.UnderlyingValues)));
                    SetFilter(CombineFilters(baseFilter, drillFilter));
                    return;
                }

                // Fallback: toggle row visibility.  Clearing the current cell avoids "Row associated with the
                // currency manager's position cannot be made invisible" on a data-bound grid.
                CurrentCell = null;
                foreach (var row in Rows.Cast<DataGridViewRow>())
                {
                    if (row.IsNewRow) continue;
                    row.Visible = (baseVisibleRows == null || baseVisibleRows.Contains(row)) && keys.All(k =>
                    {
                        if (k.ColumnIndex < 0 || k.ColumnIndex >= Columns.Count) return false;
                        var cell = row.Cells[k.ColumnIndex];
                        var value = cell.OwningColumn?.ValueType == typeof(string) ? cell.Value : cell.FormattedValue;
                        return string.Equals(value?.ToString() ?? string.Empty, k.FormattedKey, StringComparison.Ordinal);
                    });
                }
                _groupDrillFilterActive = true;
                GridFilterChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error filtering to group");
            }
        }

        /// <summary>Combines two DataView RowFilter expressions with AND, parenthesising each so operator precedence
        /// is preserved.  Either side may be null/empty.</summary>
        private static string CombineFilters(string baseFilter, string additionalFilter)
        {
            if (string.IsNullOrEmpty(baseFilter)) return additionalFilter;
            if (string.IsNullOrEmpty(additionalFilter)) return baseFilter;
            return $"({baseFilter}){Environment.NewLine} AND ({additionalFilter})";
        }

        /// <summary>Builds a DataView RowFilter expression matching a column against a set of values
        /// (<c>[col] IN (...)</c>, or <c>NOT IN</c> when <paramref name="isNotIn"/> is set), with correct NULL
        /// handling: <c>IN</c> never matches NULL, so <c>[col] IS NULL</c> is OR'd in when the set contains a
        /// null/DBNull; <c>NOT IN</c> also drops NULLs, so it is OR'd in when the set does NOT contain a null.  With no
        /// non-null values the expression collapses to <c>[col] IS NULL</c> / <c>[col] IS NOT NULL</c>.  Shared by the
        /// column IN/NOT IN filters and the Group By drill-through (a group key is a formatted value that can span
        /// several underlying values, so the whole set is matched to reproduce the group).</summary>
        private static string FormatInFilterExpression(string colName, IEnumerable<object> values, bool isNotIn = false)
        {
            var esc = EscapeColumnName(colName);
            var list = (values ?? Enumerable.Empty<object>()).ToList();
            var nonNull = list.Where(v => v.DBNullToNull() is not null).Select(GetFormattedValue).Distinct().ToList();
            var hasNull = list.Any(v => v.DBNullToNull() is null);
            if (nonNull.Count == 0) return isNotIn ? $"{esc} IS NOT NULL" : $"{esc} IS NULL";
            var inExpr = $"{esc} {(isNotIn ? "NOT IN" : "IN")} ({string.Join(",", nonNull)})";
            return (isNotIn ? !hasNull : hasNull) ? $"({esc} IS NULL OR {inExpr})" : inExpr;
        }

        // =====================================================================
        //  End Group By
        // =====================================================================

        public static void ShowGridInNewForm(Control grid, string title)
        {
            if (grid.Parent != null)
            {
                grid = grid.DeepCopy();
            }
            var frm = new Form() { Text = title, WindowState = FormWindowState.Maximized };
            grid.Dock = DockStyle.Fill;
            frm.Controls.Add(grid);
            frm.Show();
        }

        private string GetRowColCount => $"Rows: {Rows.Count}   |   Cols: {Columns.Cast<DataGridViewColumn>().Count(column => column.Visible)}";

        private string GetColumnStats(int columnIndex)
        {
            if (columnIndex < 0 || columnIndex >= Columns.Count) return string.Empty;
            var col = Columns[columnIndex];
            var valueType = col.ValueType;
            if (valueType == null || !valueType.IsNumericType()) return string.Empty;

            (int Count, decimal Sum, decimal Min, decimal Max) agg;
            try
            {
                agg = Rows.Cast<DataGridViewRow>()
                    .Where(r => !r.IsNewRow && r.Cells[columnIndex].Value is not null and not DBNull)
                    .Select(r => TryConvertToDecimal(r.Cells[columnIndex].Value, out var d) ? d : (decimal?)null)
                    .Where(v => v.HasValue)
                    .Select(v => v!.Value)
                    .Aggregate((Count: 0, Sum: 0m, Min: decimal.MaxValue, Max: decimal.MinValue),
                        (a, v) => (a.Count + 1, checked(a.Sum + v), v < a.Min ? v : a.Min, v > a.Max ? v : a.Max));
            }
            catch (OverflowException)
            {
                return string.Empty;
            }

            if (agg.Count == 0) return string.Empty;

            var avg = agg.Sum / agg.Count;

            return $"[{col.HeaderText.Replace("\n"," ").Truncate(30,"...")}] Sum: {FormatStatsValue(agg.Sum, col.DefaultCellStyle.Format)}   |   Avg: {FormatStatsValue(avg, col.DefaultCellStyle.Format)}   |   Min: {FormatStatsValue(agg.Min, col.DefaultCellStyle.Format)}   |   Max: {FormatStatsValue(agg.Max, col.DefaultCellStyle.Format)}";
        }

        /// <summary>
        /// Calculate aggregate statistics for the current cell selection when more than one cell is selected.
        /// Stats are only returned when the selected numeric cells use compatible numeric formatting semantics.
        /// </summary>
        private string GetSelectedCellsStats()
        {
            var selectedCellCount = SelectedCells.Count;
            if (selectedCellCount <= 1) return string.Empty;

            var agg = (Count: 0, Sum: 0m, Min: decimal.MaxValue, Max: decimal.MinValue);
            string exactFormat = null;
            string formatCompatibilitySignature = null;

            try
            {
                foreach (DataGridViewCell cell in SelectedCells)
                {
                    if (cell.RowIndex < 0 || cell.ColumnIndex < 0) continue;
                    if (cell.OwningRow.IsNewRow || !cell.OwningRow.Visible) continue;

                    var value = cell.Value;
                    if (value is null or DBNull) continue;

                    var valueType = cell.OwningColumn?.ValueType;
                    if (valueType == null || !valueType.IsNumericType()) continue;

                    if (!TryConvertToDecimal(value, out var decimalValue)) continue;

                    var cellFormat = string.IsNullOrEmpty(cell.Style.Format) ? cell.InheritedStyle.Format : cell.Style.Format;
                    var cellFormatCompatibilitySignature = GetNumericFormatCompatibilitySignature(cellFormat);
                    if (formatCompatibilitySignature == null)
                    {
                        formatCompatibilitySignature = cellFormatCompatibilitySignature;
                        exactFormat = cellFormat;
                    }
                    else if (!string.Equals(formatCompatibilitySignature, cellFormatCompatibilitySignature, StringComparison.Ordinal))
                    {
                        return string.Empty;
                    }
                    else if (!string.Equals(exactFormat, cellFormat, StringComparison.Ordinal))
                    {
                        exactFormat = null;
                    }

                    agg = (
                        agg.Count + 1,
                        checked(agg.Sum + decimalValue),
                        decimalValue < agg.Min ? decimalValue : agg.Min,
                        decimalValue > agg.Max ? decimalValue : agg.Max);
                }
            }
            catch (OverflowException)
            {
                return string.Empty;
            }

            if (agg.Count == 0) return string.Empty;

            var avg = agg.Sum / agg.Count;
            var selectedCellsInfo = selectedCellCount == agg.Count ? selectedCellCount.ToString() : $"{selectedCellCount} (" + agg.Count + " numeric)";
            return $"Selected Cells: {selectedCellsInfo}   |   Sum: {FormatStatsValue(agg.Sum, exactFormat)}   |   Avg: {FormatStatsValue(avg, exactFormat)}   |   Min: {FormatStatsValue(agg.Min, exactFormat)}   |   Max: {FormatStatsValue(agg.Max, exactFormat)}";
        }

        /// <summary>
        /// Build a compatibility signature for a numeric format string so columns with equivalent scaling semantics
        /// can be aggregated together even if they differ only by precision.
        /// </summary>
        private static string GetNumericFormatCompatibilitySignature(string format)
        {
            if (string.IsNullOrWhiteSpace(format)) return "scale:none|div0|pct0|permille0";

            format = format.Trim();
            if (IsStandardNumericFormat(format))
            {
                return GetStandardNumericFormatCompatibilitySignature(format);
            }

            var sections = format.Split(';');
            return string.Join(";", sections.Select(GetCustomNumericFormatSectionCompatibilitySignature));
        }

        /// <summary>
        /// Build a compatibility signature for a standard numeric format specifier.
        /// Signatures are normalized to align with equivalent custom format scaling semantics.
        /// </summary>
        private static string GetStandardNumericFormatCompatibilitySignature(string format)
        {
            return char.ToUpperInvariant(format[0]) switch
            {
                'C' => "scale:currency|div0|pct0|permille0",
                'P' => "scale:percent|div0|pct1|permille0",
                _ => "scale:none|div0|pct0|permille0"
            };
        }

        /// <summary>
        /// Build a compatibility signature for a custom numeric format section based on scaling commas,
        /// percent symbols, and per-mille symbols.
        /// </summary>
        private static string GetCustomNumericFormatSectionCompatibilitySignature(string formatSection)
        {
            var strippedSection = StripFormatLiterals(formatSection);
            var percentCount = strippedSection.Count(c => c == '%');
            var perMilleCount = strippedSection.Count(c => c == '‰');
            var hasCurrency = ContainsCurrencySymbol(strippedSection);
            var scalingCommaCount = GetScalingCommaCount(strippedSection);
            var scaleName = GetCustomFormatScaleName(percentCount, perMilleCount, hasCurrency);
            return $"scale:{scaleName}|div{scalingCommaCount}|pct{percentCount}|permille{perMilleCount}";
        }

        /// <summary>
        /// Determine the scale category for a custom numeric format section.
        /// </summary>
        private static string GetCustomFormatScaleName(int percentCount, int perMilleCount, bool hasCurrency = false)
        {
            if (hasCurrency) return "currency";
            if (percentCount > 0) return "percent";
            if (perMilleCount > 0) return "permille";
            return "none";
        }

        /// <summary>
        /// Detect whether a stripped (literal-free) format section contains a currency symbol.
        /// Checks for the generic currency placeholder ($) and the current culture's currency symbol.
        /// </summary>
        private static bool ContainsCurrencySymbol(string strippedSection)
        {
            if (strippedSection.Contains('$')) return true;
            var currencySymbol = NumberFormatInfo.CurrentInfo.CurrencySymbol;
            return !string.IsNullOrEmpty(currencySymbol) && strippedSection.Contains(currencySymbol, StringComparison.Ordinal);
        }

        /// <summary>
        /// Check whether the format string uses a standard numeric format specifier such as N2, C0, or P1.
        /// </summary>
        private static bool IsStandardNumericFormat(string format)
        {
            if (string.IsNullOrEmpty(format) || !char.IsLetter(format[0])) return false;
            return format.Length == 1 || format[1..].All(char.IsDigit);
        }

        /// <summary>
        /// Remove quoted and escaped literal content from a custom numeric format string so only formatting tokens remain.
        /// </summary>
        private static string StripFormatLiterals(string format)
        {
            var sb = new StringBuilder(format.Length);
            var inSingleQuotes = false;
            var inDoubleQuotes = false;
            var escaped = false;

            foreach (var c in format)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                switch (c)
                {
                    case '\\':
                        escaped = true;
                        continue;
                    case '\'':
                        if (!inDoubleQuotes)
                        {
                            inSingleQuotes = !inSingleQuotes;
                            continue;
                        }
                        break;
                    case '"':
                        if (!inSingleQuotes)
                        {
                            inDoubleQuotes = !inDoubleQuotes;
                            continue;
                        }
                        break;
                }

                if (!inSingleQuotes && !inDoubleQuotes)
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Count the scaling commas that appear after the last integer placeholder in a custom numeric format section.
        /// These commas divide the displayed value by powers of one thousand.
        /// </summary>
        private static int GetScalingCommaCount(string formatSection)
        {
            var decimalPointIndex = formatSection.IndexOf('.');
            var integerSection = decimalPointIndex >= 0 ? formatSection[..decimalPointIndex] : formatSection;
            var lastPlaceholderIndex = integerSection.LastIndexOfAny(['#', '0']);
            if (lastPlaceholderIndex < 0) return 0;

            var scalingCommaCount = 0;
            for (var i = lastPlaceholderIndex + 1; i < integerSection.Length && integerSection[i] == ','; i++)
            {
                scalingCommaCount++;
            }

            return scalingCommaCount;
        }

        private static string FormatStatsValue(decimal value, string format)
        {
            // Stats are formatted using the column's default cell style format if specified, otherwise using a smart format that shows integers without decimal places and small fractions with up to 4 significant figures.
            if (!string.IsNullOrEmpty(format))
            {
                try
                {
                    var formatted = value.ToString(format, CultureInfo.CurrentCulture);
                    if (!string.IsNullOrEmpty(formatted)) return formatted;
                }
                catch (FormatException)
                {
                    // Fall back to the smart formatter when the user-supplied format string is invalid.
                }
            }

            return FormatSmart(value);
        }

        private static bool TryConvertToDecimal(object value, out decimal result)
        {
            try
            {
                result = Convert.ToDecimal(value);
                return true;
            }
            catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
            {
                result = 0;
                return false;
            }
        }

        /// <summary>
        /// Formats a decimal using a significant-digit-aware format: integers display without decimal places,
        /// small fractions use up to 4 significant figures, and other values use N2.
        /// </summary>
        private static string FormatSmart(decimal value)
        {
            if (value == decimal.Truncate(value))
                return value.ToString("N0", CultureInfo.CurrentCulture);

            var abs = Math.Abs(value);
            if (abs > 0 && abs < 0.01m)
                return value.ToString("G4", CultureInfo.CurrentCulture);

            return value.ToString("N2", CultureInfo.CurrentCulture);
        }

        public bool HasFilter => !string.IsNullOrEmpty(RowFilter);

        private bool AreMultipleCellsSelectedFromTheSameColumnOnlyAndMatchClickedColumnIndex()
        {
            return SelectedCells.Count > 1 && (SelectedCells.Cast<DataGridViewCell>()
                       .Select(selectedCell => selectedCell.ColumnIndex).Distinct().Count() == 1) &&
                   SelectedCells[0].ColumnIndex == ClickedColumnIndex;
        }

        private void InFilter(bool isNotIn = false)
        {
            var expr = FormatInFilterExpression(SelectedColumnName,
                SelectedCells.Cast<DataGridViewCell>().Select(cell => cell.Value), isNotIn);
            var filter = string.IsNullOrEmpty(RowFilter) ? expr : RowFilter + Environment.NewLine + " AND " + expr;
            SetFilter(filter);
        }

        private void NotInFilter() => InFilter(true);

        public void RegisterClearFilter(ToolStripItem item)
        {
            GridFilterChanged += (_, _) => { UpdateClearFilter(item); };
            DataSourceChanged += (_, _) => { UpdateClearFilter(item); };
            item.Click += (_, _) => ClearFilter();
        }

        private void UpdateClearFilter(ToolStripItem item)
        {
            // A row-visibility group drill hides rows without a DataView RowFilter, so include it here (mirroring the
            // context-menu Clear Filter items) otherwise the toolbar button would stay disabled with a drill active.
            item.Enabled = !string.IsNullOrEmpty(RowFilter) || _groupDrillFilterActive;
            item.Font = new Font(item.Font, item.Enabled ? FontStyle.Bold : FontStyle.Regular);
            item.ToolTipText = string.IsNullOrEmpty(RowFilter)
                ? (_groupDrillFilterActive ? "Filtered to Group" : "No Filter Applied")
                : RowFilter;
        }

        private void PromptFilter()
        {
            var filter = RowFilter;
            if (CommonShared.ShowInputDialog(ref filter, "Edit Filter") == DialogResult.OK)
            {
                SetFilter(filter);
            }
        }

        private void CopyRow(object sender, EventArgs e)
        {
            if (ClickedRowIndex < 0) return;
            ClearSelection();
            Rows[ClickedRowIndex].Selected = true;
            CopySelected();
        }

        private void CopySelected()
        {
            // Reachable with nothing selected from a toolbar (CreateToolbarItems), unlike a right-click, which selects.
            if (SelectedCells.Count == 0)
            {
                MessageBox.Show("No data to copy", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var sb = new StringBuilder();
            var minCol = SelectedCells
                .Cast<DataGridViewCell>()
                .Min(c => c.ColumnIndex);
            var maxCol = SelectedCells
                .Cast<DataGridViewCell>()
                .Max(c => c.ColumnIndex);
            foreach (var row in SelectedCellRows.Where(row => !row.IsNewRow && row.Visible))
            {
                for (var colIndex = minCol; colIndex <= maxCol; colIndex++)
                {
                    if (!Columns[colIndex].Visible) continue;
                    if (row.Cells[colIndex].Selected)
                    {
                        sb.Append(row.Cells[colIndex].ValueType == typeof(string)
                            ? Convert.ToString(row.Cells[colIndex].Value)
                            : Convert.ToString(row.Cells[colIndex].FormattedValue));
                    }

                    sb.Append("\t");
                }
                if (sb.Length > 0 && sb[^1] == '\t')
                {
                    // Remove the last character (the tab)
                    sb.Remove(sb.Length - 1, 1);
                }

                sb.AppendLine();
            }

            if (sb.Length > 0)
            {
                Clipboard.SetText(sb.ToString());
            }
            else
            {
                MessageBox.Show("No data to copy", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void CopyColumn()
        {
            var sb = new StringBuilder();

            foreach (DataGridViewRow row in Rows)
            {
                if (row.IsNewRow || !row.Visible) continue;
                sb.AppendLine(Rows[ClickedRowIndex].Cells[ClickedColumnIndex].ValueType ==
                              typeof(string) // Formatted value could be truncated
                    ? Convert.ToString(row.Cells[ClickedColumnIndex].Value)
                    : Convert.ToString(row.Cells[ClickedColumnIndex].FormattedValue));
            }

            if (sb.Length > 0)
            {
                Clipboard.SetText(sb.ToString());
            }
            else
            {
                MessageBox.Show("No data to copy", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void CopyCell(object sender, EventArgs e)
        {
            if (Rows[ClickedRowIndex].Cells[ClickedColumnIndex].ValueType ==
                typeof(string)) // Formatted value could be truncated
            {
                Clipboard.SetText(
                    Rows[ClickedRowIndex].Cells[ClickedColumnIndex].Value?.ToString() ?? string.Empty);
            }
            else
            {
                Clipboard.SetText(
                    Rows[ClickedRowIndex].Cells[ClickedColumnIndex].FormattedValue?.ToString() ?? string.Empty);
            }
        }

        public void ExportToExcel()
        {
            if (Columns.Cast<DataGridViewColumn>().Count(c => c.Visible) == 0)
            {
                MessageBox.Show("No data to export", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            CommonShared.PromptSaveDataGridView(this);
        }

        /// <summary>
        /// Guards an export action: shows a warning and returns false when the grid has no visible columns to export.
        /// </summary>
        private bool HasExportableColumns()
        {
            if (Columns.Cast<DataGridViewColumn>().Any(c => c.Visible)) return true;
            MessageBox.Show("No data to export", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        /// <summary>
        /// The default file name for an export, based on <see cref="ResultSetName"/> with invalid file-name characters
        /// replaced by underscores and a timestamp suffix to keep successive exports unique.
        /// </summary>
        private string GetExportDefaultFileName()
        {
            var defaultName = string.IsNullOrEmpty(ResultSetName) ? "GridExport" : ResultSetName;
            foreach (var c in Path.GetInvalidFileNameChars()) defaultName = defaultName.Replace(c, '_');
            return $"{defaultName}_{DateTime.Now:yyyyMMddHHmmss}";
        }

        /// <summary>
        /// Exports the grid's underlying data to a DBA Dash-native file (JSON or XML) via <see cref="GridSerializer"/>.
        /// The XML form preserves column types (loss-less); the JSON form is compact and human-readable.  Files can be
        /// re-opened with the XE trace file viewer.
        /// </summary>
        private void ExportToFile(string extension)
        {
            if (!HasExportableColumns()) return;
            using var dlg = new SaveFileDialog
            {
                Filter = GridSerializer.SaveFilter,
                FilterIndex = GridSerializer.SaveFilterIndex(extension),
                FileName = GetExportDefaultFileName() + extension
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                GridSerializer.SaveDataTable(GetDataTableForExport(false), dlg.FileName);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error exporting grid");
            }
        }

        /// <summary>
        /// Exports the grid to a text file (e.g. a .sql INSERT script or a .md markdown table) using the same generators
        /// as the Script / Copy-as-Markdown actions - only the destination differs (a file rather than the code window
        /// or clipboard).  <paramref name="generate"/> is invoked after the user picks a file so nothing is produced on
        /// cancel.
        /// </summary>
        private void ExportTextToFile(Func<string> generate, string extension, string filterLabel)
        {
            if (!HasExportableColumns()) return;
            using var dlg = new SaveFileDialog
            {
                Filter = $"{filterLabel} (*{extension})|*{extension}",
                FileName = GetExportDefaultFileName() + extension
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                File.WriteAllText(dlg.FileName, generate());
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error exporting grid");
            }
        }

        public void CopyGrid()
        {
            CommonShared.CopyDataGridViewToClipboard(this);
        }

        private bool IsColumnFiltered(int columnIndex)
        {
            if (DataSource is not DataView dv) return false;
            var filter = dv.RowFilter;
            if (string.IsNullOrEmpty(filter)) return false;
            var colName = "[" + Columns[columnIndex].DataPropertyName + "]";
            return filter.Contains(colName);
        }

        private const int CellTruncateLength = 43679; // Cell will not display text beyond this length

        private void DBADashDataGridView_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (Columns[e.ColumnIndex].ValueType == typeof(byte[]) && e.Value != null && e.Value != DBNull.Value)
            {
                var bytes = (byte[])e.Value;
                // Convert the byte array to a hexadecimal string
                e.Value = "0x" + BitConverter.ToString(bytes).Replace("-", string.Empty);
                e.FormattingApplied = true; // Indicate that formatting was applied
            }
            else if (e.Value is DateTime or DateTimeOffset && string.IsNullOrEmpty(e.CellStyle.Format))
            {
                // The grid's own general format leaves out the seconds - see DateTimeFormat.
                e.Value = e.Value is DateTime date
                    ? date.ToString(DateTimeFormat, CultureInfo.CurrentCulture)
                    : ((DateTimeOffset)e.Value).ToString(DateTimeFormat, CultureInfo.CurrentCulture);
                e.FormattingApplied = true;
            }
            else if (Columns[e.ColumnIndex].ValueType == typeof(string) && e.Value != null &&
                     e.Value != DBNull.Value && ((string)e.Value).Length > CellTruncateLength)
            {
                e.Value = ((string)e.Value)[..(CellTruncateLength - 3)] + "...";
                e.FormattingApplied = true;
            }
        }

        private void EnableDoubleBuffering()
        {
            // Set DoubleBuffered to true using reflection
            var dgvType = GetType().BaseType; // Get the type of the base DataGridView class
            var pi = dgvType?.GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
            pi?.SetValue(this, true, null);
        }

        /// <summary>
        /// Used to display context menu when user right-clicks column headers.  Selected column index is stored in clickedColumnIndex
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Dgv_MouseUp(object sender, MouseEventArgs e)
        {
            var dgv = (DBADashDataGridView)sender;
            if (e.Button != MouseButtons.Right) return;

            // Perform a hit test to determine where the click occurred
            var hitTestInfo = dgv.HitTest(e.X, e.Y);
            ClickedColumnIndex = hitTestInfo.ColumnIndex;
            ClickedRowIndex = hitTestInfo.RowIndex;
            switch (hitTestInfo.Type)
            {
                case DataGridViewHitTestType.Cell:
                    if (CellContextMenu.Items.Count == 0) return;
                    CellContextMenuOpening?.Invoke(dgv,
                        new DataGridViewCellEventArgs(ClickedColumnIndex, ClickedRowIndex));
                    CellContextMenu.Show(dgv, e.Location);
                    return;

                case DataGridViewHitTestType.ColumnHeader:
                    {
                        if (ColumnContextMenu.Items.Count == 0) return;
                        ColumnContextMenuOpening?.Invoke(dgv,
                            new DataGridViewCellEventArgs(ClickedColumnIndex, ClickedRowIndex));
                        ColumnContextMenu.Show(dgv, e.Location);
                        break;
                    }
                case DataGridViewHitTestType.None:
                    ColumnContextMenuOpening?.Invoke(dgv,
                        new DataGridViewCellEventArgs(ClickedColumnIndex, ClickedRowIndex));
                    ColumnContextMenu.Show(dgv, e.Location);
                    break;
            }
        }

        public string RowFilter => DataSource is not DataView dv ? string.Empty : dv.RowFilter;
        public string SortString => DataSource is not DataView dv ? string.Empty : dv.Sort;

        public void SetFilter(string filter)
        {
            if (!TrySetFilter(filter, out var ex) && ex != null)
            {
                CommonShared.ShowExceptionDialog(ex, "Error setting row filter");
            }
        }

        /// <summary>
        /// <see cref="SetFilter"/> without the error dialog: for putting back a filter the user set earlier, which may
        /// no longer apply (a column it names has gone).  The previous filter is kept when it fails.
        /// </summary>
        public bool TrySetFilter(string filter) => TrySetFilter(filter, out _);

        private bool TrySetFilter(string filter, out Exception error)
        {
            error = null;
            if (DataSource is not DataView dv) return false;
            // Applying a DataView filter rebinds the rows, superseding any row-visibility group drill.
            _groupDrillFilterActive = false;
            var previousFilter = dv.RowFilter;
            try
            {
                dv.RowFilter = filter;
                FormatFilteredColumns();
                GridFilterChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            catch (Exception ex)
            {
                dv.RowFilter = previousFilter;
                error = ex;
                return false;
            }
        }

        public void ClearFilter()
        {
            var hadGroupDrill = _groupDrillFilterActive;
            _groupDrillFilterActive = false;
            if (DataSource is DataView)
            {
                // SetFilter rebinds the rows, restoring visibility; also explicitly restore visibility in case a
                // group drill hid rows without a DataView filter being present.
                if (hadGroupDrill) SetAllRowsVisible();
                SetFilter(string.Empty);
            }
            else
            {
                SetAllRowsVisible();
                GridFilterChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetAllRowsVisible()
        {
            foreach (var row in Rows.OfType<DataGridViewRow>())
            {
                row.Visible = true;
            }
        }

        private void FormatFilteredColumns()
        {
            foreach (DataGridViewColumn col in Columns)
            {
                col.HeaderCell.Style.Font = new Font(col.HeaderCell.Style.Font ?? Font,
                    IsColumnFiltered(col.Index) ? FontStyle.Bold | FontStyle.Italic : FontStyle.Regular);
            }
        }

        private string SelectedColumnName => Columns[ClickedColumnIndex].DataPropertyName;
        private object SelectedValue => Rows[ClickedRowIndex].Cells[ClickedColumnIndex].Value.DBNullToNull();

        private void FilterLike(bool IsNotLike = false)
        {
            var value = SelectedValue?.ToString();
            if (CommonShared.ShowInputDialog(ref value, "Enter value to filter by:", default,
                    "Use % or * as wildcards") == DialogResult.Cancel) return;
            if (string.IsNullOrEmpty(value)) return;
            AppendFilter(value, SelectedColumnName, IsNotLike ? "NOT LIKE" : "LIKE");
        }

        private void AppendFilter(object value, string colName, string operatorSymbol)
        {
            var filter = string.IsNullOrEmpty(RowFilter) ? RowFilter : RowFilter + Environment.NewLine + " AND ";
            filter += FormatFilterExpression(value, colName, operatorSymbol);
            SetFilter(filter);
        }

        private void FilterNotLike() => FilterLike(true);

        private void FilterByValueWithPrompt(string operatorSymbol)
        {
            var valueString = SelectedValue?.ToString();
            if (CommonShared.ShowInputDialog(ref valueString, $"Enter value to filter by {operatorSymbol}:") ==
                DialogResult.Cancel) return;
            if (string.IsNullOrEmpty(valueString)) return;
            try
            {
                var value = Convert.ChangeType(valueString,
                    SelectedValue?.GetType() ?? typeof(string)); // convert back to original type
                AppendFilter(value, SelectedColumnName, operatorSymbol);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error converting value");
            }
        }

        /// <summary>
        /// Filter by value when data source is not a DataView.  Marking rows visible/not visible based on the value.
        /// </summary>
        private void GridFilterByValue(int colIndex, string operatorSymbol, object value)
        {
            // Clearing the current cell avoids "Row associated with the currency manager's position cannot be made
            // invisible" on a data-bound grid that isn't bound to a DataView (e.g. a BindingSource over a list).
            CurrentCell = null;
            foreach (var row in Rows.OfType<DataGridViewRow>())
            {
                if (row.IsNewRow) continue;
                row.Visible = operatorSymbol switch
                {
                    "=" => row.Visible && row.Cells[colIndex].Value.DBNullToNull()?.ToString() == value?.ToString(),
                    "<>" => row.Visible && row.Cells[colIndex].Value.DBNullToNull()?.ToString() != value?.ToString(),
                    _ => throw new ArgumentException("Operator symbol is not supported", nameof(operatorSymbol))
                };
            }
            GridFilterChanged?.Invoke(this, EventArgs.Empty);
        }

        private void FilterByValue_Click(object sender, EventArgs e)
        {
            var operatorSymbol = ((ToolStripMenuItem)sender).Tag!.ToString();
            if (DataSource is not DataView dv)
            {
                GridFilterByValue(ClickedColumnIndex, operatorSymbol, SelectedValue);
                return;
            }

            AppendFilter(SelectedValue, SelectedColumnName, operatorSymbol);
        }

        private static string EscapeColumnName(string columnName)
        {
            return "[" + columnName.Replace("]", "]]") + "]";
        }

        private static string EscapeValue(string value) => "'" + value?.Replace("'", "''") + "'";

        private static string FormatFilterExpression(object value, string colName, string operatorSymbol)
        {
            colName = EscapeColumnName(colName);
            // Validation
            var validOperators = new[] { "=", "<>", ">", "<", ">=", "<=", "LIKE", "NOT LIKE" };
            if (!validOperators.Contains(operatorSymbol))
            {
                throw new ArgumentException("Invalid operator symbol.", nameof(operatorSymbol));
            }

            // Handle NULL value
            if (value.DBNullToNull() is null)
            {
                return operatorSymbol switch
                {
                    "=" => $"{colName} IS NULL",
                    "<>" => $"{colName} IS NOT NULL",
                    _ => throw new ArgumentException("Invalid operator for NULL value.", nameof(operatorSymbol))
                };
            }

            // Format value for the expression based on its type
            var formattedValue = GetFormattedValue(value);

            return operatorSymbol switch
            {
                "<>" or "NOT LIKE" => $"({colName} {operatorSymbol} {formattedValue} OR {colName} IS NULL)",
                _ => $"{colName} {operatorSymbol} {formattedValue}"
            };
        }

        private static string GetFormattedValue(object value)
        {
            return value switch
            {
                _ when value.GetType().IsNumericType() => value.ToString(),
                DateTime dateTimeValue => $"#{dateTimeValue:yyyy-MM-dd HH:mm:ss.fff}#",
                bool boolValue => boolValue.ToString(),
                _ => EscapeValue(value.ToString())
            };
        }

        /// <summary>
        /// Returns a DataTable containing the data to be exported.
        /// </summary>
        /// <param name="fromGrid">If true, exports the DataGridView.  If false, exports the underlying DataTable.</param>
        private DataTable GetDataTableForExport(bool fromGrid)
        {
            if (fromGrid)
            {
                return DataGridViewToDataTable(this);
            }
            return DataSource switch
            {
                DataView dv => dv.ToTable(),
                DataTable dt => dt,
                _ => DataGridViewToDataTable(this)
            };
        }

        /// <summary>
        /// Generates a SQL CREATE TABLE command based on the provided DataTable schema.
        /// </summary>
        /// <param name="dataTable">The DataTable containing the schema to generate the CREATE TABLE command.</param>
        /// <param name="tableName">The name of the table to be created.</param>
        /// <returns>A string containing the SQL CREATE TABLE command.</returns>
        private static string GenerateCreateTableCommand(DataTable dataTable, string tableName, bool quoteTableName = true)
        {
            var quotedTableName = quoteTableName ? tableName.SqlQuoteName() : tableName;
            var commandText = new StringBuilder($"CREATE TABLE {quotedTableName} (\n\t");

            for (var i = 0; i < dataTable.Columns.Count; i++)
            {
                var column = dataTable.Columns[i];
                var sqlType = ConvertToSqlType(column);

                commandText.Append($"{column.ColumnName.SqlQuoteName()} {sqlType}");

                if (column.AutoIncrement)
                {
                    commandText.Append(" IDENTITY(1,1)");
                }

                if (!column.AllowDBNull)
                {
                    commandText.Append(" NOT NULL");
                }

                if (i < dataTable.Columns.Count - 1)
                {
                    commandText.Append(",\n\t");
                }
            }

            commandText.Append("\n);");

            return commandText.ToString();
        }

        /// <summary>
        /// Converts a DataColumn to its corresponding SQL data type as a string.
        /// </summary>
        /// <param name="column">The DataColumn to convert.</param>
        /// <returns>A string representing the SQL data type.</returns>
        private static string ConvertToSqlType(DataColumn column)
        {
            var columnSize = column.MaxLength; // Note: Not set using DataAdapter Fill method, so types will end up being MAX
            const int numericPrecision = 28;
            const int numericScale = 9;

            return column.DataType switch
            {
                { } t when t == typeof(byte) => "TINYINT",
                { } t when t == typeof(short) => "SMALLINT",
                { } t when t == typeof(int) => "INT",
                { } t when t == typeof(long) => "BIGINT",
                { } t when t == typeof(float) => "REAL",
                { } t when t == typeof(double) => "FLOAT",
                { } t when t == typeof(decimal) || t == typeof(decimal?) =>
                    $"DECIMAL({numericPrecision}, {numericScale})",
                { } t when t == typeof(bool) => "BIT",
                { } t when t == typeof(DateTime) => "DATETIME2",
                { } t when t == typeof(TimeSpan) => "TIME",
                { } t when t == typeof(char) || (t == typeof(string) && columnSize == 1) => "CHAR(1)",
                { } t when t == typeof(string) => columnSize is > 0 and <= 4000
                    ? $"NVARCHAR({columnSize})"
                    : "NVARCHAR(MAX)",
                { } t when t == typeof(byte[]) => columnSize is > 0 and <= 8000
                    ? $"VARBINARY({columnSize})"
                    : "VARBINARY(MAX)",
                { } t when t == typeof(Guid) => "UNIQUEIDENTIFIER",
                _ => "NVARCHAR(MAX)"
            };
        }

        /// <summary>
        /// Saves the provided DataTable to a SQL Server table.
        /// </summary>
        /// <param name="dataTable">The DataTable containing the data to be saved.</param>
        /// <param name="tableName">The name of the table to be created or inserted into.</param>
        /// <param name="connectionString">The connection string to the SQL Server database.</param>
        private static bool SaveDataTableToSql(DataTable dataTable, string tableName, string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            var createSQL = GenerateCreateTableCommand(dataTable, tableName);
            cn.Open();

            var cmd = new SqlCommand(createSQL, cn);
            try
            {
                cmd.ExecuteNonQuery();
            }
            catch (SqlException ex) when (ex.Number == 2714) // Table already exists, provide the option to append
            {
                if (MessageBox.Show("The table already exists.  Import into existing table?", "WARNING",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
            }

            using var bulkCopy = new SqlBulkCopy(cn);

            bulkCopy.DestinationTableName = tableName;

            foreach (DataColumn col in dataTable.Columns)
            {
                bulkCopy.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            }

            bulkCopy.WriteToServer(dataTable);
            return true;
        }

        public static string LastConnectionStringForExport = null;

        // / <summary>
        // / Saves the DataGridView to a SQL Server table.
        // / </summary>
        // / <param name="fromGrid">If true, saves the DataGridView to a table.  If false, saves the underlying DataTable to a table.</param>
        private void SaveTable(bool fromGrid)
        {
            var frm = new DBConnection() { InitialCatalogRequired = true };
            if (!string.IsNullOrEmpty(LastConnectionStringForExport))
            {
                frm.ConnectionString = LastConnectionStringForExport;
            }
            if (frm.ShowDialog() != DialogResult.OK) return;
            LastConnectionStringForExport = frm.ConnectionString;
            var tableName = DateTime.Now.ToString("yyyyMMddHHmmss");
            CommonShared.ShowInputDialog(ref tableName, "Enter table name:");
            try
            {
                if (SaveDataTableToSql(GetDataTableForExport(fromGrid), tableName, frm.ConnectionString))
                {
                    MessageBox.Show("Table saved successfully.", "Success", MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error saving table");
            }
        }

        /// <summary>
        /// Converts a DataGridView to a DataTable.
        /// </summary>
        /// <param name="dgv">The DataGridView to convert.</param>
        public DataTable DataGridViewToDataTable(DataGridView dgv)
        {
            var dt = new DataTable();
            Dictionary<int, DataColumn> columnMapping = new();
            var columnNames = new HashSet<string>();
            // Create table columns based on DataGridView columns
            foreach (DataGridViewColumn column in dgv.Columns)
            {
                if (!column.Visible) continue; // Add only visible columns to DataTable
                var columnName = column.HeaderText.Replace("\n", " ");
                // Ensure unique column names for the DataTable
                var duplicateCount = 0;
                while (columnNames.Contains(columnName))
                {
                    duplicateCount++;
                    columnName = $"{column.HeaderText}[{duplicateCount}]";
                }
                columnNames.Add(columnName);

                var dc = new DataColumn(columnName);
                dc.DataType = column.InferColumnType();

                columnMapping.Add(column.Index, dc);
                dt.Columns.Add(dc);
            }

            // Populate the DataTable with rows from the DataGridView
            foreach (DataGridViewRow row in dgv.Rows)
            {
                if (row.IsNewRow) continue; // Skip the new row in DataGridView
                var dr = dt.NewRow();
                foreach (var col in columnMapping)
                {
                    if (row.Cells[col.Key].Value != null)
                        dr[col.Value] = row.Cells[col.Key].Value;
                    else
                        dr[col.Value] = DBNull.Value; // Handle null values
                }
                dt.Rows.Add(dr);
            }

            return dt;
        }

        // / <summary>
        // / Script DataGridView AS INSERT statements
        // / </summary>
        // / <param name="fromGrid">If true, saves the DataGridView to a table.  If false, saves the underlying DataTable to a table.</param>
        private void ScriptTable(bool fromGrid)
        {
            try
            {
                var insertScript = ScriptTable(fromGrid, true, "#DBADashGrid");
                var frm = new CodeViewer() { Code = insertScript, Language = CodeEditor.CodeEditorModes.SQL };
                frm.ShowDialog();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error generating script");
            }
        }

        public string ScriptTable(bool fromGrid, bool includeHeader, string tableName) => ScriptDataTable(GetDataTableForExport(fromGrid), includeHeader, tableName);

        public static string ScriptDataTable(DataTable dt, bool includeHeader, string tableName)
        {
            var tableScript = GenerateCreateTableCommand(dt, tableName, false);
            var insertStatements = GenerateInsertStatementsWithBatching(dt, tableName, false);
            var header = includeHeader
                ? @$"/*********************************************************
----------------------------------------------------------
|   ____   ____     _      ____               _          |
|  |  _ \ | __ )   / \    |  _ \   __ _  ___ | |__       |
|  | | | ||  _ \  / _ \   | | | | / _` |/ __|| '_ \      |
|  | |_| || |_) |/ ___ \  | |_| || (_| |\__ \| | | |     |
|  |____/ |____//_/   \_\ |____/  \__,_||___/|_| |_|     |
|                                                        |
|	    SQL Server Monitoring by David Wiseman			 |
|       Copyright 2022 Trimble, Inc.					 |
|		https://dbadash.com								 |
|	    https://github.com/trimble-oss/dba-dash			 |
|       Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}					 |
----------------------------------------------------------
*********************************************************/
" : "";
            header += @$"IF OBJECT_ID('tempdb..{tableName}') IS NOT NULL
BEGIN
    DROP TABLE {tableName}
END
GO
";
            var footer = $"\n\nSELECT {GetColumnList(dt)}\nFROM {tableName}\n\n--DROP TABLE {tableName}";
            return header + tableScript + "\n" + string.Join("\n", insertStatements) + footer;
        }

        public static List<string> GenerateInsertStatementsWithBatching(DataTable dataTable, string tableName, bool quoteTableName = true)
        {
            const int batchSize = 1000;
            var insertStatements = new List<string>();
            var totalRows = dataTable.Rows.Count;
            var batchCount = (int)Math.Ceiling(totalRows / (double)batchSize);
            var quotedTableName = quoteTableName ? tableName.SqlQuoteName() : tableName;
            for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
            {
                var batchRows = dataTable.AsEnumerable().Skip(batchIndex * batchSize).Take(batchSize);
                var valuesList = batchRows.Select(row => string.Join(", ", row.ItemArray.Select((value, index) => FormatSqlValue(value, dataTable.Columns[index])))).Select(rowValues => $"({rowValues})").ToList();

                var columnNames = GetColumnList(dataTable);
                var valuesClause = string.Join(",\n", valuesList);
                var insertStatement = $"INSERT INTO {quotedTableName} (\n\t{columnNames})\nVALUES {valuesClause};";
                insertStatements.Add(insertStatement);
            }

            return insertStatements;
        }

        private static string GetColumnList(DataTable dataTable) => string.Join(", \n\t", dataTable.Columns.Cast<DataColumn>().Select(c => c.ColumnName.SqlQuoteName()));

        /// <summary>
        /// Formats a value for use in a SQL statement.
        /// </summary>
        private static string FormatSqlValue(object value, DataColumn column)
        {
            if (value == DBNull.Value)
            {
                return "NULL";
            }
            else if (column.DataType == typeof(string))
            {
                // The column is scripted as NVARCHAR: without the N, characters outside the database's code page become ?
                return "N" + value.ToString().SqlSingleQuoteWithEncapsulation();
            }
            else if (column.DataType == typeof(DateTime))
            {
                return ((DateTime)value).ToString("yyyy-MM-dd HH:mm:ss.fff").SqlSingleQuoteWithEncapsulation();
            }
            else if (column.DataType == typeof(bool))
            {
                return (bool)value ? "1" : "0";
            }
            else if (column.DataType == typeof(byte[]))
            {
                // Convert byte array to hexadecimal string
                var byteArray = (byte[])value;
                var hexString = "0x" + BitConverter.ToString(byteArray).Replace("-", "");
                return hexString;
            }
            else if (column.DataType == typeof(int) || column.DataType == typeof(long) || column.DataType == typeof(short) || column.DataType == typeof(byte) || column.DataType == typeof(decimal) || column.DataType == typeof(float) || column.DataType == typeof(double))
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
            else
            {
                return value.ToString().SqlSingleQuoteWithEncapsulation();
            }
        }

        // Public implementation of Dispose pattern callable by consumers
        public new void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this); // Prevent finalizer from running
            base.Dispose();
        }

        // Protected implementation of Dispose pattern
        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                CellFormatting -= DBADashDataGridView_CellFormatting;
                MouseUp -= Dgv_MouseUp;
                DataSourceChanged -= Dgv_DataSourceChanged;
                ColumnAdded -= Dgv_ColumnsAdded;
                DateTimeFormatChanged -= DateFormat_Changed;
                DataSource = null;
                ColumnContextMenu.Dispose();
                CellContextMenu.Dispose();
            }

            _disposed = true;

            // Call the base class implementation
            base.Dispose(disposing);
        }

        // Destructor
        ~DBADashDataGridView()
        {
            Dispose(false);
        }

        /// <summary>
        /// Show/Hide columns depending on if they have any data
        /// </summary>
        /// <param name="toggleMode">Set to true to toggle the visibility.  Set to false to only hide columns without impacting the visibility of columns already hidden</param>
        public void HideEmptyColumns(bool toggleMode = true)
        {
            if (Rows.Count == 0 || Columns.Count == 0)
            {
                return;
            }

            foreach (DataGridViewColumn column in Columns)
            {
                var hasData = Rows.Cast<DataGridViewRow>().Where(row => !row.IsNewRow && row.Cells[column.Index].Value != null).Any(row => !string.IsNullOrEmpty(row.Cells[column.Index].Value.ToString()?.Trim()));
                column.Visible = (hasData && column.Visible) || (toggleMode && hasData);
            }
        }

        /// <summary>
        /// Copy the DataGridView as a markdown table to the clipboard
        /// </summary>
        /// <param name="prettify">Option to pad text so it looks like a grid when viewing markdown</param>
        public void CopyAsMarkdown(bool prettify = false)
        {
            if (Columns.Cast<DataGridViewColumn>().Count(c => c.Visible) == 0)
            {
                MessageBox.Show("No data to copy", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var markdownText = ConvertToMarkdown(prettify);
            Clipboard.SetText(markdownText);
        }

        /// <summary>
        /// Convert the DataGridView to a markdown table
        /// </summary>
        /// <param name="prettify">Option to pad text so it looks like a grid when viewing markdown</param>
        /// <returns>Markdown text</returns>
        public string ConvertToMarkdown(bool prettify = false)
        {
            var visibleColumns = Columns.Cast<DataGridViewColumn>().Where(c => c.Visible).ToList();
            var sb = new StringBuilder();

            // Calculate column widths if prettifying
            int[] columnWidths = null;
            if (prettify)
            {
                columnWidths = CalculateColumnWidths(visibleColumns);
            }

            // Add header row
            AppendMarkdownHeader(sb, visibleColumns, columnWidths);

            // Add separator row
            AppendMarkdownSeparator(sb, visibleColumns, columnWidths);

            // Add data rows
            AppendMarkdownData(sb, visibleColumns, columnWidths);

            return sb.ToString();
        }

        /// <summary>
        /// Converts the grid to a self-contained HTML document that preserves what the user currently sees:
        /// the active theme's colours and any cell-highlighting rules (read from each cell's <see cref="DataGridViewCell.InheritedStyle"/>),
        /// the visible/ordered columns and the current sort/filter (visible rows only).  WYSIWYG - export only.
        /// Distinct cell styles are emitted once as CSS classes and referenced by cells to keep the file compact.
        /// </summary>
        /// <returns>HTML document text</returns>
        public string ConvertToHtml()
        {
            var visibleColumns = Columns.Cast<DataGridViewColumn>().Where(c => c.Visible)
                .OrderBy(c => c.DisplayIndex).ToList();

            // Registry of distinct CSS rule bodies -> generated class name, so identical cell styles share one class.
            var classNames = new Dictionary<string, string>();
            string ClassFor(string css)
            {
                if (string.IsNullOrEmpty(css)) return null;
                if (!classNames.TryGetValue(css, out var name))
                {
                    name = "c" + classNames.Count;
                    classNames.Add(css, name);
                }
                return name;
            }

            // Header cells all share the theme's column-header colours, so they resolve to a single class.
            var headerStyle = ColumnHeadersDefaultCellStyle;
            var headerClass = ClassFor(BuildCellCss(ToHtmlColor(headerStyle.BackColor), ToHtmlColor(headerStyle.ForeColor),
                null, bold: false, italic: false));

            // First pass: build the table body and collect the classes each cell needs.
            var body = new StringBuilder();
            body.Append("<thead><tr>");
            foreach (var column in visibleColumns)
            {
                var headerText = WebUtility.HtmlEncode(column.HeaderText).Replace("\n", "<br>");
                body.Append(headerClass != null ? $"<th class=\"{headerClass}\">{headerText}</th>" : $"<th>{headerText}</th>");
            }
            body.AppendLine("</tr></thead>");

            body.Append("<tbody>");
            foreach (DataGridViewRow row in Rows)
            {
                if (row.IsNewRow || !row.Visible) continue;

                body.Append("<tr>");
                foreach (var column in visibleColumns)
                {
                    var cell = row.Cells[column.Index];
                    var style = cell.InheritedStyle;
                    var css = BuildCellCss(ToHtmlColor(style.BackColor), ToHtmlColor(style.ForeColor),
                        ToHtmlAlign(style.Alignment), style.Font is { Bold: true }, style.Font is { Italic: true });
                    var cls = ClassFor(css);

                    var text = WebUtility.HtmlEncode(cell.FormattedValue?.ToString() ?? string.Empty)
                        .Replace("\r\n", "<br>").Replace("\n", "<br>");
                    body.Append(cls != null ? $"<td class=\"{cls}\">{text}</td>" : $"<td>{text}</td>");
                }
                body.AppendLine("</tr>");
            }
            body.AppendLine("</tbody>");

            // Second pass: assemble the document, emitting the collected classes into the <style> block.
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html><head><meta charset=\"utf-8\">");
            var title = WebUtility.HtmlEncode(string.IsNullOrEmpty(ResultSetName) ? "Grid Export" : ResultSetName);
            sb.AppendLine($"<title>{title}</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("body{font-family:Segoe UI,Arial,sans-serif;font-size:12px;margin:8px;}");
            // Page background/foreground follow the grid's theme so the table sits on a matching backdrop.
            var pageBack = ToHtmlColor(BackgroundColor);
            var pageFore = ToHtmlColor(DefaultCellStyle.ForeColor);
            if (pageBack != null) sb.AppendLine($"body{{background-color:{pageBack};}}");
            if (pageFore != null) sb.AppendLine($"body{{color:{pageFore};}}");
            sb.AppendLine("table{border-collapse:collapse;}");
            sb.AppendLine("th,td{border:1px solid #999;padding:2px 6px;white-space:nowrap;}");
            foreach (var (css, name) in classNames)
            {
                sb.AppendLine($".{name}{{{css}}}");
            }
            sb.AppendLine("</style></head><body>");
            sb.AppendLine("<table>");
            sb.Append(body);
            sb.AppendLine("</table></body></html>");

            return sb.ToString();
        }

        /// <summary>Builds a CSS rule body (declarations only) for a cell from its resolved style attributes.</summary>
        private static string BuildCellCss(string backColor, string foreColor, string textAlign, bool bold, bool italic)
        {
            var css = new StringBuilder();
            if (backColor != null) css.Append($"background-color:{backColor};");
            if (foreColor != null) css.Append($"color:{foreColor};");
            if (textAlign != null && textAlign != "left") css.Append($"text-align:{textAlign};");
            if (bold) css.Append("font-weight:bold;");
            if (italic) css.Append("font-style:italic;");
            return css.ToString();
        }

        /// <summary>Converts a <see cref="Color"/> to an HTML colour string, or null when the colour is unset.</summary>
        private static string ToHtmlColor(Color color) => color.IsEmpty ? null : ColorTranslator.ToHtml(color);

        /// <summary>Maps a cell content alignment to the equivalent CSS text-align value.</summary>
        private static string ToHtmlAlign(DataGridViewContentAlignment alignment) => alignment switch
        {
            DataGridViewContentAlignment.TopRight or DataGridViewContentAlignment.MiddleRight or DataGridViewContentAlignment.BottomRight => "right",
            DataGridViewContentAlignment.TopCenter or DataGridViewContentAlignment.MiddleCenter or DataGridViewContentAlignment.BottomCenter => "center",
            _ => "left"
        };

        /// <summary>
        /// Gets a clean cell value properly formatted for Markdown
        /// </summary>
        /// <param name="cell">The DataGridViewCell to get the value from</param>
        /// <returns>A string representing the cell value, cleaned for Markdown</returns>
        private static string GetCleanCellValue(DataGridViewCell cell)
        {
            var value = cell.FormattedValue?.ToString() ?? string.Empty;
            return CleanMarkdownText(value);
        }

        /// <summary>
        /// Cleans text for markdown by replacing pipe characters and newlines
        /// </summary>
        private static string CleanMarkdownText(string text)
        {
            // Escape backslashes first to avoid double-escaping
            return text?
                .Replace("\\", "\\\\")
                .Replace("|", "&#124;")
                .Replace("*", "\\*")
                .Replace("_", "\\_")
                .Replace("[", "\\[")
                .Replace("]", "\\]")
                .Replace("(", "\\(")
                .Replace(")", "\\)")
                .Replace("#", "\\#")
                .Replace(">", "\\>")
                .Replace("`", "\\`")
                .Replace("\n", " ")
                .Replace("\r", "") ?? string.Empty;
        }

        /// <summary>
        /// Returns an array of integers representing the maximum width for each column passed in.
        /// </summary>
        /// <param name="columns">Array of columns (e.g. filter for visible columns)</param>
        /// <returns>Array of int representing the maximum width for each column passed in</returns>
        private int[] CalculateColumnWidths(IReadOnlyList<DataGridViewColumn> columns)
        {
            var columnWidths = new int[columns.Count];

            // Calculate width for headers
            for (var i = 0; i < columns.Count; i++)
            {
                var headerText = CleanMarkdownText(columns[i].HeaderText);
                columnWidths[i] = Math.Max(columnWidths[i], headerText.Length);
            }

            // Calculate width for data cells
            foreach (DataGridViewRow row in Rows)
            {
                if (row.IsNewRow || !row.Visible) continue;

                for (var i = 0; i < columns.Count; i++)
                {
                    var value = GetCleanCellValue(row.Cells[columns[i].Index]);
                    columnWidths[i] = Math.Max(columnWidths[i], value.Length);
                }
            }

            return columnWidths;
        }

        /// <summary>
        /// Append the markdown header row to the StringBuilder
        /// </summary>
        private static void AppendMarkdownHeader(StringBuilder sb, IReadOnlyList<DataGridViewColumn> visibleColumns, IReadOnlyList<int> columnWidths)
        {
            sb.Append('|');
            for (var i = 0; i < visibleColumns.Count; i++)
            {
                var headerText = CleanMarkdownText(visibleColumns[i].HeaderText);
                sb.Append(' ');
                sb.Append(columnWidths != null ? headerText.PadRight(columnWidths[i]) : headerText);
                sb.Append(" |");
            }
            sb.AppendLine();
        }

        /// <summary>
        /// Append the markdown separator row to the StringBuilder
        /// </summary>
        private static void AppendMarkdownSeparator(StringBuilder sb, IReadOnlyList<DataGridViewColumn> visibleColumns, IReadOnlyList<int> columnWidths)
        {
            sb.Append('|');
            for (var i = 0; i < visibleColumns.Count; i++)
            {
                sb.Append(' ');
                if (columnWidths != null)
                {
                    sb.Append('-', columnWidths[i]);
                }
                else
                {
                    sb.Append("---");
                }
                sb.Append(" |");
            }
            sb.AppendLine();
        }

        /// <summary>
        /// Append the markdown data rows to the StringBuilder
        /// </summary>
        private void AppendMarkdownData(StringBuilder sb, IReadOnlyList<DataGridViewColumn> visibleColumns, IReadOnlyList<int> columnWidths)
        {
            foreach (DataGridViewRow row in Rows)
            {
                if (row.IsNewRow || !row.Visible) continue;

                sb.Append('|');
                for (var i = 0; i < visibleColumns.Count; i++)
                {
                    var value = GetCleanCellValue(row.Cells[visibleColumns[i].Index]);
                    sb.Append(' ');
                    sb.Append(columnWidths != null ? value.PadRight(columnWidths[i]) : value);
                    sb.Append(" |");
                }
                sb.AppendLine();
            }
        }

        /// <summary>
        /// Copy the DataGridView as JSON to the clipboard using System.Text.Json
        /// </summary>
        /// <param name="prettify">Option to format JSON with indentation for readability</param>
        public void CopyAsJson(bool prettify = false)
        {
            if (Columns.Cast<DataGridViewColumn>().Count(c => c.Visible) == 0)
            {
                MessageBox.Show("No data to copy", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // UnsafeRelaxedJsonEscaping results in more human readable JSON by not escaping characters like <, >, &
            // Potentially less secure if JSON is being embedded in HTML, but we are copying to clipboard.
            var jsonText = ConvertToJson(prettify, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
            Clipboard.SetText(jsonText);
        }

        /// <summary>
        /// Convert the DataGridView to JSON using System.Text.Json
        /// </summary>
        /// <param name="prettify">Option to format JSON with indentation for readability</param>
        /// <param name="encoder">JavaScriptEncoder to use for encoding special characters</param>
        /// <returns>JSON text</returns>
        public string ConvertToJson(bool prettify, JavaScriptEncoder encoder)
        {
            encoder ??= JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            var visibleColumns = Columns.Cast<DataGridViewColumn>().Where(c => c.Visible).ToList();
            var rows = new List<Dictionary<string, object>>();

            foreach (DataGridViewRow row in Rows)
            {
                if (row.IsNewRow || !row.Visible) continue;

                var rowData = new Dictionary<string, object>();
                var usedColumnNames = new HashSet<string>();
                foreach (var column in visibleColumns)
                {
                    var baseColumnName = column.HeaderText.Replace("\n", " ");
                    var columnName = baseColumnName;
                    int suffix = 1;
                    // Ensure unique column names in case of duplicates
                    while (usedColumnNames.Contains(columnName))
                    {
                        columnName = $"{baseColumnName}_{suffix}";
                        suffix++;
                    }
                    usedColumnNames.Add(columnName);

                    var value = row.Cells[column.Index].Value;

                    // Convert value to appropriate JSON-serializable type
                    rowData[columnName] = ConvertToJsonCompatibleValue(value, column);
                }
                rows.Add(rowData);
            }

            var options = new JsonSerializerOptions
            {
                WriteIndented = prettify,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never,
                Encoder = encoder
            };

            return JsonSerializer.Serialize(rows, options);
        }

        /// <summary>
        /// Converts a cell value to a JSON-compatible type
        /// </summary>
        private static object ConvertToJsonCompatibleValue(object value, DataGridViewColumn column)
        {
            if (value == null || value == DBNull.Value)
            {
                return null;
            }

            var columnType = column.ValueType ?? value.GetType();

            // Handle specific types that need conversion
            if (columnType == typeof(byte[]))
            {
                // Convert byte array to Base64 string for JSON compatibility
                return Convert.ToBase64String((byte[])value);
            }

            if (columnType == typeof(DateTime) || columnType == typeof(DateTimeOffset))
            {
                // DateTime and DateTimeOffset are automatically serialized to ISO 8601 format
                return value;
            }

            // All other types (string, int, bool, decimal, etc.) are handled natively by System.Text.Json
            return value;
        }

        private ToolStripMenuItem GetCopyAsJsonMenuItem()
        {
            var menuItem = new ToolStripMenuItem("As JSON", Resources.JsonFile);
            menuItem.DropDownItems.AddRange([
                new ToolStripMenuItem("Compact", Resources.JsonFile, (_, _) => CopyAsJson(false)),
                new ToolStripMenuItem("Prettified", Resources.PrettyCode, (_, _) => CopyAsJson(true))
            ]);
            return menuItem;
        }

        /// <param name="includeContextRow">Offer the right-clicked row - only meaningful from the cell context menu.</param>
        private ToolStripMenuItem GetTransposeMenuItem(bool includeContextRow)
        {
            var menuItem = new ToolStripMenuItem("Transpose", Resources.PivotTable);
            if (includeContextRow)
            {
                menuItem.DropDownItems.Add(new ToolStripMenuItem("Context Row (Right Click)", Resources.PivotTable,
                    (_, _) => TransposeContextRow()));
            }
            menuItem.DropDownItems.Add(new ToolStripMenuItem("Selected Rows", Resources.PivotTable, (_, _) => TransposeSelected()));
            menuItem.DropDownItems.Add(new ToolStripMenuItem("Grid", Resources.PivotTable, (_, _) => TransposeGrid()));
            return menuItem;
        }

        /// <summary>
        /// The grid-wide actions from the context menus, as items for a host's toolbar - copy, export, transpose,
        /// Group By, columns and filters one click away rather than behind a right-click.  Built by the same factories
        /// as the context menus, so the two stay in step.  Actions about the cell or column that was right-clicked
        /// (copy cell, filter by value, hide column...) have nothing to act on from a toolbar, so stay in the menus -
        /// as does Edit Filter, which wants a RowFilter expression typed in: fine next to the filters it edits, but
        /// no way to start filtering from a toolbar.
        /// </summary>
        public ToolStripItem[] CreateToolbarItems()
        {
            var groupBy = ToToolbarItem(GetGroupByMenuItem());
            groupBy.Enabled = HasGroupByColumns;
            DataBindingComplete += (_, _) => groupBy.Enabled = HasGroupByColumns;
            ColumnStateChanged += (_, _) => groupBy.Enabled = HasGroupByColumns;

            var clearFilter = new ToolStripButton("Clear Filters", Resources.Eraser_16x)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                Enabled = false,
                ToolTipText = "No Filter Applied"
            };
            RegisterClearFilter(clearFilter);

            return
            [
                ToolbarDropDown("Copy", Resources.ASX_Copy_blue_16x,
                    GetCopyGridMenuItem(), GetCopySelectedMenuItem(), GetCopyAsMarkdownMenuItem(), GetCopyAsJsonMenuItem()),
                ToolbarDropDown("Export", Resources.Save_16x,
                    GetExportToExcelMenuItem(), GetExportToFileMenuItem(), GetSaveTableMenuItem()),
                new ToolStripSeparator(),
                ToToolbarItem(GetTransposeMenuItem(includeContextRow: false)),
                groupBy,
                new ToolStripSeparator(),
                ToToolbarItem(GetColumnsMenuItem()),
                ToToolbarItem(GetAutoResizeColumns()),
                new ToolStripSeparator(),
                clearFilter
            ];
        }

        /// <summary>
        /// A context menu item as a toolbar item: its sub-items moved onto a drop-down button, or a button that clicks
        /// it - so the action itself is only ever defined once.
        /// </summary>
        private static ToolStripItem ToToolbarItem(ToolStripMenuItem item) =>
            item.HasDropDownItems
                ? ToolbarDropDown(item.Text, item.Image, item.DropDownItems.Cast<ToolStripItem>().ToArray())
                : new ToolStripButton(item.Text, item.Image, (_, _) => item.PerformClick())
                {
                    DisplayStyle = ToolStripItemDisplayStyle.Image,
                    ToolTipText = item.ToolTipText ?? item.Text
                };

        private static ToolStripDropDownButton ToolbarDropDown(string text, Image image, params ToolStripItem[] items)
        {
            var button = new ToolStripDropDownButton(text, image)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                ToolTipText = text
            };
            button.DropDownItems.AddRange(items);
            return button;
        }
    }
}