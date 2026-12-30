using System;

namespace DBADashGUI.Performance
{
    public static class MetricChartFactory
    {
        /// <summary>
        /// Create the associated chart control
        /// </summary>
        public static IMetricChart GetChart(this IMetric metric) => metric switch
        {
            BlockingMetric blocking => new Blocking { Metric = blocking },
            CPUMetric cpu => new CPU { Metric = cpu },
            IOMetric io => new IOPerformance { Metric = io },
            ObjectExecutionMetric objectExecution => new ObjectExecution { Metric = objectExecution },
            PerformanceCounterMetric counter => new PerformanceCounters { Metric = counter },
            ResourceGovernorResourcePoolMetric pools => new ResourceGovernorResourcePools { Metric = pools },
            ResourceGovernorWorkloadGroupsMetric groups => new ResourceGovernorWorkloadGroupsMetrics { Metric = groups },
            WaitMetric waits => new Waits { Metric = waits },
            _ => throw new NotSupportedException($"No chart for {metric?.GetType().Name ?? "null"}")
        };
    }
}
