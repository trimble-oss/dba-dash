using DBADash;
using DBADashGUI.CustomReports;
using System.Collections.Generic;

namespace DBADashGUI.DBFiles
{
    internal class TempDBConfigView : CustomReportView
    {
        public TempDBConfigView()
        {
            Report = Instance;
            PreventReportOverwrite = true;
        }

        #region Report definition

        public static SystemReport Instance => TempDBConfigReport.Instance;

        #endregion Report definition
    }
}
