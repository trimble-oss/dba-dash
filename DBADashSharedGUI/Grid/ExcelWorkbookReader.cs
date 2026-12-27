using ClosedXML.Excel;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Reads an Excel workbook as a table per worksheet, so a spreadsheet opens as a grid - and can be filtered, scripted
    /// as INSERTs or saved to a SQL Server table as any other can.
    ///
    /// The first row of a sheet with anything in it is the column names.  Blank rows and sheets, and columns with neither
    /// a name nor a value, are left out.  Hidden rows, columns and sheets are read, so nothing goes missing unnoticed.
    ///
    /// A column is given a type only where every value in it has that type in Excel, and is text otherwise.  Text is never
    /// converted: a code such as 00123 that Excel holds as text keeps its zeros.  A formula is read as the result Excel
    /// saved for it, and only worked out here where there isn't one.  An error such as #N/A is NULL.
    /// </summary>
    public static class ExcelWorkbookReader
    {
        /// <summary>The longest name SQL Server allows, as the columns may well be on their way to a table.</summary>
        private const int MaxColumnNameLength = 128;

        /// <summary>The scale a decimal column is scripted with - a number needing more is read as a float.</summary>
        private const int MaxDecimalScale = 9;

        /// <summary>Numbers beyond this have more digits than Excel keeps (15), so they aren't exact decimals.</summary>
        private const double MaxDecimal = 1e15;

        /// <summary>The largest whole number a double - which is what Excel holds - counts up to without gaps: 2^53.</summary>
        private const double MaxWholeNumber = 9007199254740992;

        /// <summary>The start of an OLE compound file: an encrypted workbook, or an .xls from before Excel 2007.</summary>
        private static readonly byte[] CompoundFileSignature = [0xD0, 0xCF, 0x11, 0xE0];

        /// <summary>Reads each worksheet that isn't empty.  Throws where there are none, or the file can't be read.</summary>
        public static DataSet Load(Stream stream)
        {
            ThrowIfCompoundFile(stream);

            using var workbook = new XLWorkbook(stream);
            // A table can't have its DataSet's name, so one no sheet can have: Excel doesn't allow brackets in them.
            var dataSet = new DataSet("[Workbook]");
            foreach (var sheet in workbook.Worksheets.OrderBy(s => s.Position))
            {
                if (ReadSheet(sheet) is { } table) dataSet.Tables.Add(table);
            }

            if (dataSet.Tables.Count == 0) throw new InvalidDataException("There is no data in the workbook.");
            return dataSet;
        }

        private static void ThrowIfCompoundFile(Stream stream)
        {
            var start = new byte[CompoundFileSignature.Length];
            var read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            if (read == start.Length && start.SequenceEqual(CompoundFileSignature))
            {
                throw new InvalidDataException(
                    "The workbook is password protected, or in the older .xls format.  Save it from Excel as an .xlsx without a password to open it.");
            }
        }

        /// <summary>The sheet as a table named after it, or null if it's empty.</summary>
        private static DataTable ReadSheet(IXLWorksheet sheet)
        {
            // Only the cells in use, not the rectangle around them: a stray value in the last cell of a sheet makes that
            // 17 billion.  And contents only, as a sheet can have formatting far beyond its data.
            var cells = new SortedDictionary<int, List<(int Column, object Value)>>();
            var columnNumbers = new SortedSet<int>();
            foreach (var cell in sheet.CellsUsed(XLCellsUsedOptions.Contents))
            {
                if (CellValue(cell) is not { } value) continue;

                var address = cell.Address;
                if (!cells.TryGetValue(address.RowNumber, out var row)) cells.Add(address.RowNumber, row = []);
                row.Add((address.ColumnNumber, value));
                columnNumbers.Add(address.ColumnNumber);
            }

            // Nothing there, or only formulas with nothing to show and errors
            if (cells.Count == 0) return null;

            // Where each of the sheet's columns goes in a row here, leaving out the ones with nothing in them.
            var positions = columnNumbers.Select((number, i) => (number, i)).ToDictionary(c => c.number, c => c.i);
            var all = cells.Values.Select(row =>
            {
                var values = new object[positions.Count];
                foreach (var (column, value) in row) values[positions[column]] = value;
                return values;
            }).ToList();
            var header = all[0];
            var rows = all.Skip(1).ToList();

            var table = new DataTable(sheet.Name);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var types = new Type[positions.Count];
            for (var i = 0; i < types.Length; i++)
            {
                var index = i;
                types[i] = ColumnType(rows.Select(r => r[index]).Where(v => v is not null));
                table.Columns.Add(ColumnName(header[i], i + 1, names), types[i]);
            }

            table.BeginLoadData();
            foreach (var row in rows)
            {
                table.Rows.Add(row.Select((value, i) => ConvertTo(value, types[i])).ToArray());
            }
            table.EndLoadData();
            return table;
        }

        /// <summary>
        /// The cell's value as a bool, double, DateTime, TimeSpan or string - null for a blank, empty text or an error.
        /// </summary>
        private static object CellValue(IXLCell cell)
        {
            // The result saved with a formula, rather than working it out again: not every Excel function can be.
            var value = cell.CachedValue;
            if (value.IsBlank && cell.HasFormula) value = Calculate(cell);
            return value.Type switch
            {
                XLDataType.Boolean => value.GetBoolean(),
                XLDataType.Number => value.GetNumber(),
                // Excel holds these as a fraction of a day, which is rarely an exact time: 10:30 can read as 10:29:59.9999999
                XLDataType.DateTime => new DateTime(RoundToMilliseconds(value.GetDateTime().Ticks)),
                XLDataType.TimeSpan => new TimeSpan(RoundToMilliseconds(value.GetTimeSpan().Ticks)),
                XLDataType.Text => value.GetText() is { Length: > 0 } text ? text : null,
                _ => null
            };
        }

        /// <summary>
        /// Works out a formula saved without its result, as a workbook written by a library rather than Excel can be.
        /// Blank where it can't be.
        /// </summary>
        private static XLCellValue Calculate(IXLCell cell)
        {
            try
            {
                return cell.Value;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Unable to calculate {cell.Address}: {ex.Message}");
                return Blank.Value;
            }
        }

        private static long RoundToMilliseconds(long ticks) =>
            (long)Math.Round(ticks / (double)TimeSpan.TicksPerMillisecond) * TimeSpan.TicksPerMillisecond;

        /// <summary>The header cell on one line, no longer than SQL Server allows, and not the name of another column.</summary>
        private static string ColumnName(object header, int number, HashSet<string> used)
        {
            var text = header is null
                ? string.Empty
                : string.Join(' ', Text(header).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0) text = $"Column{number}";

            var name = Shorten(text, MaxColumnNameLength);
            for (var i = 2; !used.Add(name); i++)
            {
                var suffix = $" ({i})";
                name = Shorten(text, MaxColumnNameLength - suffix.Length) + suffix;
            }
            return name;
        }

        private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length];

        /// <summary>The narrowest type that holds every one of the values exactly.</summary>
        private static Type ColumnType(IEnumerable<object> values)
        {
            var list = values.ToList();
            if (list.Count == 0) return typeof(string);
            if (list.All(v => v is bool)) return typeof(bool);
            if (list.All(v => v is DateTime)) return typeof(DateTime);
            // SQL Server's time is a time of day, so hours beyond that - a duration - can only be text.
            if (list.All(v => v is TimeSpan t && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))) return typeof(TimeSpan);
            if (!list.All(v => v is double)) return typeof(string);

            var numbers = list.Cast<double>().ToList();
            if (numbers.All(n => n == Math.Truncate(n) && Math.Abs(n) <= MaxWholeNumber))
            {
                return numbers.All(n => n is >= int.MinValue and <= int.MaxValue) ? typeof(int) : typeof(long);
            }
            return numbers.All(IsExactDecimal) ? typeof(decimal) : typeof(double);
        }

        private static bool IsExactDecimal(double number)
        {
            if (Math.Abs(number) >= MaxDecimal) return false;
            var value = (decimal)number;
            return value.Scale <= MaxDecimalScale && (double)value == number;
        }

        private static object ConvertTo(object value, Type type)
        {
            if (value is null) return DBNull.Value;
            if (type == typeof(string)) return Text(value);
            return value.GetType() == type ? value : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }

        /// <summary>A value as text, the same whatever the user's regional settings.</summary>
        private static string Text(object value) => value switch
        {
            string s => s,
            bool b => b ? "TRUE" : "FALSE",
            DateTime d => d.ToString(
                d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : d.Millisecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture),
            TimeSpan t => DurationText(t),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };

        /// <summary>Hours, minutes and seconds with the hours running past 24, as Excel's [h]:mm:ss shows a duration.</summary>
        private static string DurationText(TimeSpan time)
        {
            var size = time.Duration();
            var text = string.Create(CultureInfo.InvariantCulture, $"{(time < TimeSpan.Zero ? "-" : "")}{(long)size.TotalHours:00}:{size.Minutes:00}:{size.Seconds:00}");
            return size.Milliseconds == 0 ? text : string.Create(CultureInfo.InvariantCulture, $"{text}.{size.Milliseconds:000}");
        }
    }
}
