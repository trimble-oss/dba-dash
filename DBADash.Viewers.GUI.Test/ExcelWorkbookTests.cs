using ClosedXML.Excel;
using DBADashGUI.CustomReports;
using DBADashGUI.Grids;
using DBADashGUI.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.IO;
using System.Windows.Forms;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>Excel workbooks opened as grids, and scripted from there to import into SQL Server.</summary>
    [TestClass]
    public class ExcelWorkbookTests
    {
        private string _folder;

        [TestInitialize]
        public void Setup()
        {
            _folder = Path.Combine(Path.GetTempPath(), "DBADashExcelWorkbookTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
        }

        private string Save(Action<XLWorkbook> build, string fileName = "test.xlsx")
        {
            var path = Path.Combine(_folder, fileName);
            using var workbook = new XLWorkbook();
            build(workbook);
            workbook.SaveAs(path);
            return path;
        }

        /// <summary>A workbook of one sheet with these rows, the first of them the header.</summary>
        private DataTable Load(params object[][] rows) => Load(sheet => Fill(sheet, rows));

        private DataTable Load(Action<IXLWorksheet> build) =>
            GridSerializer.LoadDataSet(Save(w => build(w.AddWorksheet("Sheet1")))).Tables.Cast<DataTable>().Single();

        private static void Fill(IXLWorksheet sheet, params object[][] rows)
        {
            for (var r = 0; r < rows.Length; r++)
            {
                for (var c = 0; c < rows[r].Length; c++)
                {
                    sheet.Cell(r + 1, c + 1).Value = XLCellValue.FromObject(rows[r][c]);
                }
            }
        }

        [TestMethod]
        [DataRow("book.xlsx", true)]
        [DataRow("BOOK.XLSM", true)]
        [DataRow("book.xls", false)]
        [DataRow("book.xlsx.txt", false)]
        public void CanOpen_ExcelExtensions(string file, bool expected) => Assert.AreEqual(expected, ViewerApp.CanOpen(file));

        [TestMethod]
        public void ColumnTypes_FromTheValues()
        {
            var table = Load(
                ["Id", "Big", "Price", "Ratio", "Created", "At", "Active", "Name", "Code", "Mixed", "Empty"],
                [1, 5000000000L, 0.1, 1.0 / 3, new DateTime(2026, 12, 27, 10, 30, 0), new TimeSpan(10, 30, 0), true, "a", "00123", 1.5, null],
                [2, 1, 12, 2, new DateTime(2026, 12, 28), new TimeSpan(23, 59, 59), false, null, "7", "text", null]);

            CollectionAssert.AreEqual(
                new[]
                {
                    typeof(int), typeof(long), typeof(decimal), typeof(double), typeof(DateTime), typeof(TimeSpan), typeof(bool),
                    typeof(string), typeof(string), typeof(string), typeof(string)
                },
                table.Columns.Cast<DataColumn>().Select(c => c.DataType).ToArray());

            Assert.AreEqual(0.1m, table.Rows[0]["Price"]);
            Assert.AreEqual(new DateTime(2026, 12, 27, 10, 30, 0), table.Rows[0]["Created"]);
            Assert.AreEqual(new TimeSpan(23, 59, 59), table.Rows[1]["At"]);
            Assert.AreEqual("00123", table.Rows[0]["Code"], "text keeps its zeros");
            Assert.AreEqual("1.5", table.Rows[0]["Mixed"]);
            Assert.IsTrue(table.Rows[1].IsNull("Name"));
        }

        /// <summary>Every second of a day survives being held as a fraction of one.</summary>
        [TestMethod]
        public void DateTimes_AreNotAFractionOut()
        {
            var start = new DateTime(2026, 12, 27);
            var expected = Enumerable.Range(0, 1000).Select(i => start.AddSeconds(i * 86)).ToList();
            var table = Load([["When"], .. expected.Select(d => new object[] { d })]);

            CollectionAssert.AreEqual(expected, table.Rows.Cast<DataRow>().Select(r => (DateTime)r["When"]).ToList());
        }

        [TestMethod]
        public void Durations_BeyondADay_AreText()
        {
            var table = Load(["Duration"], [new TimeSpan(30, 5, 0)], [new TimeSpan(1, 0, 0)]);

            CollectionAssert.AreEqual(new[] { "30:05:00", "01:00:00" }, table.Rows.Cast<DataRow>().Select(r => r["Duration"]).ToArray());
        }

        [TestMethod]
        public void ColumnNames_AreUsableInSql()
        {
            var table = Load(
                ["Name", "NAME", null, "Two\nlines", 2026, new string('x', 200)],
                ["a", "b", "c", "d", "e", "f"]);

            CollectionAssert.AreEqual(new[] { "Name", "NAME (2)", "Column3", "Two lines", "2026", new string('x', 128) },
                table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
        }

        /// <summary>A table that doesn't start at A1, with a blank row and a spacer column in it.</summary>
        [TestMethod]
        public void BlankRowsAndColumns_AreLeftOut()
        {
            var table = Load(sheet =>
            {
                sheet.Cell("C4").Value = "Id";
                sheet.Cell("E4").Value = "Name";
                sheet.Cell("C5").Value = 1;
                sheet.Cell("E5").Value = "a";
                sheet.Cell("C7").Value = 2;
                sheet.Cell("E7").Value = "b";
                // Formatting alone isn't data
                sheet.Cell("Z500").Style.Fill.BackgroundColor = XLColor.Red;
            });

            CollectionAssert.AreEqual(new[] { "Id", "Name" }, table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
            CollectionAssert.AreEqual(new[] { 1, 2 }, table.Rows.Cast<DataRow>().Select(r => r["Id"]).ToArray());
        }

        [TestMethod]
        public void FormulasAndErrors()
        {
            var table = Load(sheet =>
            {
                Fill(sheet, ["N", "Double", "Lookup"], [2, null, null], [3, null, 5]);
                sheet.Cell("B2").FormulaA1 = "A2*2";
                sheet.Cell("B3").FormulaA1 = "A3*2";
                sheet.Cell("C2").Value = XLError.NoValueAvailable;
            });

            CollectionAssert.AreEqual(new object[] { 4, 6 }, table.Rows.Cast<DataRow>().Select(r => r["Double"]).ToArray());
            Assert.IsTrue(table.Rows[0].IsNull("Lookup"));
            Assert.AreEqual(5, table.Rows[1]["Lookup"], "an error doesn't make the column text");
        }

        [TestMethod]
        public void Sheets_AreATableEach_WithoutTheEmptyOnes()
        {
            var path = Save(w =>
            {
                Fill(w.AddWorksheet("Customers"), ["Id"], [1]);
                w.AddWorksheet("Empty");
                var hidden = w.AddWorksheet("Lookup");
                Fill(hidden, ["Code"], ["x"]);
                hidden.Hide();
            });

            CollectionAssert.AreEqual(new[] { "Customers", "Lookup" },
                GridSerializer.LoadDataSet(path).Tables.Cast<DataTable>().Select(t => t.TableName).ToArray());
        }

        /// <summary>The name a DataSet has by default, which a table in it then can't.</summary>
        [TestMethod]
        [DataRow("NewDataSet")]
        [DataRow("Workbook")]
        public void SheetName_CanBeAnything(string name)
        {
            var path = Save(w => Fill(w.AddWorksheet(name), ["Id"], [1]));
            Assert.AreEqual(name, GridSerializer.LoadDataSet(path).Tables[0].TableName);
        }

        /// <summary>A value in the very last cell of a sheet: 17 billion cells from the first, but only four to read.</summary>
        [TestMethod]
        [Timeout(30000)]
        public void SparseSheet_ReadsOnlyTheCellsInUse()
        {
            var table = Load(sheet =>
            {
                sheet.Cell("A1").Value = "Id";
                sheet.Cell("A2").Value = 1;
                sheet.Cell("XFD1").Value = "Last";
                sheet.Cell("XFD1048576").Value = "x";
            });

            CollectionAssert.AreEqual(new[] { "Id", "Last" }, table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
            Assert.AreEqual(2, table.Rows.Count);
            Assert.IsTrue(table.Rows[0].IsNull("Last"));
            Assert.IsTrue(table.Rows[1].IsNull("Id"));
            Assert.AreEqual("x", table.Rows[1]["Last"]);
        }

        [TestMethod]
        public void UnreadableWorkbooks_SayWhy()
        {
            var empty = Save(w => w.AddWorksheet("Sheet1"), "empty.xlsx");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => GridSerializer.LoadDataSet(empty)).Message, "no data");

            // What a password protected workbook starts with
            var locked = Path.Combine(_folder, "locked.xlsx");
            File.WriteAllBytes(locked, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]);
            StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => GridSerializer.LoadDataSet(locked)).Message, "password");
        }

        /// <summary>Excel keeps a workbook open for writing while it's on screen there.</summary>
        [TestMethod]
        public void Opens_WhileOpenElsewhere()
        {
            var path = Save(w => Fill(w.AddWorksheet("Sheet1"), ["Id"], [1]));
            using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

            Assert.AreEqual(1, GridSerializer.LoadDataSet(path).Tables[0].Rows.Count);
        }

        [TestMethod]
        public void Script_CreatesAndFillsATable()
        {
            var table = Load(
                ["Id", "Name", "Price", "Created", "Active"],
                [1, "O'Brien 東京", 9.99, new DateTime(2026, 12, 27, 10, 30, 0), true],
                [2, null, 10, new DateTime(2026, 12, 28), false]);

            var script = DBADashDataGridView.ScriptDataTable(table, false, "#Import");

            StringAssert.Contains(script, "[Id] INT,\n\t[Name] NVARCHAR(MAX),\n\t[Price] DECIMAL(28, 9),\n\t[Created] DATETIME2,\n\t[Active] BIT");
            StringAssert.Contains(script, "(1, N'O''Brien 東京', 9.99, '2026-12-27 10:30:00.000', 1)");
            StringAssert.Contains(script, "(2, NULL, 10, '2026-12-28 00:00:00.000', 0)");

            // To run against a server by hand
            if (Environment.GetEnvironmentVariable("DBADASH_TEST_SCRIPT_FILE") is { Length: > 0 } file) File.WriteAllText(file, script);
        }

        /// <summary>Opened in the viewer, then read again once another sheet has been filled in.</summary>
        [STATestMethod]
        public void OpensInTheViewer_AndReloadPicksUpANewSheet()
        {
            var path = Save(w => Fill(w.AddWorksheet("Sheet1"), ["Id"], [1], [2]));
            ViewerForm.OpenGridFile(path);
            var window = Application.OpenForms.OfType<ViewerForm>().Single();
            try
            {
                var page = Descendants<TabPage>(window).Single();
                WaitFor(() => page.Controls[0] is GridViewerControl);
                Assert.AreEqual("test.xlsx", page.Text);
                Assert.AreEqual(2, Descendants<DBADashDataGridView>(page).Single().Rows.Count);

                var buttons = Descendants<ToolStrip>(page).SelectMany(t => t.Items.OfType<ToolStripButton>()).ToList();
                Assert.IsFalse(buttons.Single(b => b.ToolTipText?.StartsWith("View File Text") == true).Enabled, "a zip has no text");

                var grid = (GridViewerControl)page.Controls[0];
                grid.ApplyRowFilter("Id = 2");
                Assert.AreEqual(1, Descendants<DBADashDataGridView>(page).Single().Rows.Count);

                // Another sheet, put first: the one that was open is still the one shown, still filtered.
                Save(w =>
                {
                    Fill(w.AddWorksheet("New"), ["Id"], [3]);
                    Fill(w.AddWorksheet("Sheet1"), ["Id"], [1], [2]);
                });
                buttons.Single(b => b.ToolTipText?.StartsWith("Reload") == true).PerformClick();
                WaitFor(() => page.Controls[0] is DataSetViewerControl);
                var list = (DataSetViewerControl)page.Controls[0];
                Assert.AreEqual("Id = 2", Descendants<DBADashDataGridView>(list).Single().RowFilter);
                Assert.AreEqual(1, Descendants<DBADashDataGridView>(list).Single().Rows.Count);
                Assert.IsFalse(list.WatchForNewData);
                // One Watch button to be found, and it works - not another greyed out on the sheet's own toolbar.
                var watch = Descendants<ToolStrip>(list).SelectMany(t => t.Items.OfType<ToolStripButton>())
                    .Single(b => b.Available && b.ToolTipText?.StartsWith("Watch") == true);
                Assert.IsTrue(watch.Enabled);
                Assert.AreEqual(ToolStripItemPlacement.Main, watch.Placement, "on the toolbar, not just available");

                // Watch reads it again by itself, and stays on for the viewer that takes over.
                watch.PerformClick();
                Assert.IsTrue(list.WatchForNewData);
                Assert.IsTrue(Descendants<ToolStrip>(list).SelectMany(t => t.Items.OfType<ToolStripStatusLabel>())
                    .Any(l => l.Text.StartsWith("Watching - last read")), "says it's on");
                Save(w =>
                {
                    Fill(w.AddWorksheet("New"), ["Id"], [3]);
                    Fill(w.AddWorksheet("Sheet1"), ["Id"], [1], [2], [4]);
                });
                WaitFor(() => page.Controls[0] is DataSetViewerControl fresh && fresh != list);
                list = (DataSetViewerControl)page.Controls[0];
                Assert.IsTrue(list.WatchForNewData);
                Assert.AreEqual("Id = 2", list.TableFilters["Sheet1"]);

                // Back to one sheet
                Save(w => Fill(w.AddWorksheet("Sheet1"), ["Id"], [2], [5]));
                WaitFor(() => page.Controls[0] is GridViewerControl);
                grid = (GridViewerControl)page.Controls[0];
                Assert.IsTrue(grid.WatchForNewData);
                Assert.AreEqual("Id = 2", grid.RowFilter);
            }
            finally
            {
                window.Close();
            }
        }

        private static void WaitFor(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Assert.IsTrue(condition(), "timed out");
        }

        private static IEnumerable<T> Descendants<T>(Control parent) where T : Control =>
            parent.Controls.Cast<Control>().SelectMany(c => (c is T match ? [match] : Enumerable.Empty<T>()).Concat(Descendants<T>(c)));
    }
}
