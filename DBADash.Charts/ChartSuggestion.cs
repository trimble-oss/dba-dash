using DBADashSharedGUI;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADashGUI.Charts
{
    /// <summary>A chart to start from for a table nobody has configured one for, worked out from its columns</summary>
    public static class ChartSuggestion
    {
        /// <summary>The most values a column can have to be suggested as the series</summary>
        private const int MaxSeries = 20;

        /// <summary>
        /// The first number column over the first date column as lines, or by the first text column as columns.  A count of rows, as
        /// a pie, where there are no numbers.  Null where there's nothing to chart.
        /// </summary>
        /// <param name="dt">The table</param>
        /// <param name="rows">The rows of it that would be charted, or null for all of them</param>
        public static ChartConfigurationBase For(DataTable dt, IEnumerable<DataRow> rows = null)
        {
            ArgumentNullException.ThrowIfNull(dt);
            var columns = dt.Columns.Cast<DataColumn>().ToList();
            var numbers = columns.Where(c => c.DataType.IsNumericType()).ToList();
            var date = columns.FirstOrDefault(c => c.DataType == typeof(DateTime) || c.DataType == typeof(DateTimeOffset));
            var text = columns.Where(c => c.DataType == typeof(string)).ToList();

            if (numbers.Count == 0)
            {
                return text.Count == 0 ? null : new PieChartConfiguration { CategoryColumn = text[0].ColumnName, CountRows = true };
            }

            if (date != null)
            {
                return new ChartConfiguration
                {
                    ChartType = ChartTypes.Line,
                    XColumn = date.ColumnName,
                    MetricColumn = numbers[0].ColumnName,
                    SeriesColumn = SeriesColumn(rows ?? dt.Rows.Cast<DataRow>(), date, text)
                };
            }

            if (text.Count > 0)
            {
                return new ChartConfiguration
                {
                    ChartType = ChartTypes.Column,
                    XColumn = text[0].ColumnName,
                    MetricColumn = numbers[0].ColumnName
                };
            }

            return numbers.Count < 2
                ? null
                : new ChartConfiguration
                {
                    ChartType = ChartTypes.Line,
                    XColumn = numbers[0].ColumnName,
                    MetricColumn = numbers[1].ColumnName
                };
        }

        /// <summary>
        /// Where dates repeat, the first text column with few enough values to be what tells the rows of a date apart - the wait type,
        /// in waits by hour.  Null if there isn't one.
        /// </summary>
        private static string SeriesColumn(IEnumerable<DataRow> rows, DataColumn date, List<DataColumn> text)
        {
            var dates = new HashSet<object>();
            if (rows.All(r => r.IsNull(date) || dates.Add(r[date]))) return null;

            foreach (var column in text)
            {
                var values = new HashSet<string>();
                foreach (var row in rows)
                {
                    if (!row.IsNull(column)) values.Add((string)row[column]);
                    if (values.Count > MaxSeries) break;
                }
                if (values.Count is > 1 and <= MaxSeries) return column.ColumnName;
            }
            return null;
        }
    }
}
