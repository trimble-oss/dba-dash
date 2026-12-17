using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;

namespace DBADash.Test
{
    /*
     * The daily job checks (dbo.AgentJobStatus & dbo.ElasticJobStatus) with cancelled executions, which count as failures unless the
     * thresholds ignore them.
     */
    public partial class AlertSqlTests
    {
        private sealed record JobStatus(string ConnectionID, int Status, int FailCount24Hrs, int FailCount7Days, int StepFails24Hrs, int StepFails7Days, int Cancelled24Hrs, bool IsLastFail, int? FailedMinsAgo);

        /// <summary>Every threshold that cancelled executions count towards, at root level</summary>
        private static string JobThresholds(bool ignoreCancelled) => $@"
DELETE dbo.AgentJobThresholds
EXEC dbo.AgentJobThresholds_Upd @InstanceId = -1, @job_id = '00000000-0000-0000-0000-000000000000', @Inherit = 0,
	@TimeSinceLastFailureWarning = 10080, @TimeSinceLastFailureCritical = 60, @LastFailIsCritical = 1, @LastFailIsWarning = 0,
	@FailCount24HrsWarning = 1, @FailCount24HrsCritical = 1, @FailCount7DaysWarning = 1, @FailCount7DaysCritical = 1,
	@JobStepFails24HrsWarning = 1, @JobStepFails24HrsCritical = 1, @JobStepFails7DaysWarning = 1, @JobStepFails7DaysCritical = 1,
	@IgnoreCancelled = {(ignoreCancelled ? 1 : 0)}
";

        /// <summary>Status of the jobs on each instance: 1 critical, 4 OK, 5 acknowledged</summary>
        private static Dictionary<string, JobStatus> GetJobStatus(string sql, string view = "dbo.AgentJobStatus")
        {
            var statuses = new Dictionary<string, JobStatus>();
            RunAndRollback(sql + $@"
SELECT I.ConnectionID, J.JobStatus, J.FailCount24Hrs, J.FailCount7Days, J.JobStepFails24Hrs, J.JobStepFails7Days, J.CancelledCount24Hrs, J.IsLastFail, J.TimeSinceLastFailed
FROM {view} J
JOIN dbo.Instances I ON I.InstanceID = J.InstanceID", cmd =>
            {
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    statuses.Add((string)rdr[0], new JobStatus((string)rdr[0], (int)rdr[1], (int)rdr[2], (int)rdr[3], (int)rdr[4], (int)rdr[5], (int)rdr[6], (int)rdr[7] == 1, rdr[8] as int?));
                }
            });
            return statuses;
        }

        /// <summary>Alert's job failed 30 mins ago and was cancelled 10 mins ago.  OK's was only cancelled.  Both have a step with the same outcome.</summary>
        private static readonly string FailedAndCancelledRuns = JobRuns(
            new("@Alert", "Backup job", 30, 0), new("@Alert", "Backup job", 30, 0, 1), new("@Alert", "Backup job", 10, 3), new("@Alert", "Backup job", 10, 3, 1),
            new("@OK", "Backup job", 10, 3), new("@OK", "Backup job", 10, 3, 1));

        [TestMethod]
        public void AgentJobStatusCountsCancelledAsFailedByDefault()
        {
            var status = GetJobStatus(TwoInstances + JobsWithHistory + JobThresholds(false) + FailedAndCancelledRuns);
            AssertStatus(new JobStatus("Alert", 1, 2, 2, 2, 2, 1, true, 10), status["Alert"]);
            AssertStatus(new JobStatus("OK", 1, 1, 1, 1, 1, 1, true, 10), status["OK"]);
        }

        [TestMethod]
        public void AgentJobStatusIgnoringCancelled()
        {
            var status = GetJobStatus(TwoInstances + JobsWithHistory + JobThresholds(true) + FailedAndCancelledRuns);
            AssertStatus(new JobStatus("Alert", 1, 1, 1, 1, 1, 1, true, 30), status["Alert"]);
            AssertStatus(new JobStatus("OK", 4, 0, 0, 0, 0, 1, false, null), status["OK"]);
        }

