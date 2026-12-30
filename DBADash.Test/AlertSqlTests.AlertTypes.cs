using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.Test
{
    /*
     * A test per alert type: data for an instance that should alert ('Alert') and one that shouldn't ('OK' plus any
     * type specific near misses), then the instances left with an active alert.  DriveSpace, Backup and the Azure space
     * alerts are covered by the RuleID tests.
     */
    public partial class AlertSqlTests
    {
        /// <summary>Two instances - @Alert and @OK - with the defaults collection would give a healthy instance</summary>
        private const string TwoInstances = @"
DECLARE @Alert INT, @OK INT
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition,UTCOffset,scheduler_count,IsAgentRunning,sqlserver_start_time,DBMailStatus)
VALUES(N'Alert',N'Alert',1,1,3,0,4,1,DATEADD(d,-2,GETUTCDATE()),N'STARTED')
SET @Alert = SCOPE_IDENTITY()
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition,UTCOffset,scheduler_count,IsAgentRunning,sqlserver_start_time,DBMailStatus)
VALUES(N'OK',N'OK',1,1,3,0,4,1,DATEADD(d,-2,GETUTCDATE()),N'STARTED')
SET @OK = SCOPE_IDENTITY()
";

        /// <summary>Instances with an active (unresolved) alert of @Type</summary>
        private const string ActiveAlerts = @"
SELECT I.ConnectionID, AA.AlertKey, AA.LastMessage, AA.GroupID
FROM Alert.ActiveAlerts AA
JOIN dbo.Instances I ON I.InstanceID = AA.InstanceID
WHERE AA.AlertType = @Type
AND AA.IsResolved = 0
ORDER BY I.ConnectionID, AA.AlertKey";

        private sealed record ActiveAlert(string ConnectionID, string AlertKey, string Message, int GroupID);

        private static List<ActiveAlert> GetActiveAlerts(string sql)
        {
            var alerts = new List<ActiveAlert>();
            RunAndRollback(sql + ActiveAlerts, cmd =>
            {
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    alerts.Add(new ActiveAlert((string)rdr["ConnectionID"], (string)rdr["AlertKey"], (string)rdr["LastMessage"], (int)rdr["GroupID"]));
                }
            });
            return alerts;
        }

        private static List<ActiveAlert> AssertAlerted(string sql, params string[] expectedConnectionIDs)
        {
            var alerts = GetActiveAlerts(sql);
            CollectionAssert.AreEquivalent(expectedConnectionIDs, alerts.Select(a => a.ConnectionID).ToList(),
                "Active alerts:\n" + string.Join("\n", alerts.Select(a => $"{a.ConnectionID} {a.AlertKey}: {a.Message}")));
            return alerts;
        }

        private static string Rule(string type, string alertKey, decimal? threshold = null, int? evaluationPeriodMins = null, string? details = null, int groupID = 0) =>
            $"INSERT INTO Alert.Rules(Type,AlertKey,Priority,ApplyToTagID,Threshold,EvaluationPeriodMins,IsActive,Details,GroupID) VALUES('{type}',N'{alertKey}',20,-1,{(threshold?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")},{(evaluationPeriodMins?.ToString() ?? "NULL")},1,{(details == null ? "NULL" : "N'" + details.Replace("'", "''") + "'")},{groupID})\n";

        [TestMethod]
        public void OfflineAlertWaitsForEvaluationPeriod()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='OFFLINE', @Recent INT
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary) VALUES(N'Recent',N'Recent',1,1)
SET @Recent = SCOPE_IDENTITY()
INSERT INTO dbo.OfflineInstances(InstanceID,FirstFail,LastFail,IsCurrent,FailCount)
VALUES(@Alert,DATEADD(mi,-30,SYSUTCDATETIME()),SYSUTCDATETIME(),1,30),
	(@OK,DATEADD(mi,-90,SYSUTCDATETIME()),DATEADD(mi,-60,SYSUTCDATETIME()),0,30), /* Back online */
	(@Recent,DATEADD(mi,-2,SYSUTCDATETIME()),SYSUTCDATETIME(),1,2) /* Not offline for long enough yet */
" + Rule("OFFLINE", "Offline", evaluationPeriodMins: 10) + @"
EXEC Alert.OfflineAlert_Upd", "Alert");
        }

        /// <summary>
        /// The service restarted, or another agent took over, so a new incident continued from the last one.  It's counted from the first, or the alert would be
        /// resolved while the instance is still offline.
        /// </summary>
        [TestMethod]
        public void OfflineAlertCountsContinuedIncidents()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='OFFLINE', @Now DATETIME2=SYSUTCDATETIME()
INSERT INTO dbo.OfflineInstances(InstanceID,FirstFail,LastFail,ClosedDate,IsCurrent,FailCount)
VALUES(@Alert,DATEADD(mi,-30,@Now),DATEADD(mi,-20,@Now),DATEADD(mi,-18,@Now),0,30),
	(@Alert,DATEADD(mi,-18,@Now),DATEADD(mi,-5,@Now),DATEADD(mi,-3,@Now),0,30),
	(@Alert,DATEADD(mi,-3,@Now),@Now,NULL,1,2),
	(@OK,DATEADD(mi,-90,@Now),DATEADD(mi,-60,@Now),DATEADD(mi,-3,@Now),0,30), /* It could have been online for most of the hour */
	(@OK,DATEADD(mi,-3,@Now),@Now,NULL,1,2)
" + Rule("OFFLINE", "Offline", evaluationPeriodMins: 25) + @"
EXEC Alert.OfflineAlert_Upd", "Alert");
        }

        [TestMethod]
        public void RestartAlertForRecentRestart()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='RESTART'
