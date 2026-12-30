using DBADashGUI.AgentJobs;
using DBADashGUI.Backups;
using DBADashGUI.Changes;
using DBADashGUI.Checks;
using DBADashGUI.CollectionDates;
using DBADashGUI.DBFiles;
using DBADashGUI.Drives;
using DBADashGUI.ElasticJobs;
using DBADashGUI.HA;
using DBADashGUI.LogShipping;
using DBADashGUI.LastGoodCheckDB;
using DBADashGUI.DBADashAlerts;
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
            AddFrontEndParts();
            CounterEntity.GetCounters = CommonData.GetCounters;
        }

        /// <summary>The views and dialogs the shared reports open here</summary>
        private static void AddFrontEndParts()
        {
            FrontEnd.HasEverything = true;
            SecurityCheckReport.CanManage = () => SecurityView.CanManage;
            FrontEnd.AddLink("AgentJobsReport.AcknowledgeLink", () => new AgentJobsView.AcknowledgeLink());
            FrontEnd.AddLink("AgentJobsReport.JobConfigureLink", () => new AgentJobsView.JobConfigureLink());
            FrontEnd.AddLink("AgentJobsReport.JobNameLink", () => new AgentJobsView.JobNameLink());
            FrontEnd.AddLink("BackupsReport.BackupConfigureThresholdLink", () => new BackupsView.BackupConfigureThresholdLink { DatabaseLevel = false });
            FrontEnd.AddLink("BackupsReport.BackupConfigureThresholdLink.Database", () => new BackupsView.BackupConfigureThresholdLink { DatabaseLevel = true });
            FrontEnd.AddLink("BackupsReport.BackupInstanceDrillDownLink", () => new BackupsView.BackupInstanceDrillDownLink());
            FrontEnd.AddLink("CollectionHealthReport.ThresholdsLink", () => new CollectionHealthView.ThresholdsLink());
            FrontEnd.AddLink("DBFilesReport.FileConfigureLink", () => new DBFilesView.FileConfigureLink());
            FrontEnd.AddLink("DBFilesReport.FileHistoryLink", () => new DBFilesView.FileHistoryLink());
            FrontEnd.AddLink("DBSpaceReport.SpaceTrackingDrillDownLink", () => new SpaceTracking.SpaceTrackingDrillDownLink());
            FrontEnd.AddLink("DrivesReport.DriveConfigureLink", () => new DrivesView.DriveConfigureLink());
            FrontEnd.AddLink("DrivesReport.DriveFilesLink", () => new DrivesView.DriveFilesLink());
            FrontEnd.AddLink("DrivesReport.DriveHistoryLink", () => new DrivesView.DriveHistoryLink());
            FrontEnd.AddLink("EditNotesLinkColumnInfo", () => new EditNotesLinkColumnInfo());
            FrontEnd.AddLink("ElasticJobHistory.MessageLink", () => new ElasticJobHistoryReport.MessageLink());
            FrontEnd.AddLink("ElasticJobHistory.ViewTargetsLink", () => new ElasticJobHistoryReport.ViewTargetsLink());
            FrontEnd.AddLink("ElasticJobSteps.CommandLink", () => new ElasticJobStepsReport.CommandLink());
            FrontEnd.AddLink("ElasticJobsReport.AcknowledgeLink", () => new ElasticJobsView.AcknowledgeLink());
            FrontEnd.AddLink("ElasticJobsReport.JobConfigureLink", () => new ElasticJobsView.JobConfigureLink());
            FrontEnd.AddLink("ElasticJobsReport.MessageLink", () => new ElasticJobsView.MessageLink());
            FrontEnd.AddLink("IdentityColumnsReport.EditThresholdLink", () => new IdentityColumnsView.EditThresholdLink());
            FrontEnd.AddLink("JobHistory.MessageLink", () => new JobHistoryReport.MessageLink());
            FrontEnd.AddLink("JobHistory.RunDurationLink", () => new JobHistoryReport.RunDurationLink());
            FrontEnd.AddLink("JobHistory.ViewStepsLink", () => new JobHistoryReport.ViewStepsLink());
            FrontEnd.AddLink("LastGoodCheckDBReport.ConfigureLink", () => new LastGoodCheckDBView.ConfigureLink());
            FrontEnd.AddLink("LogShippingReport.LogShippingConfigureThresholdLink", () => new LogShippingView.LogShippingConfigureThresholdLink { DatabaseLevel = false });
            FrontEnd.AddLink("LogShippingReport.LogShippingConfigureThresholdLink.Database", () => new LogShippingView.LogShippingConfigureThresholdLink { DatabaseLevel = true });
            FrontEnd.AddLink("LogShippingReport.LogShippingInstanceDrillDownLink", () => new LogShippingView.LogShippingInstanceDrillDownLink());
            FrontEnd.AddLink("RunningJobsReport.RunningTimeLink", () => new RunningJobsView.RunningTimeLink());
            FrontEnd.AddLink("SQLPatchingReport.KBListLink", () => new SQLPatchingView.KBListLink());
            FrontEnd.AddLink("SQLPatchingReport.LifecycleUrlLink", () => new SQLPatchingView.LifecycleUrlLink());
            FrontEnd.AddLink("SQLPatchingReport.ProductUpdateReferenceLink", () => new SQLPatchingView.ProductUpdateReferenceLink());
            FrontEnd.AddLink("SecurityCheckReport.ConfigureLink", () => new SecurityView.ConfigureLink());
            FrontEnd.AddLink("SecurityCheckReport.ExcludeLink", () => new SecurityView.ExcludeLink());
            FrontEnd.AddLink("ServiceBrokerReport.EditThresholdLink", () => new ServiceBrokerView.EditThresholdLink());
            FrontEnd.AddView(typeof(AgentJobsView));
            FrontEnd.AddView(typeof(BackupsView));
            FrontEnd.AddView(typeof(CollectionHealthView));
            FrontEnd.AddView(typeof(DBFilesView));
            FrontEnd.AddView(typeof(DBOptionsReport));
            FrontEnd.AddView(typeof(DrivesView));
            FrontEnd.AddView(typeof(ElasticJobsView));
            FrontEnd.AddView(typeof(ErrorLogView));
            FrontEnd.AddView(typeof(FailoverClusterView));
            FrontEnd.AddView(typeof(IdentityColumnsView));
            FrontEnd.AddView(typeof(LastGoodCheckDBView));
            FrontEnd.AddView(typeof(LogShippingView));
            FrontEnd.AddView(typeof(OSLoadedModulesView));
            FrontEnd.AddView(typeof(RunningJobsView));
            FrontEnd.AddView(typeof(SQLPatchingView));
            FrontEnd.AddView(typeof(SecurityView));
            FrontEnd.AddView(typeof(ServiceBrokerView));
            FrontEnd.AddView(typeof(SpaceTracking));
            FrontEnd.AddView(typeof(TempDBConfigView));
        }
    }
}
