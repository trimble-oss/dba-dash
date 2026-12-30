using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace DBADashGUI.Performance
{
    /// <summary>
    /// The state of a metric chart: everything needed to draw the chart again, saved with a view or a report.  Each front end has the chart itself.
    /// </summary>
    public interface IMetric
    {
        public enum MetricTypes
        {
            PerformanceCounter,
            CPU,
            IO,
            Blocking,
            ObjectExecution,
            Waits,
            ResourceGovernorWorkloadGroups,
            ResourceGovernorResourcePools
        }

        public enum AggregateTypes
        {
            Avg,
            Total,
            Sum,
            Max,
            Min,
            SampleCount,
            None
        }

        [JsonConverter(typeof(StringEnumConverter))]
        public MetricTypes MetricType { get; }
    }
}