UPDATE dbo.Instances SET sqlserver_start_time = DATEADD(mi,-5,GETUTCDATE()) WHERE InstanceID = @Alert
" + Rule("RESTART", "Restart") + @"
EXEC Alert.RestartAlert_Upd", "Alert");
        }

        /// <summary>
        /// While the server's event logs haven't been read, the alert is held until SQL Server has been running for the rule's wait (default 5 minutes), so that the
        /// notification says why.  A wait as long as the evaluation period is cut to half of it, or there'd be no alert.
        /// </summary>
        [TestMethod]
        [DataRow(null, 3, false, false, DisplayName = "Held")]
        [DataRow(null, 3, true, true, DisplayName = "CauseKnown")]
        [DataRow(0, 1, false, true, DisplayName = "NoWait")]
        [DataRow(null, 6, false, true, DisplayName = "WaitedLongEnough")]
        [DataRow(60, 6, false, true, DisplayName = "WaitLongerThanEvaluationPeriod")]
        public void RestartAlertWaitsForCause(int? waitForCauseMins, int minutesAgo, bool isRead, bool isAlerted)
        {
            var alerts = AssertAlerted(TwoInstances + $@"
DECLARE @Type VARCHAR(50)='RESTART', @Start DATETIME2(0)=DATEADD(mi,-{minutesAgo},GETUTCDATE())
UPDATE dbo.Instances SET sqlserver_start_time = @Start WHERE InstanceID = @Alert
INSERT INTO dbo.InstanceRestarts(InstanceID,ChangedAfter,ChangedBefore,PreviousStartTimeUtc,StartTimeUtc)
VALUES(@Alert,DATEADD(s,-90,@Start),DATEADD(s,30,@Start),DATEADD(d,-2,@Start),@Start)
INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES(@Alert,'RestartEvents',SYSUTCDATETIME())
INSERT INTO dbo.RestartEvents(InstanceID,EventTime,EventHash,EventName,EventID) VALUES(@Alert,DATEADD(s,-10,@Start),0x01,N'Application log',17148)
{(isRead ? "INSERT INTO dbo.RestartEvents(InstanceID,EventTime,EventHash,EventName) VALUES(@Alert,@Start,0x02,N'Logs read')" : "")}
" + Rule("RESTART", "Restart", details: waitForCauseMins == null ? null : $@"{{""WaitForCauseMins"":{waitForCauseMins}}}") + @"
EXEC Alert.RestartAlert_Upd", isAlerted ? ["Alert"] : []);
            if (isAlerted) Assert.AreEqual("Instance restarted within the last 10mins.  Reason: " + (isRead ? "The SQL Server service was stopped or restarted." : "Waiting for the server's event logs."), alerts[0].Message);
        }

        /// <summary>SQL Server restarted again while the alert was active.  Holding it for the cause would resolve it, then raise it again.</summary>
        [TestMethod]
        public void ActiveRestartAlertIsNotHeld()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='RESTART', @Start DATETIME2(0)=DATEADD(mi,-1,GETUTCDATE())
UPDATE dbo.Instances SET sqlserver_start_time = DATEADD(mi,-6,GETUTCDATE()) WHERE InstanceID = @Alert
" + Rule("RESTART", "Restart") + @"
EXEC Alert.RestartAlert_Upd
UPDATE dbo.Instances SET sqlserver_start_time = @Start WHERE InstanceID = @Alert
INSERT INTO dbo.InstanceRestarts(InstanceID,ChangedAfter,ChangedBefore,PreviousStartTimeUtc,StartTimeUtc)
VALUES(@Alert,DATEADD(s,-90,@Start),DATEADD(s,30,@Start),DATEADD(mi,-5,@Start),@Start)
INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES(@Alert,'RestartEvents',SYSUTCDATETIME())
EXEC Alert.RestartAlert_Upd", "Alert");
            Assert.AreEqual("Instance restarted within the last 10mins.  Reason: Waiting for the server's event logs.", alerts[0].Message);
        }

        [TestMethod]
        public void CPUAlertAboveThreshold()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='CPU'
/* Alert at 95% total CPU, OK at 20% */
INSERT INTO dbo.CPU(InstanceID,EventTime,SQLProcessCPU,SystemIdleCPU)
SELECT I.InstanceID, DATEADD(mi,-M.Mins,SYSUTCDATETIME()), 50, CASE WHEN I.InstanceID = @Alert THEN 5 ELSE 80 END
FROM (VALUES(@Alert),(@OK)) I(InstanceID)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("CPU", "CPU", threshold: 90, evaluationPeriodMins: 5) + @"
EXEC Alert.CPUAlert_Upd", "Alert");
        }

        /// <summary>
        /// A day long evaluation period sees data from hours ago - past the old 60 minute cap - but not data from before the period.
        /// Both instances have high CPU: Alert two hours ago, OK 25 hours ago.
        /// </summary>
        [TestMethod]
        public void CPUAlertOverADay()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='CPU'
INSERT INTO dbo.CPU(InstanceID,EventTime,SQLProcessCPU,SystemIdleCPU)
SELECT I.InstanceID, DATEADD(mi,-I.Mins-M.Mins,SYSUTCDATETIME()), 50, 5
FROM (VALUES(@Alert,120),(@OK,1500)) I(InstanceID,Mins)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("CPU", "CPU", threshold: 90, evaluationPeriodMins: 1440) + @"
EXEC Alert.CPUAlert_Upd", "Alert");
        }

        [TestMethod]
        public void AgentNotRunningAlertExcludesExpress()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='AgentNotRunning'
UPDATE dbo.Instances SET IsAgentRunning = 0 WHERE InstanceID = @Alert
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition,IsAgentRunning) VALUES(N'Express',N'Express',1,1,4,0) /* No agent on Express */
" + Rule("AgentNotRunning", "AgentNotRunning") + @"
EXEC Alert.AgentNotRunningAlert_Upd", "Alert");
        }

        private const string FailoverClusters = @"
DECLARE @Three INT, @Single INT
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition) VALUES(N'Three',N'Three',1,1,3)
SET @Three = SCOPE_IDENTITY()
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition) VALUES(N'Single',N'Single',1,1,3)
SET @Single = SCOPE_IDENTITY()
INSERT INTO dbo.FailoverCluster(InstanceID,SnapshotDate,OwnerNode) VALUES(@Alert,SYSUTCDATETIME(),N'N1'),(@OK,SYSUTCDATETIME(),N'N1'),(@Three,SYSUTCDATETIME(),N'N1'),(@Single,SYSUTCDATETIME(),N'N1')
INSERT INTO dbo.FailoverClusterNodes(InstanceID,NodeName,status,status_description,is_current_owner)
VALUES(@Alert,N'N1',0,'up',1),(@Alert,N'N2',1,'down',0), /* Nothing to fail over to */
	(@OK,N'N1',0,'up',1),(@OK,N'N2',0,'up',0),
	(@Three,N'N1',0,'up',1),(@Three,N'N2',1,'down',0),(@Three,N'N3',0,'up',0), /* Can still fail over */
	(@Single,N'N1',0,'up',1) /* Nothing wrong with the node */
