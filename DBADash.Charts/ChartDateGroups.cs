using System.Collections.Generic;
using System.Linq;

namespace DBADashGUI.Charts
{
    /// <summary>The intervals data is grouped into for a chart</summary>
    public static class ChartDateGroups
    {
        /// <summary>Key = minutes</summary>
        public static readonly Dictionary<int, string> Groups = new() {
                {0,"None" },
                { 1, "1min" },
                { 2, "2min" },
                { 5, "5min" },
                { 10, "10min" },
                { 15, "15min" },
                { 30, "30min" },
                { 60, "1hr" },
                { 120, "2hrs" },
                { 240, "4hrs" },
                { 360, "6hrs" },
                { 720, "12hrs" },
                { 1440, "1 Day" },
                { 2880, "2 Days" },
                { 10080, "7 Days" },
                { 20160, "14 Days" }
            };

        /// <summary>
        /// Get date grouping in minutes that will provide the optimal number of points for the chart based on MaxPoints
        /// </summary>
        /// <param name="Mins">Duration in minutes</param>
        /// <param name="MaxPoints">Max points for chart</param>
        /// <returns>Int value for the date grouping in minutes</returns>
        public static int GetGrouping(int Mins, int MaxPoints, int minGrouping = 0)
        {
            int lastMins = 0;

            foreach (var mins in Groups.OrderBy(k => k.Key)
                .Select(k => k.Key)
                .ToList())
            {
                double div = mins == 0 ? 0.2 : mins; // Use a fractional value for 0 (None).  0.2 = Assume 5 points per min.
                if (Mins / div < MaxPoints)
                {
                    lastMins = mins;
                    break;
                }
                lastMins = mins;
            }
            if (lastMins < minGrouping)
            {
                return minGrouping; // If the optimal grouping is less than the minimum grouping specified, return the minimum grouping.
            }
            return lastMins; // We are over MaxPoints but have ran out of date groups so return the last date group.
        }
    }
}
