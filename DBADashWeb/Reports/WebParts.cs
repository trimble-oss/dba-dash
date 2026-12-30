using DBADashGUI.CustomReports;

namespace DBADashWeb.Reports;

/// <summary>
/// The web app's versions of the links that belong to the Windows app.  The ones left out change something, such as a threshold: those columns
/// aren't shown.
/// </summary>
public static class WebParts
{
    private static readonly Lock Registering = new();
    private static bool registered;

    /// <summary>Before any report is used</summary>
    public static void Register()
    {
        lock (Registering)
        {
            if (registered) return;
            registered = true;
        }
        FrontEnd.AddLink("AgentJobsReport.JobNameLink", () => Drill(() => JobHistory.Instance, ("@InstanceID", "InstanceID"), ("@JobID", "job_id")));
        FrontEnd.AddLink("JobHistory.ViewStepsLink", () => WithValue(Drill(() => JobHistory.StepsInstance, ("@InstanceID", "InstanceID"), ("@JobID", "job_id"), ("@instance_id", "instance_id")), "@StepID", DBNull.Value));
        FrontEnd.AddLink("JobHistory.MessageLink", () => Text("message"));
        FrontEnd.AddLink("ElasticJobHistory.ViewTargetsLink", () => Drill(() => ElasticJobHistory.TargetsInstance, ("@InstanceID", "InstanceID"), ("@JobID", "job_id"), ("@job_execution_id", "job_execution_id")));
        FrontEnd.AddLink("ElasticJobHistory.MessageLink", () => Text("last_message"));
        FrontEnd.AddLink("ElasticJobsReport.MessageLink", () => Text("LastMessage"));
        FrontEnd.AddLink("ElasticJobSteps.CommandLink", () => Text("command"));
        FrontEnd.AddLink("BackupsReport.BackupInstanceDrillDownLink", () => Drill(() => BackupsReport.Instance, ("@InstanceID", "InstanceID")));
        FrontEnd.AddLink("LogShippingReport.LogShippingInstanceDrillDownLink", () => Drill(() => LogShippingReport.Instance, ("@InstanceID", "InstanceID")));
        FrontEnd.AddLink("DBFilesReport.FileHistoryLink", () => Drill(() => TabReports.FileHistory, ("@InstanceID", "InstanceID"), ("@DatabaseID", "DatabaseID"), ("@DataSpaceID", "data_space_id"), ("@FileName", "file_name")));
        FrontEnd.AddLink("DrivesReport.DriveHistoryLink", () => Drill(() => TabReports.DriveHistory, ("@DriveID", "DriveID")));
        FrontEnd.AddLink("DrivesReport.DriveFilesLink", () => WithValue(Drill(() => DBFilesReport.ReportInstance, ("@InstanceIDs", "InstanceID"), ("@DriveName", "Name")), "@FilegroupLevel", false));
        FrontEnd.AddLink("SQLPatchingReport.LifecycleUrlLink", () => new UrlLinkColumnInfo { TargetColumn = "LifecycleUrl" });
        FrontEnd.AddLink("SQLPatchingReport.ProductUpdateReferenceLink", () => new SupportLink { Column = "ProductUpdateReference" });
        FrontEnd.AddLink("SQLPatchingReport.KBListLink", () => new SupportLink { Column = "KBList" });
    }

    internal static SystemDrillDownLinkColumnInfo Drill(Func<SystemReport> report, params (string Parameter, string Column)[] map) =>
        new() { ReportFactory = report, ColumnToParameterMap = map.ToDictionary(m => m.Parameter, m => m.Column) };

    internal static SystemDrillDownLinkColumnInfo WithValue(SystemDrillDownLinkColumnInfo link, string parameter, object value)
    {
        link.ParameterValues = new Dictionary<string, object> { [parameter] = value };
        return link;
    }

    private static TextLinkColumnInfo Text(string column) => new() { TargetColumn = column };
}