";

        [TestMethod]
        public void FCINodeStatusAlertForNodesNotUp()
        {
            var alerts = AssertAlerted(TwoInstances + FailoverClusters + @"
DECLARE @Type VARCHAR(50)='FCINodeStatus'
" + Rule("FCINodeStatus", "FCINodeStatus") + @"
EXEC Alert.FCINodeStatusAlert_Upd", "Alert", "Three");
            StringAssert.Contains(alerts[0].Message, "No node is available to fail over to: N2 is down");
        }

        [TestMethod]
        public void FCIFailoverAlertForRecentFailover()
        {
            var alerts = AssertAlerted(TwoInstances + FailoverClusters + @"
DECLARE @Type VARCHAR(50)='FCIFailover'
INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES(@Alert,N'N2',N'N1',DATEADD(mi,-21,SYSUTCDATETIME()),DATEADD(mi,-20,SYSUTCDATETIME()),'20261220 10:00'),
	(@Alert,N'N1',N'N2',DATEADD(mi,-41,SYSUTCDATETIME()),DATEADD(mi,-40,SYSUTCDATETIME()),NULL),
	(@OK,N'N1',N'N1',DATEADD(mi,-21,SYSUTCDATETIME()),DATEADD(mi,-20,SYSUTCDATETIME()),NULL), /* Restart on the same node */
	(@Three,N'N2',N'N1',DATEADD(mi,-121,SYSUTCDATETIME()),DATEADD(mi,-120,SYSUTCDATETIME()),NULL) /* Before the evaluation period */
INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Message)
VALUES(@Alert,DATEADD(s,-1230,SYSUTCDATETIME()),0x01,N'info_message',N'N2',N'Failure detected, SQL Server is down')
" + Rule("FCIFailover", "FCIFailover", evaluationPeriodMins: 60) + @"
EXEC Alert.FCIFailoverAlert_Upd", "Alert");
            Assert.AreEqual("Failed over from N2 to N1.  SQL Server started at 2026-12-20 10:00:00 UTC.  Reason: SQL Server is down.  2 failovers in the last 60 mins.", alerts[0].Message);
        }

        /// <summary>
        /// While the previous node's event logs haven't been read, the alert is held for the rule's wait (default 10 minutes) so that the notification says why.
        /// 0 alerts straight away, saying the cause could change.
        /// </summary>
        [TestMethod]
        [DataRow(null, 3, false, DisplayName = "Held")]
        [DataRow(0, 3, true, DisplayName = "NoWait")]
        [DataRow(null, 15, true, DisplayName = "WaitedLongEnough")]
        public void FCIFailoverAlertWaitsForCause(int? waitForCauseMins, int minutesAgo, bool isAlerted)
        {
            var alerts = AssertAlerted(TwoInstances + FailoverClusters + $@"
DECLARE @Type VARCHAR(50)='FCIFailover'
INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES(@Alert,N'N1',N'N2',DATEADD(mi,-{minutesAgo + 1},SYSUTCDATETIME()),DATEADD(mi,-{minutesAgo},SYSUTCDATETIME()),DATEADD(s,-30,DATEADD(mi,-{minutesAgo},SYSUTCDATETIME())))
INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES(@Alert,'FailoverClusterNodeEvents',SYSUTCDATETIME())
" + Rule("FCIFailover", "FCIFailover", evaluationPeriodMins: 60, details: waitForCauseMins == null ? null : $@"{{""WaitForCauseMins"":{waitForCauseMins}}}") + @"
EXEC Alert.FCIFailoverAlert_Upd", isAlerted ? ["Alert"] : []);
            if (isAlerted) StringAssert.Contains(alerts[0].Message, "Waiting for N1's event logs, which could change this");
        }

        /// <summary>The higher priority rule doesn't apply any more, but the one with the longer evaluation period still does</summary>
        [TestMethod]
        public void FCIFailoverAlertUsesRuleWithLongerEvaluationPeriod()
        {
            var alerts = AssertAlerted(TwoInstances + FailoverClusters + @"
DECLARE @Type VARCHAR(50)='FCIFailover'
INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore)
VALUES(@Alert,N'N2',N'N1',DATEADD(mi,-91,SYSUTCDATETIME()),DATEADD(mi,-90,SYSUTCDATETIME())),
	(@Alert,N'N1',N'N2',DATEADD(mi,-101,SYSUTCDATETIME()),DATEADD(mi,-100,SYSUTCDATETIME())),
	(@OK,N'N2',N'N1',DATEADD(mi,-131,SYSUTCDATETIME()),DATEADD(mi,-130,SYSUTCDATETIME())) /* Before both */
" + Rule("FCIFailover", "FCIFailover", evaluationPeriodMins: 60) + Rule("FCIFailover", "FCIFailover", evaluationPeriodMins: 120) + @"
UPDATE Alert.Rules SET Priority = 30 WHERE Type = @Type AND EvaluationPeriodMins = 120
EXEC Alert.FCIFailoverAlert_Upd", "Alert");
            StringAssert.Contains(alerts[0].Message, "in the last 120 mins");
        }

        /// <summary>A warning is a priority lower than the rule, which can't go below the lowest priority there is</summary>
        [TestMethod]
        public void FCINodeStatusAlertAtLowestPriority()
        {
            AssertAlerted(TwoInstances + FailoverClusters + @"
DECLARE @Type VARCHAR(50)='FCINodeStatus'
" + Rule("FCINodeStatus", "FCINodeStatus") + @"
UPDATE Alert.Rules SET Priority = 41 WHERE Type = @Type
EXEC Alert.FCINodeStatusAlert_Upd", "Alert", "Three");
        }

        private const string FailedJobs = @"
DECLARE @Type VARCHAR(50)='AgentJob'
INSERT INTO dbo.Jobs(InstanceID,job_id,name,enabled,category,IsActive,LastSucceeded,LastFailed)
VALUES(@Alert,NEWID(),N'Backup job',1,N'Database Maintenance',1,DATEADD(d,-1,SYSUTCDATETIME()),DATEADD(mi,-10,SYSUTCDATETIME())),
	(@Alert,NEWID(),N'Noisy job',1,N'Database Maintenance',1,NULL,DATEADD(mi,-10,SYSUTCDATETIME())), /* Excluded by the rule */
	(@Alert,NEWID(),N'Old failure',1,N'Database Maintenance',1,NULL,DATEADD(mi,-90,SYSUTCDATETIME())), /* Failed more than an hour ago */
	(@OK,NEWID(),N'Backup job',1,N'Database Maintenance',1,DATEADD(mi,-5,SYSUTCDATETIME()),DATEADD(mi,-10,SYSUTCDATETIME())) /* Succeeded since */
";

        [TestMethod]
        public void AgentJobAlertForFailedJobs()
        {
            var alerts = AssertAlerted(TwoInstances + FailedJobs
                + Rule("AgentJob", "AgentJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.AgentJobAlert_Upd", "Alert");
            Assert.AreEqual("Job:Backup job", alerts[0].AlertKey);
        }

        /// <summary>
        /// Elastic jobs on @Alert (the agent's job database): one that failed against two of three databases, one excluded by the rule and one
        /// that failed over an hour ago.  The job of the same name on @OK has succeeded since it failed.
        /// </summary>
        private const string FailedElasticJobs = @"
DECLARE @Type VARCHAR(50)='ElasticJob'
DECLARE @Job UNIQUEIDENTIFIER = NEWID(), @Exec UNIQUEIDENTIFIER = NEWID(), @Failed DATETIME2(2) = DATEADD(mi,-10,SYSUTCDATETIME())
INSERT INTO dbo.ElasticJobs(InstanceID,job_id,job_name,enabled,IsActive,SnapshotCreatedDate,SnapshotUpdatedDate,LastSucceeded,LastFailed)
VALUES(@Alert,@Job,N'Purge',1,1,SYSUTCDATETIME(),SYSUTCDATETIME(),DATEADD(d,-1,SYSUTCDATETIME()),@Failed),
	(@Alert,NEWID(),N'Noisy job',1,1,SYSUTCDATETIME(),SYSUTCDATETIME(),NULL,@Failed), /* Excluded by the rule */
	(@Alert,NEWID(),N'Old failure',1,1,SYSUTCDATETIME(),SYSUTCDATETIME(),NULL,DATEADD(mi,-90,SYSUTCDATETIME())), /* Failed more than an hour ago */
	(@OK,NEWID(),N'Purge',1,1,SYSUTCDATETIME(),SYSUTCDATETIME(),DATEADD(mi,-5,SYSUTCDATETIME()),@Failed) /* Succeeded since */
INSERT INTO dbo.ElasticJobExecutions(InstanceID,create_time,job_execution_id,step_id,TargetKey,job_id,is_active,lifecycle,start_time,end_time,target_type,target_database_name)
VALUES(@Alert,DATEADD(mi,-20,@Failed),@Exec,0,0x01,@Job,0,N'Failed',DATEADD(mi,-20,@Failed),@Failed,NULL,NULL),
	(@Alert,DATEADD(mi,-20,@Failed),@Exec,1,0x02,@Job,0,N'Failed',DATEADD(mi,-20,@Failed),@Failed,N'SqlDatabase',N'db1'),
	(@Alert,DATEADD(mi,-20,@Failed),@Exec,1,0x03,@Job,0,N'TimedOut',DATEADD(mi,-20,@Failed),@Failed,N'SqlDatabase',N'db2'),
	(@Alert,DATEADD(mi,-20,@Failed),@Exec,1,0x04,@Job,0,N'Succeeded',DATEADD(mi,-20,@Failed),@Failed,N'SqlDatabase',N'db3')
";

        [TestMethod]
        public void ElasticJobAlertForFailedJobs()
        {
            var alerts = AssertAlerted(TwoInstances + FailedElasticJobs
                + Rule("ElasticJob", "ElasticJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.ElasticJobAlert_Upd", "Alert");
            Assert.AreEqual("ElasticJob:Purge", alerts[0].AlertKey);
            Assert.AreEqual("Purge elastic job failed against db1, db2", alerts[0].Message);
        }

        /// <summary>A job deleted and created again with the same name leaves the deleted one behind, inactive - it mustn't resolve the alert</summary>
        [TestMethod]
        public void ElasticJobAlertNotResolvedByDeletedJobOfTheSameName()
        {
            AssertAlerted(TwoInstances + FailedElasticJobs + @"
INSERT INTO dbo.ElasticJobs(InstanceID,job_id,job_name,enabled,IsActive,SnapshotCreatedDate,SnapshotUpdatedDate,LastSucceeded,LastFailed)
VALUES(@Alert,NEWID(),N'Purge',1,0,SYSUTCDATETIME(),SYSUTCDATETIME(),SYSUTCDATETIME(),NULL)
" + Rule("ElasticJob", "ElasticJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.ElasticJobAlert_Upd
EXEC Alert.ElasticJobAlert_Upd", "Alert");
        }

        [TestMethod]
        public void ElasticJobAlertListsFiveTargetsThenACount()
        {
            var alerts = AssertAlerted(TwoInstances + FailedElasticJobs + @"
INSERT INTO dbo.ElasticJobExecutions(InstanceID,create_time,job_execution_id,step_id,TargetKey,job_id,is_active,lifecycle,start_time,end_time,target_type,target_database_name)
SELECT @Alert,DATEADD(mi,-20,@Failed),@Exec,1,CAST(10 + N.N AS BINARY(16)),@Job,0,N'Failed',DATEADD(mi,-20,@Failed),@Failed,N'SqlDatabase',CONCAT(N'db', 3 + N.N)
FROM (VALUES(1),(2),(3),(4),(5)) N(N) /* db4..db8 */
" + Rule("ElasticJob", "ElasticJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.ElasticJobAlert_Upd", "Alert");
            Assert.AreEqual("Purge elastic job failed against db1, db2, db4, db5, db6 and 2 others", alerts[0].Message);
        }

        /// <summary>
        /// The targets are those of the execution that failed last - created 3 days ago and only now complete.  Not those of an execution
        /// created since that failed earlier.
        /// </summary>
        [TestMethod]
        public void ElasticJobAlertListsTheTargetsOfALongRunningExecution()
        {
            var alerts = AssertAlerted(TwoInstances + FailedElasticJobs + @"
DECLARE @LongJob UNIQUEIDENTIFIER = NEWID(), @Long UNIQUEIDENTIFIER = NEWID(), @Short UNIQUEIDENTIFIER = NEWID(), @Created DATETIME2(2) = DATEADD(d,-3,@Failed)
INSERT INTO dbo.ElasticJobs(InstanceID,job_id,job_name,enabled,IsActive,SnapshotCreatedDate,SnapshotUpdatedDate,LastSucceeded,LastFailed)
VALUES(@Alert,@LongJob,N'Rebuild',1,1,SYSUTCDATETIME(),SYSUTCDATETIME(),NULL,@Failed)
INSERT INTO dbo.ElasticJobExecutions(InstanceID,create_time,job_execution_id,step_id,TargetKey,job_id,is_active,lifecycle,start_time,end_time,target_type,target_database_name)
VALUES(@Alert,@Created,@Long,0,0x21,@LongJob,0,N'Failed',@Created,@Failed,NULL,NULL),
	(@Alert,@Created,@Long,1,0x22,@LongJob,0,N'Failed',@Created,@Failed,N'SqlDatabase',N'bigdb'),
	(@Alert,DATEADD(hh,-3,@Failed),@Short,0,0x23,@LongJob,0,N'Failed',DATEADD(hh,-3,@Failed),DATEADD(hh,-2,@Failed),NULL,NULL),
	(@Alert,DATEADD(hh,-3,@Failed),@Short,1,0x24,@LongJob,0,N'Failed',DATEADD(hh,-3,@Failed),DATEADD(hh,-2,@Failed),N'SqlDatabase',N'smalldb')
" + Rule("ElasticJob", "ElasticJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.ElasticJobAlert_Upd", "Alert", "Alert");
            Assert.AreEqual("Rebuild elastic job failed against bigdb", alerts.Single(a => a.AlertKey == "ElasticJob:Rebuild").Message);
        }

        [TestMethod]
        public void ElasticJobAlertResolvesWhenJobSucceeds()
        {
            AssertAlerted(TwoInstances + FailedElasticJobs
                + Rule("ElasticJob", "ElasticJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.ElasticJobAlert_Upd
UPDATE dbo.ElasticJobs SET LastSucceeded = SYSUTCDATETIME() WHERE InstanceID = @Alert AND job_name = N'Purge'
EXEC Alert.ElasticJobAlert_Upd");
        }

        [TestMethod]
        public void AgentJobAlertResolvesWhenJobSucceeds()
        {
            AssertAlerted(TwoInstances + FailedJobs
                + Rule("AgentJob", "AgentJob", details: @"{""ExcludeJobName"":""Noisy%""}") + @"
EXEC Alert.AgentJobAlert_Upd
UPDATE dbo.Jobs SET LastSucceeded = SYSUTCDATETIME() WHERE InstanceID = @Alert AND name = N'Backup job'
EXEC Alert.AgentJobAlert_Upd");
        }

        /// <summary>
        /// LastFailed is when the failed execution started.  The jobs on @Alert ran for 26 and 102 hours and failed 10 minutes ago.  The ones on
        /// @OK started at the same time but failed over an hour ago.  Running the proc again doesn't report the same failures twice.
        /// run_duration is HHMMSS, where the hours aren't limited to 24 or to two digits.
        /// </summary>
        [TestMethod]
        public void AgentJobAlertForLongRunningJob()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='AgentJob', @History dbo.JobHistory, @SnapshotDate DATETIME2(2) = SYSUTCDATETIME()
DECLARE @Runs TABLE(InstanceID INT, instance_id INT, job_id UNIQUEIDENTIFIER DEFAULT NEWID(), name NVARCHAR(128), Started DATETIME, run_duration INT)
INSERT INTO @Runs(InstanceID,instance_id,name,Started,run_duration)
VALUES(@Alert,1,N'26 hours',DATEADD(mi,-(26*60+10),GETUTCDATE()),260000),
	(@Alert,2,N'102 hours',DATEADD(mi,-(102*60+10),GETUTCDATE()),1020000),
	(@OK,1,N'24 hours',DATEADD(mi,-(26*60+10),GETUTCDATE()),240000),
	(@OK,2,N'100 hours',DATEADD(mi,-(102*60+10),GETUTCDATE()),1000000)
INSERT INTO dbo.Jobs(InstanceID,job_id,name,enabled,category,IsActive)
SELECT InstanceID,job_id,name,1,N'Database Maintenance',1 FROM @Runs

INSERT INTO @History(instance_id,job_id,step_id,step_name,run_status,run_date,run_time,run_duration,retries_attempted)
SELECT instance_id,job_id,0,N'(Job outcome)',0,CONVERT(INT,CONVERT(CHAR(8),Started,112)),CONVERT(INT,REPLACE(CONVERT(CHAR(8),Started,108),':','')),run_duration,0
FROM @Runs WHERE InstanceID = @Alert
EXEC dbo.JobHistory_Upd @InstanceID = @Alert, @JobHistory = @History, @SnapshotDate = @SnapshotDate
DELETE @History
INSERT INTO @History(instance_id,job_id,step_id,step_name,run_status,run_date,run_time,run_duration,retries_attempted)
SELECT instance_id,job_id,0,N'(Job outcome)',0,CONVERT(INT,CONVERT(CHAR(8),Started,112)),CONVERT(INT,REPLACE(CONVERT(CHAR(8),Started,108),':','')),run_duration,0
FROM @Runs WHERE InstanceID = @OK
EXEC dbo.JobHistory_Upd @InstanceID = @OK, @JobHistory = @History, @SnapshotDate = @SnapshotDate
" + Rule("AgentJob", "AgentJob") + @"
EXEC Alert.AgentJobAlert_Upd
EXEC Alert.AgentJobAlert_Upd
IF EXISTS(SELECT 1 FROM Alert.ActiveAlerts WHERE AlertType = @Type AND UpdateCount > 0) THROW 50000,'The same failure was reported twice',1;", "Alert", "Alert");
            CollectionAssert.AreEquivalent(new[] { "Job:26 hours", "Job:102 hours" }, alerts.Select(a => a.AlertKey).ToList());
        }

        /// <summary>
        /// A row of SQL Agent job history on @Alert or @OK, with its run_status (0 failed, 1 succeeded, 3 cancelled).  Step 0 is the outcome
        /// of the job.  MinsAgo is when it started.
        /// </summary>
        private sealed record JobRun(string Instance, string Job, int MinsAgo, int Status, int Step = 0, int DurationMins = 0);

        /// <summary>Loads job history with dbo.JobHistory_Upd, so LastFailed, LastSucceeded and the stats are set the way a collection sets them</summary>
        private static string JobRuns(params JobRun[] runs) =>
            string.Concat(runs.GroupBy(r => r.Instance).Select(g => $@"
DELETE @Runs
INSERT INTO @Runs(instance_id,job_id,step_id,step_name,run_status,run_date,run_time,run_duration,retries_attempted)
SELECT @RunID + ROW_NUMBER() OVER(ORDER BY R.MinsAgo DESC, R.Step DESC), J.job_id, R.Step, CONCAT(N'Step ', R.Step), R.run_status, CONVERT(INT,CONVERT(CHAR(8),T.RunDate,112)), CONVERT(INT,REPLACE(CONVERT(CHAR(8),T.RunDate,108),':','')), R.DurationMins/60*10000 + R.DurationMins%60*100, 0
FROM (VALUES{string.Join(",", g.Select(r => $"(N'{r.Job}',{r.MinsAgo},{r.Status},{r.Step},{r.DurationMins})"))}) R(Job,MinsAgo,run_status,Step,DurationMins)
CROSS APPLY(SELECT DATEADD(mi,-R.MinsAgo,@RunsNow) AS RunDate) T
JOIN dbo.Jobs J ON J.InstanceID = {g.Key} AND J.name = R.Job
SET @RunID += 100
SET @RunsDate = DATEADD(s,1,@RunsDate)
EXEC dbo.JobHistory_Upd @InstanceID = {g.Key}, @JobHistory = @Runs, @SnapshotDate = @RunsDate
"));

        private const string JobsWithHistory = @"
DECLARE @Type VARCHAR(50)='AgentJob'
DECLARE @Runs dbo.JobHistory, @RunID INT = 0, @RunsNow DATETIME = GETUTCDATE(), @RunsDate DATETIME2(2) = SYSUTCDATETIME()
INSERT INTO dbo.Jobs(InstanceID,job_id,name,enabled,category,IsActive)
VALUES(@Alert,NEWID(),N'Backup job',1,N'Database Maintenance',1),
	(@OK,NEWID(),N'Backup job',1,N'Database Maintenance',1)
";

        private const string IgnoreCancelled = @"{""IgnoreCancelled"":true}";

        /// <summary>A cancelled job is treated as failed, unless the rule ignores cancelled executions</summary>
        [TestMethod]
        [DataRow(null, true)]
        [DataRow(@"{""IgnoreCancelled"":false}", true)]
        [DataRow(IgnoreCancelled, false)]
        public void AgentJobAlertForCancelledJobs(string? details, bool expectCancelledAlert)
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 10, 0), new("@OK", "Backup job", 10, 3))
                + Rule("AgentJob", "AgentJob", details: details) + @"
EXEC Alert.AgentJobAlert_Upd", expectCancelledAlert ? ["Alert", "OK"] : ["Alert"]);
        }

        /// <summary>A failure followed by a cancelled execution before the alerts are next processed still alerts.  One that has succeeded since doesn't.</summary>
        [TestMethod]
        public void AgentJobAlertIgnoringCancelledFindsTheFailureBeforeIt()
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 20, 0), new("@Alert", "Backup job", 10, 3),
                    new("@OK", "Backup job", 20, 0), new("@OK", "Backup job", 15, 1), new("@OK", "Backup job", 10, 3))
                + Rule("AgentJob", "AgentJob", details: IgnoreCancelled) + @"
EXEC Alert.AgentJobAlert_Upd", "Alert");
        }

        /// <summary>
        /// The jobs ran for 2 hours before they failed and have been cancelled since.  The failure is recent on @Alert, which finished 10 minutes
        /// ago.  It's not on @OK, which finished over an hour ago, even though the cancelled execution is.
        /// </summary>
        [TestMethod]
        public void AgentJobAlertIgnoringCancelledForLongRunningJob()
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 130, 0, DurationMins: 120), new("@Alert", "Backup job", 5, 3),
                    new("@OK", "Backup job", 200, 0, DurationMins: 120), new("@OK", "Backup job", 5, 3))
                + Rule("AgentJob", "AgentJob", details: IgnoreCancelled) + @"
EXEC Alert.AgentJobAlert_Upd
EXEC Alert.AgentJobAlert_Upd
IF EXISTS(SELECT 1 FROM Alert.ActiveAlerts WHERE AlertType = @Type AND UpdateCount > 0) THROW 50000,'The same failure was reported twice',1;", "Alert");
        }

        /// <summary>A failure after a cancelled execution that was already seen (and ignored) is new</summary>
        [TestMethod]
        public void AgentJobAlertIgnoringCancelledAlertsForAFailureAfterIt()
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 20, 3), new("@OK", "Backup job", 20, 3))
                + Rule("AgentJob", "AgentJob", details: IgnoreCancelled) + @"
EXEC Alert.AgentJobAlert_Upd" + JobRuns(new("@Alert", "Backup job", 10, 0), new("@OK", "Backup job", 10, 3)) + @"
EXEC Alert.AgentJobAlert_Upd", "Alert");
        }

        /// <summary>
        /// Cancelling a job doesn't resolve the alert for its failure.  Succeeding does, even if it's cancelled again before the alerts are
        /// next processed.
        /// </summary>
        [TestMethod]
        public void AgentJobAlertIgnoringCancelledResolvesOnlyOnSuccess()
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 30, 0), new("@OK", "Backup job", 30, 0))
                + Rule("AgentJob", "AgentJob", details: IgnoreCancelled) + @"
