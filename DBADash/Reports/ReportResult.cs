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

        public ReportResult(DataTable table, ReportResultLayout layout, string defaultName)
        {
            Table = table;
            Name = string.IsNullOrEmpty(layout?.Name) ? defaultName : layout.Name;
            var columns = table.Columns.Cast<DataColumn>()
                .Select(c => new ReportColumn(c, layout?.Columns?.GetValueOrDefault(c.ColumnName)))
                .ToList();
            // As the grid does it: the columns with a saved position are moved to it, lowest first
            foreach (var column in columns.Where(c => c.Layout.DisplayIndex >= 0).OrderBy(c => c.Layout.DisplayIndex).ToList())
            {
                columns.Remove(column);
                columns.Insert(Math.Min(column.Layout.DisplayIndex, columns.Count), column);
            }
            Columns = columns.Where(c => c.Layout.Visible && !IsButton(c)).ToList();
        }

        /// <summary>A link to somewhere else in the app with no data of its own - "Files" on every row of the Files column</summary>
        private static bool IsButton(ReportColumn column) =>
            column.Layout.IsLink && column.Column.Table!.Rows.Cast<DataRow>().All(r => r[column.Column] is DBNull || Equals(r[column.Column], column.Column.ColumnName));
    }

    public class ReportColumn
    {
        public const string DefaultDateFormat = "yyyy-MM-dd HH:mm:ss";

        private (double Min, double Max)? scale;

        public DataColumn Column { get; }
        public ReportColumnLayout Layout { get; }
        public string Header => string.IsNullOrEmpty(Layout.Alias) ? Column.Caption : Layout.Alias;
        public bool IsNumeric => Column.DataType.IsNumericType();

        public ReportColumn(DataColumn column, ReportColumnLayout layout)
        {
            Column = column;
            Layout = layout ?? new ReportColumnLayout();
        }

        /// <summary>The value as the grid shows it</summary>
        public string Format(object value)
        {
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
            if (!string.IsNullOrEmpty(Layout.FormatString))
            {
                try
                {
                    return formattable.ToString(Layout.FormatString, CultureInfo.InvariantCulture);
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
