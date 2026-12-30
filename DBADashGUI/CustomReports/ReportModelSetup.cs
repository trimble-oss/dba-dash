using DBADashGUI.Performance;
using System.Runtime.CompilerServices;

namespace DBADashGUI.CustomReports
{
    /// <summary>Gives the shared report definitions the parts of this app they need, before anything in it runs.</summary>
    internal static class ReportModelSetup
    {
        [ModuleInitializer]
        internal static void Initialize()
        {
            SimpleBinder.AddAssembly(typeof(ReportModelSetup).Assembly);
            CounterEntity.GetCounters = CommonData.GetCounters;
        }
    }
}