EXEC Alert.AgentJobAlert_Upd
IF (SELECT COUNT(*) FROM Alert.ActiveAlerts WHERE AlertType = @Type AND IsResolved = 0) <> 2 THROW 50000,'Expected both failures to alert',1;"
                + JobRuns(new("@Alert", "Backup job", 10, 3), new("@OK", "Backup job", 20, 1), new("@OK", "Backup job", 10, 3)) + @"
EXEC Alert.AgentJobAlert_Upd", "Alert");
        }

        /// <summary>Turning the option on resolves an alert that was raised for a cancelled execution, but not one for a failure</summary>
        [TestMethod]
        public void AgentJobAlertForCancelledJobResolvesWhenRuleChangedToIgnoreThem()
        {
            AssertAlerted(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 10, 0), new("@OK", "Backup job", 10, 3))
                + Rule("AgentJob", "AgentJob") + @"
EXEC Alert.AgentJobAlert_Upd
IF (SELECT COUNT(*) FROM Alert.ActiveAlerts WHERE AlertType = @Type AND IsResolved = 0) <> 2 THROW 50000,'Expected both jobs to alert',1;
UPDATE Alert.Rules SET Details = N'" + IgnoreCancelled + @"' WHERE Type = @Type
EXEC Alert.AgentJobAlert_Upd", "Alert");
        }

        /// <summary>
        /// A high priority rule that ignores cancelled executions and a low priority one that doesn't, in the same group, share an alert for
        /// the job.  Cancelling the job while its failure is unresolved only matches the low priority rule, which doesn't take the alert over.
        /// It does once the job has succeeded since the failure.
        /// </summary>
        [TestMethod]
        public void AgentJobAlertForFailureKeepsItsRuleWhenCancelled()
        {
            var rules = new Dictionary<string, (int Priority, bool IgnoreCancelled)>();
            RunAndRollback(TwoInstances + JobsWithHistory + JobRuns(new("@Alert", "Backup job", 30, 0), new("@OK", "Backup job", 30, 0))
                + $@"
INSERT INTO Alert.Rules(Type,AlertKey,Priority,ApplyToTagID,IsActive,Details)
VALUES(@Type,N'AgentJob',30,-1,1,N'{{""IgnoreCancelled"":false}}'),
	(@Type,N'AgentJob',10,-1,1,N'{IgnoreCancelled}')
EXEC Alert.AgentJobAlert_Upd
IF (SELECT COUNT(*) FROM Alert.ActiveAlerts WHERE AlertType = @Type AND IsResolved = 0 AND Priority = 10) <> 2 THROW 50000,'Expected both failures to alert with the high priority rule',1;"
                + JobRuns(new("@Alert", "Backup job", 10, 3), new("@OK", "Backup job", 20, 1), new("@OK", "Backup job", 10, 3)) + @"
EXEC Alert.AgentJobAlert_Upd
SELECT I.ConnectionID, AA.Priority, R.Details
FROM Alert.ActiveAlerts AA
JOIN dbo.Instances I ON I.InstanceID = AA.InstanceID
JOIN Alert.Rules R ON R.RuleID = AA.RuleID
WHERE AA.AlertType = @Type
AND AA.IsResolved = 0", cmd =>
            {
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) rules.Add(rdr.GetString(0), (rdr.GetByte(1), rdr.GetString(2) == IgnoreCancelled));
            });
            Assert.AreEqual(2, rules.Count);
            Assert.AreEqual((10, true), rules["Alert"], "The failure isn't resolved");
            Assert.AreEqual((30, false), rules["OK"], "The failure is resolved, so the alert is for the cancelled execution");
        }

        [TestMethod]
        public void FailedLoginsAlertAtThreshold()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='FailedLogins'
