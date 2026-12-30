using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using System.Collections.Generic;

namespace DBADashGUI.CollectionDates
{
    /// <summary>
    /// A collection's performance over time - duration, CPU and logical reads for collecting and importing, and how the runs
    /// went - opened from the Collection Health report (<see cref="CollectionHealthView"/>).  Each run where the service keeps
    /// them (LogInternalPerformanceCounters) and the range is short enough, otherwise by the hour.
    /// </summary>
    internal static class CollectionPerformanceReport
    {
        public static SystemReport ReportInstance => CollectionPerformance.ReportInstance;
    }
}
