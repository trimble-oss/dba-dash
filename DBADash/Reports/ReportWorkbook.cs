using ClosedXML.Excel;
using DBADashSharedGUI;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>A report's results as an Excel workbook, a sheet for each result set</summary>
    public static class ReportWorkbook
    {
        public const int MaxRows = 50000;
        private const int MaxCellLength = 32767;
        private const int MaxColumnWidth = 80;

        public static byte[] Create(IEnumerable<ReportResult> results)
        {
            using var workbook = new XLWorkbook();
            var sheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 1;
            foreach (var result in results)
            {
                AddSheet(workbook.Worksheets.Add(ValueExtensions.ExcelSheetName(result.Name, index++, sheetNames)), result);
            }
            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            return stream.ToArray();
        }

        private static void AddSheet(IXLWorksheet sheet, ReportResult result)
        {
            if (result.Columns.Count == 0) return;
            var columnNumber = 0;
            foreach (var column in result.Columns)
            {
                columnNumber++;
                var header = sheet.Cell(1, columnNumber);
                header.SetValue(CleanText(column.Header));
                header.Style.Fill.SetBackgroundColor(XLColor.FromColor(DashColors.TrimbleBlue));
                header.Style.Font.SetFontColor(XLColor.White);
                header.Style.Font.SetBold();
                // Worked out from the text rather than AdjustToContents, which measures it with fonts a server may not have
                var width = column.Header.Length;
                var numberFormat = NumberFormat(column);

                var rowNumber = 1;
                foreach (var row in result.Table.Rows.Cast<DataRow>().Take(MaxRows))
                {
                    rowNumber++;
                    var cell = sheet.Cell(rowNumber, columnNumber);
                    var value = row[column.Column];
                    SetValue(cell, column, value);
                    if (numberFormat != null) cell.Style.NumberFormat.Format = numberFormat;
                    width = Math.Max(width, column.Format(value).Length);
                    var style = column.GetStyle(row);
                    if (style == null) continue;
                    if (!style.BackColor.IsEmpty) cell.Style.Fill.SetBackgroundColor(XLColor.FromColor(style.BackColor));
                    if (!style.ForeColor.IsEmpty) cell.Style.Font.SetFontColor(XLColor.FromColor(style.ForeColor));
                    if (style.Bold) cell.Style.Font.SetBold();
                }
                sheet.Column(columnNumber).Width = Math.Min(width + 3, MaxColumnWidth);
            }
            sheet.SheetView.FreezeRows(1);
            sheet.Range(1, 1, Math.Min(result.Table.Rows.Count, MaxRows) + 1, columnNumber).SetAutoFilter();
        }

        private static void SetValue(IXLCell cell, ReportColumn column, object value)
        {
            if (value is DateTime { Year: >= 1901 } date) // Excel's dates start in 1900
            {
                cell.SetValue(date);
                return;
            }
            if (column.IsNumeric && value is not DBNull && Convert.ToDouble(value, CultureInfo.InvariantCulture) is var number && double.IsFinite(number))
            {
                cell.SetValue(number);
                return;
            }
            // Set as text, so it's never read as a formula whatever it starts with
            var text = CleanText(column.Format(value));
            if (text.Length > 0) cell.SetValue(text);
        }

        private static string CleanText(string text) => text.StripInvalidXmlChars().Truncate(MaxCellLength, true);

        /// <summary>The Excel format for the column's N2, P1...  Null for the default</summary>
        private static string NumberFormat(ReportColumn column)
        {
            if (column.Column.DataType == typeof(DateTime)) return "yyyy-mm-dd hh:mm:ss";
            var format = column.Layout.FormatString;
            if (!column.IsNumeric || string.IsNullOrEmpty(format)) return null;
            var kind = char.ToUpperInvariant(format[0]);
            var decimals = 2;
            if (kind is not ('N' or 'P') || (format.Length > 1 && !int.TryParse(format[1..], out decimals))) return null;
            return (kind == 'N' ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : string.Empty) + (kind == 'P' ? "%" : string.Empty);
        }
    }
}