INSERT INTO dbo.FailedLogins(InstanceID,LogDate,Uniqueifier)
SELECT @Alert, DATEADD(mi,-N.N,SYSUTCDATETIME()), 0 FROM (VALUES(1),(2),(3),(4),(5)) N(N)
UNION ALL
SELECT @OK, DATEADD(mi,-N.N,SYSUTCDATETIME()), 0 FROM (VALUES(1),(2),(3),(4)) N(N)
UNION ALL
SELECT @OK, DATEADD(mi,-90-N.N,SYSUTCDATETIME()), 0 FROM (VALUES(1),(2),(3),(4)) N(N) /* Outside the evaluation period */
" + Rule("FailedLogins", "FailedLogins", threshold: 5, evaluationPeriodMins: 60) + @"
EXEC Alert.FailedLoginsAlert_Upd", "Alert");
        }

        [TestMethod]
        public void WaitAlertAboveThreshold()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Wait', @WaitTypeID SMALLINT
SELECT @WaitTypeID = WaitTypeID FROM dbo.WaitType WHERE WaitType = N'LCK_M_X'
IF @WaitTypeID IS NULL
BEGIN
	INSERT INTO dbo.WaitType(WaitType) VALUES(N'LCK_M_X')
	SET @WaitTypeID = SCOPE_IDENTITY()
