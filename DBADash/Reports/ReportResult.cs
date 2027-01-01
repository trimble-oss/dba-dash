using DBADashSharedGUI;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>A result set with the columns the app's grid would show, in its order</summary>
    public class ReportResult
    {
        public string Name { get; }
        public DataTable Table { get; }
        public List<ReportColumn> Columns { get; }

        /// <summary>The columns the grid has but doesn't show, for somewhere they can be chosen</summary>
        public List<ReportColumn> HiddenColumns { get; }

        /// <summary>The <see cref="DataTable.ExtendedProperties"/> key set when the procedure returned more rows than were read</summary>
        public const string TruncatedProperty = "DBADash.Truncated";

        /// <summary>The procedure returned more rows than were read</summary>
        public bool IsTruncated => Table.ExtendedProperties[TruncatedProperty] is true;

        /// <param name="getCells">The colours and formats that depend on the row, for a report that has any</param>
        /// <param name="keepButtons">Keep the columns that are only links, for somewhere they can be followed</param>
        public ReportResult(DataTable table, ReportResultLayout layout, string defaultName, Func<DataRow, Dictionary<string, SystemReportCell>> getCells = null, bool keepButtons = false)
        {
            var cells = getCells == null ? null : table.Rows.Cast<DataRow>().ToDictionary(r => r, getCells);
            Table = table;
            Name = string.IsNullOrEmpty(layout?.Name) ? defaultName : layout.Name;
            var columns = table.Columns.Cast<DataColumn>()
                .Select(c => new ReportColumn(c, layout?.Columns?.GetValueOrDefault(c.ColumnName), cells))
                .ToList();
            // As the grid does it: the columns with a saved position are moved to it, lowest first
            foreach (var column in columns.Where(c => c.Layout.DisplayIndex >= 0).OrderBy(c => c.Layout.DisplayIndex).ToList())
            {
                columns.Remove(column);
                columns.Insert(Math.Min(column.Layout.DisplayIndex, columns.Count), column);
            }
            HiddenColumns = columns.Where(c => !c.Layout.Visible && c.Column.DataType != typeof(byte[])).ToList();
            Columns = columns.Where(c => c.Layout.Visible && (keepButtons || !IsButton(c))).ToList();
        }

        /// <summary>Changes UTC dates to the report's time zone, as the app shows them in its own</summary>
        public static void ConvertDates(DataTable table, ReportResultLayout layout, TimeZoneInfo timeZone)
        {
            // A DateTimeOffset still needs converting to +00:00
            if (timeZone.Equals(TimeZoneInfo.Utc) && table.Columns.Cast<DataColumn>().All(c => c.DataType != typeof(DateTimeOffset))) return;
            foreach (DataColumn column in table.Columns)
            {
                if (column.DataType != typeof(DateTime) && column.DataType != typeof(DateTimeOffset)) continue;
                if (layout?.Columns?.GetValueOrDefault(column.ColumnName)?.ConvertToLocalTimeZone == false) continue;
                column.ReadOnly = false;
                foreach (DataRow row in table.Rows)
                {
                    row[column] = row[column] switch
                    {
                        DateTime d => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(d, DateTimeKind.Utc), timeZone),
                        DateTimeOffset o => TimeZoneInfo.ConvertTime(o, timeZone),
                        var other => other
                    };
                }
            }
        }

        /// <summary>A link to somewhere else in the app with no data of its own - "Files" on every row of the Files column</summary>
        public static bool IsButton(ReportColumn column) =>
            column.Layout.IsLink && column.Column.Table!.Rows.Cast<DataRow>().All(r => r[column.Column] is DBNull || Equals(r[column.Column], column.Column.ColumnName));
    }

    public class ReportColumn
    {
        public const string DefaultDateFormat = "yyyy-MM-dd HH:mm:ss";

        private readonly IReadOnlyDictionary<DataRow, Dictionary<string, SystemReportCell>> cells;
        private (double Min, double Max)? scale;

        public DataColumn Column { get; }
        public ReportColumnLayout Layout { get; }
        public string Header => string.IsNullOrEmpty(Layout.Alias) ? Column.Caption : Layout.Alias;
        public bool IsNumeric => Column.DataType.IsNumericType();

        public ReportColumn(DataColumn column, ReportColumnLayout layout, IReadOnlyDictionary<DataRow, Dictionary<string, SystemReportCell>> cells = null)
        {
            this.cells = cells;
            Column = column;
            Layout = layout ?? new ReportColumnLayout();
        }

        private SystemReportCell GetCell(DataRow row) => cells?.GetValueOrDefault(row)?.GetValueOrDefault(Column.ColumnName);

        /// <summary>The row's value as the grid shows it</summary>
        public string GetText(DataRow row) => Format(row[Column], GetCell(row)?.Format);

        /// <summary>The value as the grid shows it</summary>
        public string Format(object value, string formatString = null)
        {
            formatString ??= Layout.FormatString;
            switch (value)
            {
                case null or DBNull:
                    return Layout.NullValue ?? string.Empty;

                case bool b:
                    // The grid has a check box unless the column has text for its values
                    return b ? Layout.BooleanTrueValue ?? "Yes" : Layout.BooleanFalseValue ?? "No";

                case byte[]:
                    return "(binary)";
            }

            if (value is not IFormattable formattable) return value.ToString();
            if (!string.IsNullOrEmpty(formatString))
            {
                try
                {
                    return formattable.ToString(formatString, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    // Not a format for this type - shown as it is
                }
            }
            var defaultFormat = value switch
            {
                DateTime => DefaultDateFormat,
                DateTimeOffset => DefaultDateFormat + " zzz",
                _ => null
            };
            return formattable.ToString(defaultFormat, CultureInfo.InvariantCulture);
        }

        /// <summary>The cell's highlighting, or null for none</summary>
        public ReportCellStyle GetStyle(DataRow row)
        {
            if (GetCell(row)?.Status is { } status) return ReportStatusColors.Get(status);
            var highlighting = Layout.Highlighting;
            if (highlighting == null) return null;
            var target = string.IsNullOrEmpty(highlighting.TargetColumn) ? Column.ColumnName : highlighting.TargetColumn;
            return row.Table.Columns.Contains(target) ? highlighting.GetStyle(row[target]) : null;
        }

        /// <summary>The cell's data bar as fractions of the cell's width, and its colour.  Null for no bar</summary>
        public (double From, double To, Color Color)? GetDataBar(DataRow row)
        {
            if (Layout.DataBar == null || !TryGetNumber(row[Column], out var number)) return null;
            var (min, max) = scale ??= GetScale();
            if (max <= min) return null;
            // As the grid draws them: out from zero, or from the end of the scale where it doesn't reach zero
            var zero = Math.Clamp(0, min, max);
            var from = (zero - min) / (max - min);
            var to = (Math.Clamp(number, min, max) - min) / (max - min);
            return (Math.Min(from, to), Math.Max(from, to), Layout.DataBar.ColorFor(to, to < from, number));
        }

        private (double Min, double Max) GetScale()
        {
            var low = 0d;
            var high = 0d;
            foreach (DataRow row in Column.Table!.Rows)
            {
                if (!TryGetNumber(row[Column], out var number)) continue;
                low = Math.Min(low, number);
                high = Math.Max(high, number);
            }
            return ((double?)Layout.DataBar.Minimum ?? low, (double?)Layout.DataBar.Maximum ?? high);
        }

        private static bool TryGetNumber(object value, out double number)
        {
            number = 0;
            if (value is null or DBNull || !value.GetType().IsNumericType()) return false;
            number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return double.IsFinite(number);
        }
    }
}
