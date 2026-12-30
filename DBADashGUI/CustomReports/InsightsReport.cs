using DBADashGUI.Performance;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.CustomReports
{
    /// <summary>A system report with cards worked out in code rather than returned by the procedure - for a report of metric charts, which has no procedure.</summary>
    public class InsightsReport : SystemReport
    {
        /// <summary>
        /// Run after the report has been drawn, so the charts never wait for it, and shown above the results as with
        /// <see cref="CustomReport.ShowInsights"/>.  Null or an empty list for no cards.  Passed the dates the charts were loaded for.
        /// </summary>
        [JsonIgnore]
        internal Func<DBADashContext, (DateTime FromUtc, DateTime ToUtc), CancellationToken, Task<List<Insight>>> InsightsProvider { get; set; }
    }
}