END
/* Snapshots a minute apart: Alert waits 60s per minute (~1000ms/sec), OK waits 100ms per minute */
INSERT INTO dbo.Waits(InstanceID,SnapshotDate,WaitTypeID,waiting_tasks_count,wait_time_ms,signal_wait_time_ms,sample_ms_diff)
SELECT I.InstanceID, CAST(DATEADD(mi,-M.Mins,SYSUTCDATETIME()) AS DATETIME2(2)), @WaitTypeID, 10, I.WaitMs, 0, 60000
FROM (VALUES(@Alert,60000),(@OK,100)) I(InstanceID,WaitMs)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("Wait", "Wait - LCK_M_X", threshold: 500, evaluationPeriodMins: 5, details: @"{""WaitType"":""LCK_M_X"",""IsPerCore"":false}") + @"
EXEC Alert.WaitAlert_Upd", "Alert");
            Assert.AreEqual("Wait - LCK_M_X", alerts[0].AlertKey);
        }

        /// <summary>A day long evaluation period: Alert's waits two hours ago count, OK's 25 hours ago don't.</summary>
        [TestMethod]
        public void WaitAlertOverADay()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Wait', @WaitTypeID SMALLINT
SELECT @WaitTypeID = WaitTypeID FROM dbo.WaitType WHERE WaitType = N'LCK_M_X'
IF @WaitTypeID IS NULL
BEGIN
	INSERT INTO dbo.WaitType(WaitType) VALUES(N'LCK_M_X')
	SET @WaitTypeID = SCOPE_IDENTITY()
