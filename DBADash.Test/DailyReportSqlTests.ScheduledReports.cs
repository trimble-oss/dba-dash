using DBADash.DailyReport;
using DBADash.Reports;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>Reports from the app that are emailed on a schedule</summary>
    public partial class DailyReportSqlTests
    {
        private static DailyReportConfig NewAppReport(string name, string procedure, string schema = "UserReport")
        {
            var config = NewReport(name, AddEmailServer(name));
            config.ReportType = DailyReportType.Report;
            config.ReportSchemaName = schema;
            config.ReportProcedureName = procedure;
            config.ReportLayout = new ReportLayout { Description = "Before" }.ToJson();
            config.Settings = new DailyReportSettings { Report = new ScheduledReportOptions() };
            return config;
        }

        private static int AddInstance(string name, int engineEdition = 3) => Scalar($@"
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition,UTCOffset,sqlserver_start_time)
VALUES(N'{name}',N'{name}',1,1,{engineEdition},0,GETUTCDATE())
SELECT CAST(SCOPE_IDENTITY() AS INT)");

        [TestMethod]
        public async Task AppReport_RunsWithItsScopePeriodAndParameters()
        {
            Exec(@"CREATE PROC UserReport.AppReportRuns(@InstanceIDs dbo.IDs READONLY, @FromDate DATETIME2, @ToDate DATETIME2, @Name NVARCHAR(50)='default', @Top INT=7)
AS SELECT I.Instance, @Name AS Name, @Top AS [Top], DATEDIFF(mi,@FromDate,@ToDate) AS Period FROM dbo.Instances I WHERE EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = I.InstanceID)");
            AddInstance("AppRunsA");
            var azure = AddInstance("AppRunsAzure", 5);
            var config = NewAppReport("AppRuns", "AppReportRuns");
            config.Settings.Report.PeriodMinutes = 180;
            config.Settings.Report.Parameters.Add(new ReportParameterValue { Name = "@Name", Type = "NVarChar", Value = "it's" });
            config.Settings.Report.Parameters.Add(new ReportParameterValue { Name = "@SinceRemoved", Type = "Int", Value = "1" });

            config = DailyReportRepository.GetReports(ConnectionString, DailyReportRepository.Save(ConnectionString, config)).Single();
            var text = (await DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow)).Content.TextBody;
            StringAssert.Contains(text, "Instance: AppRunsA; Name: it's; Top: 7; Period: 180");
            StringAssert.Contains(text, "Instance: AppRunsAzure;");

            // The report's visibility rules, as the app applies them
            config.ReportLayout = new ReportLayout { AppliesTo = 3 }.ToJson();
            text = (await DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow)).Content.TextBody;
            StringAssert.Contains(text, "Instance: AppRunsA;");
            Assert.IsFalse(text.Contains("AppRunsAzure"));

            // For one instance, which the report doesn't apply to: not run, as a procedure that takes @InstanceID would still be given it
            config.Settings.Report.InstanceID = azure;
            config.Settings.Report.InstanceName = "AppRunsAzure";
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow));
            StringAssert.Contains(error.Message, "no longer applies to AppRunsAzure");

            config.Settings.Report.InstanceID = 999999;
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow));
        }

        [TestMethod]
        public async Task AppReport_EverySystemReportRuns()
        {
            var instanceID = AddInstance("AppSystem");
            foreach (var name in SchedulableReports.SystemReportProcedures)
            {
                var procedure = name.Split('.');
                var config = NewAppReport("System " + procedure[1], procedure[1], procedure[0]);
                config.Settings.Report.InstanceID = instanceID;
                config.Settings.Report.InstanceName = "AppSystem";
                // What the reports opened from another report's row are for.  Left out of the rest
                config.Settings.Report.Parameters.Add(new ReportParameterValue { Name = "@JobID", Type = "UniqueIdentifier", Value = Guid.NewGuid().ToString() });
                config.Settings.Report.Parameters.Add(new ReportParameterValue { Name = "@ObjectID", Type = "BigInt", Value = "1" });
                var content = (await DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow)).Content;
                StringAssert.StartsWith(content.Subject, config.ReportName);
            }
        }

        [TestMethod]
        public async Task AppReport_OnlyKnownReportsRun()
        {
            var config = NewAppReport("AppUnknown", "Instance_Del", "dbo");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DailyReportRunner.BuildAsync(config, ConnectionString, DateTime.UtcNow));
        }

        [TestMethod]
        public void AppReport_SaveNeedsAccessToTheReport()
        {
            Exec("CREATE PROC UserReport.AppReportSecret AS SELECT 1 AS Secret");
            Exec(@"CREATE USER AppReportUser WITHOUT LOGIN
GRANT EXECUTE ON dbo.DailyReport_Upd TO AppReportUser
GRANT EXECUTE ON dbo.DailyReport_ReportLayout_Upd TO AppReportUser
GRANT EXECUTE ON SCHEMA::UserReport TO AppReportUser
GRANT EXECUTE ON dbo.ServerRoleMembers_Get TO AppReportUser
DENY EXECUTE ON UserReport.AppReportSecret TO AppReportUser");
            Exec("CREATE PROC UserReport.AppReportAllowed AS SELECT 1 AS Allowed");
            Exec("CREATE PROC UserReport.AppReportRole AS SELECT 1 AS Allowed");
            Exec("INSERT INTO dbo.CustomReport(SchemaName,ProcedureName,MetaData,Type) VALUES('UserReport','AppReportRole','{\"ReportVisibilityRole\":\"SecurityReports\"}','CustomReport')");
            var serverID = AddEmailServer("AppAccess");

            void SaveAs(string schema, string procedure) => Exec($@"EXECUTE AS USER = 'AppReportUser'
BEGIN TRY
    EXEC dbo.DailyReport_Upd @ReportName='{procedure}',@IsActive=1,@ScheduleTime='08:00',@TimeZone='UTC',@ApplyToTagID=-1,@IncludePerformance=0,@IncludeWeekOverWeek=0,
        @ChangeThresholdPct=50,@EmailServerID={serverID},@Recipients='a@example.com',@ReportType=2,@ReportSchemaName='{schema}',@ReportProcedureName='{procedure}'
    REVERT
END TRY
BEGIN CATCH
    REVERT;
    THROW
END CATCH");

            SaveAs("UserReport", "AppReportAllowed");
            StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => SaveAs("UserReport", "AppReportSecret")).Message, "access");
            StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => SaveAs("UserReport", "AppReportRole")).Message, "access", "Limited to a role in the report's settings");
            StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => SaveAs("dbo", "ServerRoleMembers_Get")).Message, "access", "Limited to a role in the app");
            StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => SaveAs("UserReport", "AppReportMissing")).Message, "does not exist");

            // The Performance report runs the procedures of all its charts
            Exec("GRANT EXECUTE ON dbo.CPU_Get TO AppReportUser");
            StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => SaveAs("dbo", "CPU_Get")).Message, "access");
            Exec("GRANT EXECUTE ON dbo.Waits_Get TO AppReportUser; GRANT EXECUTE ON dbo.IOStats_Get TO AppReportUser; GRANT EXECUTE ON dbo.BlockingSnapshots_Get TO AppReportUser; GRANT EXECUTE ON dbo.Deadlocks_Get TO AppReportUser; GRANT EXECUTE ON dbo.ObjectExecutionStats_Get TO AppReportUser");
            SaveAs("dbo", "CPU_Get");
        }

        [TestMethod]
        public void AppReport_LayoutFollowsTheReport()
        {
            Exec("CREATE PROC UserReport.AppReportLayout AS SELECT 1 AS A");
            var id = DailyReportRepository.Save(ConnectionString, NewAppReport("AppLayout", "AppReportLayout"));
            DailyReportRepository.UpdateReportLayout(ConnectionString, "UserReport", "AppReportLayout", new ReportLayout { Description = "After" }.ToJson());
            Assert.AreEqual("After", ReportLayout.FromJson(DailyReportRepository.GetReports(ConnectionString, id).Single().ReportLayout).Description);
        }

        [TestMethod]
        public void HealthReport_HasNoAppReport()
        {
            var config = NewAppReport("AppHealth", "AppReportMissing");
            config.ReportType = DailyReportType.Full;
            var saved = DailyReportRepository.GetReports(ConnectionString, DailyReportRepository.Save(ConnectionString, config)).Single();
            Assert.IsNull(saved.ReportProcedureName);
            Assert.IsNull(saved.ReportLayout);
        }
    }
}
