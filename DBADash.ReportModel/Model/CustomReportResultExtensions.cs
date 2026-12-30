using System.Linq;

namespace DBADashGUI.CustomReports
{
    public static class CustomReportResultExtensions
    {
        /// <summary>Orders the columns as they were added</summary>
        public static CustomReportResult SetDisplayIndexBasedOnColumnOrder(this CustomReportResult result)
        {
            for (int i = 0; i < result.Columns.Count; i++)
            {
                var columnName = result.Columns.Keys.ElementAt(i);
                var column = result.Columns[columnName];
                column.DisplayIndex = i;
            }
            return result;
        }
    }
}