END
INSERT INTO dbo.Waits(InstanceID,SnapshotDate,WaitTypeID,waiting_tasks_count,wait_time_ms,signal_wait_time_ms,sample_ms_diff)
SELECT I.InstanceID, CAST(DATEADD(mi,-I.Mins-M.Mins,SYSUTCDATETIME()) AS DATETIME2(2)), @WaitTypeID, 10, 60000, 0, 60000
FROM (VALUES(@Alert,120),(@OK,1500)) I(InstanceID,Mins)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("Wait", "Wait - LCK_M_X", threshold: 500, evaluationPeriodMins: 1440, details: @"{""WaitType"":""LCK_M_X"",""IsPerCore"":false}") + @"
EXEC Alert.WaitAlert_Upd", "Alert");
        }

        [TestMethod]
        public void CounterAlertAboveThreshold()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Counter', @CounterID INT
INSERT INTO dbo.Counters(object_name,counter_name,instance_name,CounterType) VALUES(N'SQLServer:General Statistics',N'User Connections',N'',1)
SET @CounterID = SCOPE_IDENTITY()
INSERT INTO dbo.InstanceCounters(InstanceID,CounterID) VALUES(@Alert,@CounterID),(@OK,@CounterID)
INSERT INTO dbo.PerformanceCounters(InstanceID,CounterID,SnapshotDate,Value)
SELECT I.InstanceID, @CounterID, CAST(DATEADD(mi,-M.Mins,SYSUTCDATETIME()) AS DATETIME2(2)), I.Value
FROM (VALUES(@Alert,500),(@OK,10)) I(InstanceID,Value)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("Counter", "SQLServer:General Statistics\\User Connections", threshold: 100, evaluationPeriodMins: 5,
                details: @"{""ComparisonSymbol"":"">="",""Aggregation"":""Avg"",""Counter"":{""ObjectName"":""SQLServer:General Statistics"",""CounterName"":""User Connections"",""InstanceName"":"""",""ApplyToAllInstances"":false}}") + @"
EXEC Alert.CounterAlert_Upd", "Alert");
        }

        /// <summary>
        /// A day long rule alongside a 5 minute one.  The day long rule sees Alert's values from two hours ago but not OK's from
        /// 25 hours ago, and the 5 minute rule - evaluated in the same statement - sees neither.
        /// </summary>
        [TestMethod]
        public void CounterAlertOverADay()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Counter', @CounterID INT, @ShortCounterID INT
INSERT INTO dbo.Counters(object_name,counter_name,instance_name,CounterType) VALUES(N'SQLServer:General Statistics',N'User Connections',N'',1)
SET @CounterID = SCOPE_IDENTITY()
INSERT INTO dbo.Counters(object_name,counter_name,instance_name,CounterType) VALUES(N'SQLServer:General Statistics',N'Logins/sec',N'',1)
SET @ShortCounterID = SCOPE_IDENTITY()
INSERT INTO dbo.InstanceCounters(InstanceID,CounterID) VALUES(@Alert,@CounterID),(@OK,@CounterID),(@Alert,@ShortCounterID),(@OK,@ShortCounterID)
INSERT INTO dbo.PerformanceCounters(InstanceID,CounterID,SnapshotDate,Value)
SELECT I.InstanceID, C.CounterID, CAST(DATEADD(mi,-I.Mins-M.Mins,SYSUTCDATETIME()) AS DATETIME2(2)), 500
FROM (VALUES(@Alert,120),(@OK,1500)) I(InstanceID,Mins)
CROSS JOIN (VALUES(@CounterID),(@ShortCounterID)) C(CounterID)
CROSS JOIN (VALUES(1),(2),(3)) M(Mins)
" + Rule("Counter", "SQLServer:General Statistics\\User Connections", threshold: 100, evaluationPeriodMins: 1440,
                details: @"{""ComparisonSymbol"":"">="",""Aggregation"":""Avg"",""Counter"":{""ObjectName"":""SQLServer:General Statistics"",""CounterName"":""User Connections"",""InstanceName"":"""",""ApplyToAllInstances"":false}}")
              + Rule("Counter", "SQLServer:General Statistics\\Logins/sec", threshold: 100, evaluationPeriodMins: 5,
                details: @"{""ComparisonSymbol"":"">="",""Aggregation"":""Avg"",""Counter"":{""ObjectName"":""SQLServer:General Statistics"",""CounterName"":""Logins/sec"",""InstanceName"":"""",""ApplyToAllInstances"":false}}") + @"
EXEC Alert.CounterAlert_Upd", "Alert");
            Assert.AreEqual(@"SQLServer:General Statistics\User Connections", alerts[0].AlertKey);
            StringAssert.Contains(alerts[0].Message, "over 1440mins");
        }

        /// <summary>
        /// A rule for all elastic pools.  Each pool has its own counter, registered to the instance the pool belongs to by
        /// dbo.AzureDBCounters_Upd.  Both instances have a pool called Shared, but only Alert's is over the threshold.
        /// </summary>
        [TestMethod]
        public void CounterAlertForAllElasticPools()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Counter'
INSERT INTO dbo.AzureDBElasticPool(InstanceID,elastic_pool_name) VALUES(@Alert,N'Shared'),(@OK,N'Shared'),(@OK,N'Quiet')
INSERT INTO dbo.AzureDBElasticPoolResourceStats(PoolID,start_time,end_time,avg_cpu_percent)
SELECT PoolID, DATEADD(mi,-3,SYSUTCDATETIME()), DATEADD(mi,-2,SYSUTCDATETIME()), CASE WHEN InstanceID = @Alert THEN 95 ELSE 5 END
FROM dbo.AzureDBElasticPool
WHERE InstanceID IN(@Alert,@OK)
EXEC dbo.AzureDBCounters_Upd
" + Rule("Counter", "Pool CPU", threshold: 90, evaluationPeriodMins: 5,
                details: @"{""ComparisonSymbol"":"">="",""Aggregation"":""Max"",""Counter"":{""ObjectName"":""sys.elastic_pool_resource_stats"",""CounterName"":""avg_cpu_percent"",""InstanceName"":"""",""ApplyToAllInstances"":true}}") + @"
EXEC Alert.CounterAlert_Upd", "Alert");
            Assert.AreEqual("Pool CPU{Shared}", alerts[0].AlertKey);
        }

        /// <summary>
        /// Rules are only evaluated for the counters in dbo.InstanceCounters, which keeps a rule for all elastic pools from being evaluated for every pool on every instance.
        /// Imports register each counter they have data for, so OK having data without being registered isn't expected - it's how the test can tell that it was left out.
        /// </summary>
        [TestMethod]
        public void CounterAlertOnlyEvaluatesInstanceCounters()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='Counter', @CounterID INT