        /// <summary>A job cancelled after its failure was acknowledged stays acknowledged if cancelled executions are ignored</summary>
        [TestMethod]
        [DataRow(false, 1)]
        [DataRow(true, 5)]
        public void AgentJobStatusCancelledAfterAcknowledged(bool ignoreCancelled, int expectedStatus)
        {
            var status = GetJobStatus(TwoInstances + JobsWithHistory + JobThresholds(ignoreCancelled) + FailedAndCancelledRuns + @"
UPDATE dbo.Jobs SET AckDate = DATEADD(mi,-20,GETUTCDATE())");
            Assert.AreEqual(expectedStatus, status["Alert"].Status);
        }

        /// <summary>Job step fails in the last 24 hours doesn't include the rest of the 7 days</summary>
        [TestMethod]
        public void AgentJobStatusStepFails24Hrs()
        {
            var status = GetJobStatus(TwoInstances + JobsWithHistory + JobThresholds(false) + JobRuns(new("@Alert", "Backup job", 3 * 1440, 0, 1), new("@Alert", "Backup job", 10, 0, 1)));
            Assert.AreEqual(1, status["Alert"].StepFails24Hrs);
            Assert.AreEqual(2, status["Alert"].StepFails7Days);
        }

        /// <summary>Purge failed on both instances' job databases 30 mins ago on Alert only, and was canceled 10 mins ago on both, against a database each time</summary>
        private const string ElasticRuns = @"
DECLARE @Job UNIQUEIDENTIFIER = NEWID(), @Failed UNIQUEIDENTIFIER = NEWID(), @Cancelled UNIQUEIDENTIFIER = NEWID(), @Now DATETIME2(2) = SYSUTCDATETIME()
DECLARE @Jobs dbo.ElasticJobs, @CancelledRuns dbo.ElasticJobExecutions, @AllRuns dbo.ElasticJobExecutions
INSERT INTO @Jobs(job_id,job_name,enabled) VALUES(@Job,N'Purge',1)
INSERT INTO @CancelledRuns(job_execution_id,job_id,step_id,is_active,lifecycle,create_time,start_time,end_time,target_type,target_database_name)
VALUES(@Cancelled,@Job,NULL,0,N'Canceled',DATEADD(mi,-11,@Now),DATEADD(mi,-11,@Now),DATEADD(mi,-10,@Now),NULL,NULL),
	(@Cancelled,@Job,1,0,N'Canceled',DATEADD(mi,-11,@Now),DATEADD(mi,-11,@Now),DATEADD(mi,-10,@Now),N'SqlDatabase',N'db1')
INSERT INTO @AllRuns SELECT * FROM @CancelledRuns
INSERT INTO @AllRuns(job_execution_id,job_id,step_id,is_active,lifecycle,create_time,start_time,end_time,target_type,target_database_name)
VALUES(@Failed,@Job,NULL,0,N'Failed',DATEADD(mi,-31,@Now),DATEADD(mi,-31,@Now),DATEADD(mi,-30,@Now),NULL,NULL),
	(@Failed,@Job,1,0,N'Failed',DATEADD(mi,-31,@Now),DATEADD(mi,-31,@Now),DATEADD(mi,-30,@Now),N'SqlDatabase',N'db1')
EXEC dbo.ElasticJobs_Upd @InstanceID = @Alert, @ElasticJobs = @Jobs, @ElasticJobExecutions = @AllRuns, @SnapshotDate = @Now
EXEC dbo.ElasticJobs_Upd @InstanceID = @OK, @ElasticJobs = @Jobs, @ElasticJobExecutions = @CancelledRuns, @SnapshotDate = @Now
";

        /// <summary>Elastic jobs share the thresholds, so ignoring cancelled executions applies to them too</summary>
        [TestMethod]
        public void ElasticJobStatusIgnoringCancelled()
        {
            var status = GetJobStatus(TwoInstances + JobThresholds(false) + ElasticRuns, "dbo.ElasticJobStatus");
            AssertStatus(new JobStatus("Alert", 1, 2, 2, 2, 2, 1, true, 10), status["Alert"]);
            AssertStatus(new JobStatus("OK", 1, 1, 1, 1, 1, 1, true, 10), status["OK"]);

            status = GetJobStatus(TwoInstances + JobThresholds(true) + ElasticRuns, "dbo.ElasticJobStatus");
            AssertStatus(new JobStatus("Alert", 1, 1, 1, 1, 1, 1, true, 30), status["Alert"]);
            AssertStatus(new JobStatus("OK", 4, 0, 0, 0, 0, 1, false, null), status["OK"]);
        }

        /// <summary>The Job Stats tab's grid and chart, from the history and from the hourly stats.  Cancelled executions are included in the fail count.</summary>
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void JobStatsIncludeCancelledCount(bool elastic)
        {
            var prefix = elastic ? "dbo.ElasticJobStats" : "dbo.JobStats";
            var runs = TwoInstances + (elastic ? ElasticRuns : JobsWithHistory + FailedAndCancelledRuns) + $@"
DECLARE @From DATETIME2(2) = DATEADD(hh,DATEDIFF(hh,0,GETUTCDATE())-3,0), @To DATETIME2(2) = DATEADD(hh,DATEDIFF(hh,0,GETUTCDATE())+1,0)
DECLARE @StatsJob UNIQUEIDENTIFIER = (SELECT job_id FROM {(elastic ? "dbo.ElasticJobs" : "dbo.Jobs")} WHERE InstanceID = @Alert), @Grouping INT
";
            (int Failed, int Cancelled) Total(string sql)
            {
                int failed = 0, cancelled = 0;
                RunAndRollback(runs + sql, cmd =>
                {
                    using var rdr = cmd.ExecuteReader();
                    while (rdr.Read())
                    {
                        failed += Convert.ToInt32(rdr["FailedCount"]);
                        cancelled += Convert.ToInt32(rdr["CancelledCount"]);
                    }
                });
                return (failed, cancelled);
            }

            foreach (var step in new[] { 0, 1 })
            {
                foreach (var use60Min in new[] { 0, 1 })
                {
                    Assert.AreEqual((2, 1), Total($"EXEC {prefix}Summary_Get @InstanceID = @Alert, @JobID = @StatsJob, @StepID = {step}, @FromDate = @From, @ToDate = @To, @Use60MIN = {use60Min}"),
                        $"Summary, step {step}, @Use60MIN = {use60Min}");
                }
                foreach (var grouping in new[] { 0, 60 })
                {
                    Assert.AreEqual((2, 1), Total($"SET @Grouping = {grouping}\nEXEC {prefix}_Get @InstanceID = @Alert, @JobID = @StatsJob, @StepID = {step}, @FromDate = @From, @ToDate = @To, @DateGroupingMin = @Grouping OUT"),
                        $"Chart, step {step}, grouped by {grouping} mins");
                }
            }
        }

        /// <summary>
        /// The upgrade populates what's stored without cancelled executions from the history - the same as collecting it would have.  A failure
        /// that's older than the history is kept as a failure.
        /// </summary>
        [TestMethod]
        public void UpgradePopulatesFailuresExcludingCancelled()
        {
            const string start = "IF NOT EXISTS(SELECT 1 FROM dbo.Settings WHERE SettingName = 'JobsExCancelledPopulated')";
            var postDeploy = File.ReadAllText(Path.Combine(MessageAuthorizationTests.FindRepositoryRoot(), "DBADashDB", "Script.PostDeployment1.sql")).Replace("\r\n", "\n");
            var from = postDeploy.IndexOf(start, StringComparison.Ordinal);
            Assert.IsTrue(from > 0, "Upgrade script not found");
            var upgrade = postDeploy[from..(postDeploy.IndexOf("\nEND\n", from, StringComparison.Ordinal) + 5)];

            const string upgraded = @"
DELETE dbo.Settings WHERE SettingName = 'JobsExCancelledPopulated'
UPDATE dbo.Jobs SET LastFailedExCancelled = NULL, StepLastFailedExCancelled = NULL
UPDATE dbo.JobStats_60MIN SET CancelledCount = NULL
UPDATE dbo.ElasticJobs SET LastFailedExCancelled = NULL, StepLastFailedExCancelled = NULL
UPDATE dbo.ElasticJobStats_60MIN SET CancelledCount = NULL
";
            foreach (var (runs, view) in new[] { (JobsWithHistory + FailedAndCancelledRuns, "dbo.AgentJobStatus"), (ElasticRuns, "dbo.ElasticJobStatus") })
            {
                var status = GetJobStatus(TwoInstances + JobThresholds(true) + runs + upgraded + upgrade, view);
                AssertStatus(new JobStatus("Alert", 1, 1, 1, 1, 1, 1, true, 30), status["Alert"]);
                AssertStatus(new JobStatus("OK", 4, 0, 0, 0, 0, 1, false, null), status["OK"]);
            }

            var old = GetJobStatus(TwoInstances + JobsWithHistory + JobThresholds(true) + "UPDATE dbo.Jobs SET LastFailed = DATEADD(d,-20,GETUTCDATE()) WHERE InstanceID = @Alert" + upgraded + upgrade);
            Assert.IsTrue(old["Alert"].IsLastFail);
            Assert.IsFalse(old["OK"].IsLastFail);
        }

        /// <summary>A job that hasn't succeeded, and has only been cancelled, isn't described as failing in the daily report if they're ignored</summary>
        [TestMethod]
        public void DailyReportDescribesJobsWithoutAFailure()
        {
            var details = new Dictionary<string, string>();
            RunAndRollback(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 10, 3),
                    new("@OK", "Backup job", 200, 1), new("@OK", "Backup job", 10, 3), new("@OK", "Backup job", 10, 0, 1)) + @"
DELETE dbo.AgentJobThresholds
EXEC dbo.AgentJobThresholds_Upd @InstanceId = -1, @job_id = '00000000-0000-0000-0000-000000000000', @Inherit = 0,
	@TimeSinceLastSucceededWarning = 60, @TimeSinceLastSucceededCritical = 120, @LastFailIsCritical = 1, @LastFailIsWarning = 0, @IgnoreCancelled = 1
UPDATE dbo.Jobs SET LastSucceeded = '20200101' WHERE InstanceID = @Alert
DECLARE @IDs VARCHAR(MAX) = CONCAT(@Alert,',',@OK)
EXEC dbo.DailyReport_Issues_Get @InstanceIDs = @IDs", cmd =>
            {
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    if ((string)rdr["CheckGroup"] == "Agent jobs") details.Add((string)rdr["Instance"], (string)rdr["Detail"]);
                }
            });
            Assert.AreEqual("last succeeded 2020-01-01 00:00 UTC", details["Alert"]);
            StringAssert.Matches(details["OK"], new System.Text.RegularExpressions.Regex(@"^last succeeded [\d\-]{10} \d\d:\d\d UTC, step last failed [\d\-]{10} \d\d:\d\d UTC$"));
        }

        /// <summary>The fail counts leave out cancelled executions but the history messages don't, so the AI tool is told which applies</summary>
        [TestMethod]
        public void AIJobStatusIncludesCancelledCounts()
        {
            RunAndRollback(TwoInstances + JobsWithHistory + JobThresholds(true) + FailedAndCancelledRuns + @"
EXEC AI.AgentJobAlerts_Get", cmd =>
            {
                using var rdr = cmd.ExecuteReader();
                Assert.IsTrue(rdr.NextResult());
                Assert.IsTrue(rdr.Read());
                Assert.AreEqual(1, (int)rdr["FailCount24Hrs"]);
                Assert.IsTrue((bool)rdr["IgnoreCancelled"]);
                Assert.AreEqual(1, (int)rdr["CancelledCount24Hrs"]);
                Assert.AreEqual(1, (int)rdr["CancelledCount7Days"]);
            });
        }

        /// <summary>Failed minutes ago can be a minute more, as the clock moves on</summary>
        private static void AssertStatus(JobStatus expected, JobStatus actual)
        {
            if (actual.FailedMinsAgo == expected.FailedMinsAgo + 1) actual = actual with { FailedMinsAgo = expected.FailedMinsAgo };
            Assert.AreEqual(expected, actual);
        }
    }
}
