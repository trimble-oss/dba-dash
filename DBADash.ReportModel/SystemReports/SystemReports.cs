using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    public class SystemReports : List<CustomReport>
    {
        /// <summary>The default folder of the index reports - see <see cref="CustomReport.DefaultFolder"/></summary>
        public const string IndexesFolder = "Indexes";

        public SystemReports()
        {
            Add(DatabaseExtendedPropertiesReport.Instance);
            Add(DatabaseFinderReport.Instance);
            Add(DeadlockChartsReport.Instance);
            Add(DeadlocksReport.Instance);
            Add(DeletedDatabasesReport.Instance);
            Add(DuplicateIndexesReport.Instance);
            Add(FailedLoginsReport.Instance);
            Add(FlushPlanLogReport.Instance);
            Add(IndexFindingsReport.Instance);
            Add(KillSessionLogReport.Instance);
            Add(MissingIndexesReport.Instance);
            Add(NewDatabasesReport.Instance);
            Add(QueryStatsChartsReport.Instance);
            Add(QueryStatsReport.Instance);
            Add(RestartHistoryReport.Instance);
            Add(UserActionsReport.Instance);
            Add(ServerRoleMembersReport.Instance);
            Add(ServerServicesReport.Instance);
            Add(ServiceStatsReport.Instance);
            Add(SQLLoginPasswordAgeReport.Instance);
            Add(TableSizeHistoryReport.Instance);
            Add(TableSizeReport.Instance);
            Add(TLSCertificateReport.Instance);
            Add(UnusedIndexesReport.Instance);
        }
    }
}