INSERT INTO dbo.Counters(object_name,counter_name,instance_name,CounterType) VALUES(N'SQLServer:General Statistics',N'User Connections',N'',1)
SET @CounterID = SCOPE_IDENTITY()
INSERT INTO dbo.InstanceCounters(InstanceID,CounterID) VALUES(@Alert,@CounterID)
INSERT INTO dbo.PerformanceCounters(InstanceID,CounterID,SnapshotDate,Value)
SELECT I.InstanceID, @CounterID, CAST(DATEADD(mi,-2,SYSUTCDATETIME()) AS DATETIME2(2)), 500
FROM (VALUES(@Alert),(@OK)) I(InstanceID)
" + Rule("Counter", "User Connections", threshold: 100, evaluationPeriodMins: 5,
                details: @"{""ComparisonSymbol"":"">="",""Aggregation"":""Avg"",""Counter"":{""ObjectName"":""SQLServer:General Statistics"",""CounterName"":""User Connections"",""InstanceName"":"""",""ApplyToAllInstances"":false}}") + @"
EXEC Alert.CounterAlert_Upd", "Alert");
        }

        private const string Databases = @"
INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on,IsActive,state,is_in_standby,recovery_model)
VALUES(@Alert,N'DB1',5,GETDATE(),150,0,0,0,0,0,0,0,0,0,1,4,0,1), /* SUSPECT */
	(@Alert,N'DB2',6,GETDATE(),150,0,0,0,0,0,0,0,0,0,1,0,0,1),
	(@OK,N'DB1',5,GETDATE(),150,0,0,0,0,0,0,0,0,0,1,0,0,1),
	(@OK,N'DB2',6,GETDATE(),150,0,0,0,0,0,0,0,0,0,1,1,0,1) /* RESTORING - excluded by default */
";

        [TestMethod]
        public void DatabaseStatusAlertForSuspectDatabase()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='DatabaseStatus'
" + Databases + Rule("DatabaseStatus", "DatabaseStatus") + @"
EXEC Alert.DatabaseStatusAlert_Upd", "Alert");
            Assert.AreEqual("DB:DB1", alerts[0].AlertKey);
        }

        [TestMethod]
        public void DatabaseStatusAlertResolvesWhenOnline()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='DatabaseStatus'
" + Databases + Rule("DatabaseStatus", "DatabaseStatus") + @"
EXEC Alert.DatabaseStatusAlert_Upd
UPDATE dbo.Databases SET state = 0 WHERE InstanceID = @Alert
EXEC Alert.DatabaseStatusAlert_Upd");
        }

        [TestMethod]
        public void DatabaseMailAlertExcludesDefaultStatuses()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='DatabaseMail'
UPDATE dbo.Instances SET DBMailStatus = N'STOPPED' WHERE InstanceID = @Alert
INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,DBMailStatus) VALUES(N'NoXPs',N'NoXPs',1,1,N'15281|SQL Server blocked access to procedure') /* Excluded by default */
" + Rule("DatabaseMail", "DatabaseMail", details: @"{""ExcludedStatuses"":[]}") + @"
EXEC Alert.DatabaseMailAlert_Upd", "Alert");
        }

        [TestMethod]
        public void CollectionDatesAlertForOldCollection()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='CollectionDates'
INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate)
VALUES(@Alert,'Drives',DATEADD(mi,-120,SYSUTCDATETIME())),
	(@OK,'Drives',DATEADD(mi,-5,SYSUTCDATETIME()))
" + Rule("CollectionDates", "CollectionDates", threshold: 60, details: @"{""Reference"":""Drives"",""UseCriticalStatus"":false}") + @"
EXEC Alert.CollectionDatesAlert_Upd", "Alert");
        }

        [TestMethod]
        public void AGHealthAlertForUnhealthyDatabase()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='AGHealth'
" + Databases + @"
INSERT INTO dbo.DatabasesHADR(InstanceID,DatabaseID,group_database_id,synchronization_state,synchronization_health)
SELECT D.InstanceID, D.DatabaseID, NEWID(), CASE WHEN D.InstanceID = @Alert AND D.name = N'DB1' THEN 0 ELSE 2 END, CASE WHEN D.InstanceID = @Alert AND D.name = N'DB1' THEN 0 ELSE 2 END
FROM dbo.Databases D
WHERE D.InstanceID IN(@Alert,@OK)
" + Rule("AGHealth", "AG Health") + @"
EXEC Alert.AGAlert_Upd", "Alert");
            StringAssert.Contains(alerts[0].Message, "DB1");
        }

        [TestMethod]
        public void CustomSqlAlertFromUserAlertProc()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='CustomSql'
EXEC(N'CREATE PROC UserAlert.AlertTest AS SELECT InstanceID, N''Key1'', N''Custom message'' FROM dbo.Instances WHERE ConnectionID = N''Alert''')
" + Rule("CustomSql", "Custom", details: @"{""ProcName"":""AlertTest""}") + @"
EXEC Alert.CustomSqlAlert_Upd", "Alert");
            Assert.AreEqual("Custom:Key1", alerts[0].AlertKey);
            Assert.AreEqual("Custom message", alerts[0].Message);
        }

        [TestMethod]
        public void CustomSqlAlertCarriedForwardWhenProcFails()
        {
            AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='CustomSql'
EXEC(N'CREATE PROC UserAlert.AlertTest AS SELECT InstanceID, N''Key1'', N''Custom message'' FROM dbo.Instances WHERE ConnectionID = N''Alert''')
" + Rule("CustomSql", "Custom", details: @"{""ProcName"":""AlertTest""}") + @"
EXEC Alert.CustomSqlAlert_Upd
/* A transient error shouldn't resolve the alert */
EXEC(N'ALTER PROC UserAlert.AlertTest AS RAISERROR(''Transient failure'',16,1)')
EXEC Alert.CustomSqlAlert_Upd", "Alert");
        }

        [TestMethod]
        public void SQLAgentAlertUsesRuleGroup()
        {
            var alerts = AssertAlerted(TwoInstances + @"
DECLARE @Type VARCHAR(50)='SQLAgentAlert', @Now DATETIME2(3) = SYSUTCDATETIME()
" + Rule("SQLAgentAlert", "Alert: {AlertName}", details: @"{""MessageIDList"":[],""SeverityFrom"":17}", groupID: 5) + @"
DECLARE @Alerts dbo.Alerts
INSERT INTO @Alerts(id,name,message_id,severity,enabled,last_occurrence,occurrence_count)
VALUES(1,N'Severity 017',0,17,1,DATEADD(mi,-1,@Now),1),
	(2,N'Severity 016',0,16,1,DATEADD(mi,-1,@Now),1) /* Below SeverityFrom */
EXEC dbo.Alerts_Upd @Alerts = @Alerts, @InstanceID = @Alert, @SnapshotDate = @Now", "Alert");
            Assert.AreEqual("Alert: Severity 017", alerts[0].AlertKey);
            Assert.AreEqual(5, alerts[0].GroupID, "The alert should be sent to the rule's notification channel group");
        }
    }
}
