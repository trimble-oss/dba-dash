using DBADash.Alert;
using DBADashGUI.DBADashAlerts;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /*
     * A notification channel can belong to several groups, so one alert can reach several teams without duplicating rules or channels.
     * Rules in different groups can raise the same alert, which is an alert per group.  A channel in more than one of those groups is sent
     * the highest priority one, not all of them.
     */
    public partial class AlertSqlTests
    {
        [TestMethod]
        public void AlertIsSentToEachTeamInSharedGroup()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), teamB = s.AddGroup("Team B"), both = s.AddGroup("Both teams");
                int channelA = s.AddChannel("A", teamA, both), channelB = s.AddChannel("B", teamB, both), other = s.AddChannel("Other");
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both, "SHARED");

                s.Run("SHARED", (ruleBoth, 10));
                CollectionAssert.AreEquivalent(new[] { channelA, channelB }, s.Due().Select(d => d.ChannelID).ToList(), "One alert reaches both teams");
                Assert.AreEqual(1, s.Due().Select(d => d.AlertID).Distinct().Count(), "It's a single alert");

                s.Run("TEAM", (ruleA, 10));
                CollectionAssert.AreEquivalent(new[] { channelA }, s.Due("TEAM").Select(d => d.ChannelID).ToList(), "Team A's own alerts only go to team A");
                Assert.IsFalse(s.Due().Any(d => d.ChannelID == other), "A channel in the default group isn't sent other groups' alerts");
            });
        }

        [TestMethod]
        public void SingleGroupRoutingIsUnchanged()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), teamB = s.AddGroup("Team B");
                int channelA = s.AddChannel("A", teamA), channelB = s.AddChannel("B", teamB), channelDefault = s.AddChannel("Default");
                int ruleA = s.AddRule(teamA), ruleB = s.AddRule(teamB), ruleDefault = s.AddRule(0);

                s.Run("CPU", (ruleA, 10), (ruleB, 20), (ruleDefault, 30));
                CollectionAssert.AreEquivalent(new[] { (channelA, 10), (channelB, 20), (channelDefault, 30) }, s.Due().Select(d => (d.ChannelID, d.Priority)).ToList(),
                    "Each channel is sent its own group's alert, whatever the priority of the others");

                s.SendDue();
                s.Run("CPU");
                CollectionAssert.AreEquivalent(new[] { channelA, channelB, channelDefault }, s.Due().Where(d => d.IsResolved).Select(d => d.ChannelID).ToList(), "Each is told it's resolved");
            });
        }

        /// <summary>Team A's rule is for a lower threshold than the rule for both teams, so a severe issue matches both</summary>
        [TestMethod]
        public void ChannelInSeveralGroupsIsSentHighestPriorityOnly()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                int channelA = s.AddChannel("A", teamA, both), onlyA = s.AddChannel("Only A", teamA);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                CollectionAssert.AreEquivalent(new[] { (channelA, 5), (onlyA, 20) }, s.Due().Select(d => (d.ChannelID, d.Priority)).ToList());
                s.SendDue();

                /* Later runs: nothing's due until the retrigger threshold, and then still only one */
                s.Wait(1);
                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                Assert.AreEqual(0, s.Due().Count, "The lower priority alert isn't sent by a later run");
                s.Wait(60);
                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                CollectionAssert.AreEquivalent(new[] { (channelA, 5), (onlyA, 20) }, s.Due().Select(d => (d.ChannelID, d.Priority)).ToList(), "Repeat notifications");
            });
        }

        [TestMethod]
        public void SamePriorityInSeveralGroupsIsSentOnce()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 10), (ruleBoth, 10));
                Assert.AreEqual(1, s.Due().Count);
            });
        }

        [TestMethod]
        public void LowerPriorityAlertIsSentWhenHigherPriorityResolves()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.SendDue();
                s.Wait(1);
                s.Run("CPU", (ruleA, 20)); /* Improved, but still over team A's threshold */
                CollectionAssert.AreEquivalent(new[] { (5, true), (20, false) }, s.Due().Select(d => (d.Priority, d.IsResolved)).ToList(), "Higher priority resolved, lower priority still active");
            });
        }

        [TestMethod]
        public void ResolutionIsOnlySentForAlertsChannelWasToldAbout()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.SendDue();
                s.Wait(1);
                s.Run("CPU");
                CollectionAssert.AreEquivalent(new[] { (5, true) }, s.Due().Select(d => (d.Priority, d.IsResolved)).ToList(), "The other alert was never sent, so there's no resolution to send");
            });
        }

        [TestMethod]
        public void ResolutionIsSentForEveryAlertChannelWasToldAbout()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20));
                s.SendDue();
                s.Wait(1);
                s.Run("CPU", (ruleA, 20), (ruleBoth, 5)); /* Got worse */
                CollectionAssert.AreEquivalent(new[] { 5 }, s.Due().Select(d => d.Priority).ToList(), "The higher priority alert is sent when it's raised");
                s.SendDue();
                s.Wait(1);
                s.Run("CPU");
                CollectionAssert.AreEquivalent(new[] { (5, true), (20, true) }, s.Due().Select(d => (d.Priority, d.IsResolved)).ToList(), "Incidents opened for either alert need closing");
            });
        }

        /// <summary>Raised and resolved before anything was sent.  Every alert has a duplicate, but one of them must be sent</summary>
        [TestMethod]
        public void UnsentResolvedAlertIsSentOnce()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.Run("CPU");
                CollectionAssert.AreEquivalent(new[] { (5, true) }, s.Due().Select(d => (d.Priority, d.IsResolved)).ToList());
            });
        }

        /// <summary>The notification limit is for the alert, not each channel.  An alert that other channels have used up can't hide one that can still be sent</summary>
        [TestMethod]
        public void AlertThatCannotBeSentDoesNotHideAnother()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.Exec("UPDATE Alert.ActiveAlerts SET NotificationCount = 100 WHERE InstanceID = @InstanceID AND Priority = 5");
                CollectionAssert.AreEquivalent(new[] { 20 }, s.Due().Select(d => d.Priority).ToList());
            });
        }

        /// <summary>The limit stops repeat notifications of an issue.  The other alert would start them again for an issue the channel knows about</summary>
        [TestMethod]
        public void ReachingNotificationLimitDoesNotStartAnother()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                var sent = 0;
                for (var i = 0; i < 10; i++)
                {
                    s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                    sent += s.Due().Count;
                    s.SendDue();
                    s.Wait(60);
                }
                Assert.AreEqual(6, sent, "AlertMaxNotificationCount defaults to 6");
            });
        }

        /// <summary>Closing the alert the channel was sent removes the record of it being sent</summary>
        [TestMethod]
        [DataRow("SET IsResolved = 1, ResolvedDate = SYSUTCDATETIME(), ResolvedCount = 1", DisplayName = "Resolved")]
        [DataRow("SET IsAcknowledged = 1, AcknowledgedDate = SYSUTCDATETIME(), LastNotification = DATEADD(mi,-1,SYSUTCDATETIME())", DisplayName = "Acknowledged")]
        public void ClosingSentAlertDoesNotSendAnother(string change)
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);
                s.Exec("UPDATE Alert.NotificationChannel SET AcknowledgedNotification = 1");

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.SendDue();
                s.Wait(5);
                s.Exec($"UPDATE Alert.ActiveAlerts {change}, UpdatedDate = SYSUTCDATETIME() WHERE InstanceID = @InstanceID");
                s.SendDue();
                s.Exec("DECLARE @AlertID BIGINT = (SELECT AlertID FROM Alert.ActiveAlerts WHERE InstanceID = @InstanceID AND Priority = 5) EXEC Alert.ClosedAlerts_Add @AlertID = @AlertID");
                Assert.AreEqual(0, s.Due().Count, "The channel was never told about the remaining alert");

                /* A new episode isn't affected */
                s.Exec("UPDATE Alert.ActiveAlerts SET IsResolved = 1, IsAcknowledged = 0, LastNotification = NULL WHERE InstanceID = @InstanceID");
                s.Run("CPU", (ruleA, 20));
                Assert.AreEqual(1, s.Due().Count, "Sent when it's raised again");
            });
        }

        /// <summary>PagerDuty and webhook thread keys are made from the instance, alert key and trigger date.  If they matched, resolving one alert would close the other's incident</summary>
        [TestMethod]
        public void SameAlertInSeveralGroupsHasDifferentTriggerDates()
        {
            RunGroupScenario(s =>
            {
                int ruleDefault = s.AddRule(0), ruleA = s.AddRule(s.AddGroup("Team A")), ruleB = s.AddRule(s.AddGroup("Team B"));
                s.Run("CPU", (ruleDefault, 10), (ruleA, 10), (ruleB, 10));
                Assert.AreEqual(3, s.TriggerTicks().Distinct().Count());
            });
        }

        [TestMethod]
        public void FailedNotificationDoesNotHideAnother()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.SendDue("Timeout");
                s.Wait(1);
                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                CollectionAssert.AreEquivalent(new[] { 20 }, s.Due().Select(d => d.Priority).ToList(), "The channel hasn't been told about the issue yet");
            });
        }

        [TestMethod]
        public void AcknowledgingBothAlertsIsSentOnce()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                int channelA = s.AddChannel("A", teamA, both), onlyA = s.AddChannel("Only A", teamA);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both);
                s.Exec("UPDATE Alert.NotificationChannel SET AcknowledgedNotification = 1");

                s.Run("CPU", (ruleA, 20), (ruleBoth, 5));
                s.SendDue();
                s.Wait(1);
                s.Exec("UPDATE Alert.ActiveAlerts SET IsAcknowledged = 1, AcknowledgedDate = SYSUTCDATETIME(), UpdatedDate = SYSUTCDATETIME() WHERE InstanceID = @InstanceID");
                CollectionAssert.AreEquivalent(new[] { (channelA, 5), (onlyA, 20) }, s.Due().Select(d => (d.ChannelID, d.Priority)).ToList(), "Only for the alert each was sent");
            });
        }

        [TestMethod]
        public void DifferentAlertsInSeveralGroupsAreAllSent()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                s.AddChannel("A", teamA, both);
                int ruleA = s.AddRule(teamA), ruleBoth = s.AddRule(both, "OTHER");

                s.Run("CPU", (ruleA, 20));
                s.Run("OTHER", (ruleBoth, 5));
                Assert.AreEqual(2, s.Due().Count);
            });
        }

        [TestMethod]
        public void DeletingGroupOnlyMovesChannelsWithNoOtherGroup()
        {
            RunGroupScenario(s =>
            {
                int teamA = s.AddGroup("Team A"), both = s.AddGroup("Both teams");
                int channelA = s.AddChannel("A", teamA, both), onlyBoth = s.AddChannel("Only both", both);
                int defaultBefore = s.GroupCounts(0).Channels;
                s.AddRule(both);
                Assert.AreEqual((2, 1), s.GroupCounts(both));
                Assert.AreEqual((1, 0), s.GroupCounts(teamA));

                s.Exec($"EXEC Alert.NotificationChannelGroup_Del @GroupID = {both}");
                Assert.AreEqual(teamA.ToString(), s.GroupIDs(channelA), "Still in its other group - not added to the default group");
                Assert.AreEqual("0", s.GroupIDs(onlyBoth), "Reverts to the default group");
                Assert.AreEqual(defaultBefore + 1, s.GroupCounts(0).Channels);
                Assert.AreEqual((1, 0), s.GroupCounts(teamA));
            });
        }

        /// <summary>Saved and loaded through the same code as the GUI and service</summary>
        [TestMethod]
        public void ChannelGroupsAreSavedAndLoaded()
        {
            var prefix = "Groups" + Guid.NewGuid().ToString("N");
            using var cn = new SqlConnection(ConnectionString);
            cn.Open();
            var ids = new[] { AddGroup(prefix + " B"), AddGroup(prefix + " A, with comma") };
            var channel = new WebhookNotificationChannel { ChannelName = prefix, WebhookUrl = "https://example.com/hook" };
            try
            {
                channel.Save(ConnectionString);
                CollectionAssert.AreEqual(new[] { 0 }, Load().GroupIDs.ToArray(), "Default group unless others are chosen");

                channel.GroupIDs = ids;
                channel.Save(ConnectionString);
                CollectionAssert.AreEqual(ids, Load().GroupIDs.ToArray(), "Moved to both groups");
                Assert.AreEqual($"{prefix} A, with comma, {prefix} B", GroupNames(), "Names for the GUI");

                channel.GroupIDs = new[] { ids[1] };
                channel.Save(ConnectionString);
                CollectionAssert.AreEqual(new[] { ids[1] }, Load().GroupIDs.ToArray());

                channel.GroupIDs = Array.Empty<int>();
                channel.Save(ConnectionString);
                CollectionAssert.AreEqual(new[] { 0 }, Load().GroupIDs.ToArray(), "A channel is never left without a group");
            }
            finally
            {
                if (channel.ChannelID != null) channel.Delete(ConnectionString);
                foreach (var id in ids)
                {
                    using var cmd = new SqlCommand($"EXEC Alert.NotificationChannelGroup_Del @GroupID = {id}", cn);
                    cmd.ExecuteNonQuery();
                }
            }

            NotificationChannelBase Load() => NotificationChannelBase.GetChannel(channel.ChannelID!.Value, ConnectionString);

            int AddGroup(string name)
            {
                using var cmd = new SqlCommand("DECLARE @GroupID INT EXEC Alert.NotificationChannelGroup_Add @GroupName=@Name,@GroupID=@GroupID OUT SELECT @GroupID", cn);
                cmd.Parameters.AddWithValue("@Name", name);
                return (int)cmd.ExecuteScalar();
            }

            string GroupNames()
            {
                using var cmd = new SqlCommand($"EXEC Alert.NotificationChannel_Get @NotificationChannelID = {channel.ChannelID}", cn);
                using var rdr = cmd.ExecuteReader();
                Assert.IsTrue(rdr.Read());
                return (string)rdr["GroupName"];
            }
        }

        /// <summary>
        /// Upgrade from the version where a channel was in 1 group (Alert.NotificationChannel.GroupID).  The schema is put back to how it was and
        /// the dacpac deployed over it, as the service does, so the pre & post deployment scripts run either side of the column being dropped.
        /// </summary>
        [TestMethod]
        [DataRow(true, DisplayName = "From a version with groups")]
        [DataRow(false, DisplayName = "From a version before groups")]
        public void UpgradeKeepsChannelGroups(bool hadGroups)
        {
            using var cn = new SqlConnection(ConnectionString);
            cn.Open();
            Execute("DROP TABLE Alert.NotificationChannelGroupMember");
            if (hadGroups)
            {
                Execute(@"
ALTER TABLE Alert.NotificationChannel ADD GroupID INT NOT NULL CONSTRAINT DF_NotificationChannel_GroupID DEFAULT(0)
INSERT INTO Alert.NotificationChannelGroup(GroupName) VALUES(N'Upgrade group')");
                Execute(@"DECLARE @GroupID INT = (SELECT GroupID FROM Alert.NotificationChannelGroup WHERE GroupName = N'Upgrade group')
INSERT INTO Alert.NotificationChannel(NotificationChannelTypeID,ChannelName,ChannelDetails,GroupID)
VALUES(1,N'Upgrade default',N'{}',0),(1,N'Upgrade named',N'{}',@GroupID),(1,N'Upgrade missing',N'{}',-99)");
            }
            else
            {
                Execute("INSERT INTO Alert.NotificationChannel(NotificationChannelTypeID,ChannelName,ChannelDetails) VALUES(1,N'Upgrade default',N'{}')");
            }
            try
            {
                var dacpac = MessageAuthorizationSqlTests.FindDacpac();
                new DacpacUtility.DacpacService().ProcessDacPac(MasterConnectionString, Database, dacpac, DBValidations.DBVersionStatusEnum.UpgradeRequired);

                using var cmd = new SqlCommand(@"
SELECT NC.ChannelName,G.GroupName
FROM Alert.NotificationChannel NC
JOIN Alert.NotificationChannelGroupMember GM ON GM.NotificationChannelID = NC.NotificationChannelID
JOIN Alert.NotificationChannelGroup G ON G.GroupID = GM.GroupID
WHERE NC.ChannelName LIKE N'Upgrade%'", cn);
                var migrated = new List<(string, string)>();
                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read()) migrated.Add((rdr.GetString(0), rdr.GetString(1)));
                }
                var expected = hadGroups
                    ? new[] { ("Upgrade default", "(Default)"), ("Upgrade named", "Upgrade group"), ("Upgrade missing", "(Default)") }
                    : new[] { ("Upgrade default", "(Default)") };
                CollectionAssert.AreEquivalent(expected, migrated);

                cmd.CommandText = "SELECT CASE WHEN COL_LENGTH('Alert.NotificationChannel','GroupID') IS NULL AND OBJECT_ID('Alert.NotificationChannelGroupMigration') IS NULL THEN 1 ELSE 0 END";
                Assert.AreEqual(1, cmd.ExecuteScalar(), "The old column and the table used to migrate it are removed");
            }
            finally
            {
                Execute(@"
DELETE GM FROM Alert.NotificationChannelGroupMember GM JOIN Alert.NotificationChannel NC ON NC.NotificationChannelID = GM.NotificationChannelID WHERE NC.ChannelName LIKE N'Upgrade%'
DELETE Alert.NotificationChannel WHERE ChannelName LIKE N'Upgrade%'
DELETE Alert.NotificationChannelGroup WHERE GroupName = N'Upgrade group'");
            }

            void Execute(string sql)
            {
                using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
                cmd.ExecuteNonQuery();
            }
        }

        private static void RunGroupScenario(Action<GroupScenario> steps)
        {
            using var cn = new SqlConnection(ConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            try
            {
                steps(new GroupScenario(cn, tran));
            }
            finally
            {
                tran.Rollback();
            }
        }

        private sealed record DueNotification(long AlertID, string AlertKey, int ChannelID, int Priority, bool IsResolved);

        private sealed class GroupScenario
        {
            private const string AlertType = "CPU";
            private readonly SqlConnection cn;
            private readonly SqlTransaction tran;
            private readonly int instanceID;

            public GroupScenario(SqlConnection cn, SqlTransaction tran)
            {
                this.cn = cn;
                this.tran = tran;
                instanceID = ScalarInt("INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary) VALUES(N'SQL1',N'SQL1',1,1) SELECT CAST(SCOPE_IDENTITY() AS INT)");
            }

            public int AddGroup(string name) =>
                ScalarInt("DECLARE @GroupID INT EXEC Alert.NotificationChannelGroup_Add @GroupName=@Name,@GroupID=@GroupID OUT SELECT @GroupID", ("@Name", name));

            /// <summary>A channel that's sent every priority at any time.  In the default group unless others are passed</summary>
            public int AddChannel(string name, params int[] groupIDs) => ScalarInt($@"
DECLARE @GroupIDs dbo.IDs, @ChannelID INT
INSERT INTO @GroupIDs(ID) SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT('{string.Join(",", groupIDs)}',',') WHERE value<>''
EXEC Alert.NotificationChannel_Add @ChannelName=@Name,@NotificationChannelTypeID=1,@ChannelDetails=N'{{}}',@GroupIDs=@GroupIDs,@NotificationChannelID=@ChannelID OUT
INSERT INTO Alert.NotificationChannelSchedule(NotificationChannelID,AlertNotificationLevel,ApplyToTagID) VALUES(@ChannelID,41,-1)
SELECT @ChannelID", ("@Name", name));

            public int AddRule(int groupID, string alertKey = "CPU") => ScalarInt(@"
INSERT INTO Alert.Rules(Type,AlertKey,Priority,ApplyToTagID,Threshold,IsActive,GroupID) VALUES('CPU',@AlertKey,10,-1,90,1,@GroupID)
SELECT CAST(SCOPE_IDENTITY() AS INT)", ("@AlertKey", alertKey), ("@GroupID", groupID));

            /// <summary>Alert run where only these rules match, each raising the alert in its own group</summary>
            public void Run(string alertKey, params (int RuleID, int Priority)[] matches)
            {
                var rows = string.Concat(matches.Select(m =>
                    $"INSERT INTO @AD(InstanceID,Priority,AlertKey,Message,RuleID,GroupID) SELECT @InstanceID,{m.Priority},@AlertKey,N'High CPU',RuleID,GroupID FROM Alert.Rules WHERE RuleID={m.RuleID}\n"));
                Command($@"
DECLARE @AD Alert.AlertDetails
{rows}
/* Other alert keys carry on as they are */
INSERT INTO @AD(InstanceID,Priority,AlertKey,Message,RuleID,GroupID)
SELECT InstanceID,Priority,AlertKey,LastMessage,RuleID,GroupID FROM Alert.ActiveAlerts WHERE InstanceID=@InstanceID AND AlertKey<>@AlertKey AND IsResolved=0
EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AD,@AlertType=@AlertType", ("@InstanceID", instanceID), ("@AlertKey", alertKey), ("@AlertType", AlertType)).ExecuteNonQuery();
            }

            /// <summary>What the service would send</summary>
            public List<DueNotification> Due(string? alertKey = null)
            {
                using var cmd = Command("Alert.Notifications_Get");
                cmd.CommandType = CommandType.StoredProcedure;
                using var rdr = cmd.ExecuteReader();
                var due = new List<DueNotification>();
                while (rdr.Read())
                {
                    due.Add(new DueNotification((long)rdr["AlertID"], (string)rdr["AlertKey"], (int)rdr["NotificationChannelID"], Convert.ToInt32(rdr["Priority"]), (bool)rdr["IsResolved"]));
                }
                return due.Where(d => alertKey == null || d.AlertKey == alertKey).ToList();
            }

            public void SendDue(string? error = null)
            {
                foreach (var d in Due())
                {
                    Command("EXEC Alert.AlertNotification_Upd @AlertID=@AlertID,@NotificationChannelID=@ChannelID,@NotificationMessage=N'Test',@ErrorMessage=@Error",
                        ("@AlertID", d.AlertID), ("@ChannelID", d.ChannelID), ("@Error", (object?)error ?? DBNull.Value)).ExecuteNonQuery();
                }
            }

            /// <summary>Move dates back - as if this many minutes have passed</summary>
            public void Wait(int mins) => Exec($@"
UPDATE Alert.ActiveAlerts
	SET TriggerDate = DATEADD(mi,-{mins},TriggerDate),
	UpdatedDate = DATEADD(mi,-{mins},UpdatedDate),
	ActiveSince = DATEADD(mi,-{mins},ActiveSince),
	ResolvedDate = DATEADD(mi,-{mins},ResolvedDate),
	FirstNotification = DATEADD(mi,-{mins},FirstNotification),
	LastNotification = DATEADD(mi,-{mins},LastNotification),
	Escalated = DATEADD(mi,-{mins},Escalated)
WHERE InstanceID = @InstanceID
UPDATE Alert.NotificationLog SET NotificationDate = DATEADD(mi,-{mins},NotificationDate)");

            /// <summary>As used in Alert.DefaultThreadKey</summary>
            public List<long> TriggerTicks()
            {
                using var rdr = Command("SELECT TriggerDate FROM Alert.ActiveAlerts WHERE InstanceID=@InstanceID", ("@InstanceID", instanceID)).ExecuteReader();
                var ticks = new List<long>();
                while (rdr.Read()) ticks.Add(rdr.GetDateTime(0).Ticks);
                return ticks;
            }

            public void Exec(string sql) => Command(sql, ("@InstanceID", instanceID)).ExecuteNonQuery();

            public (int Channels, int Rules) GroupCounts(int groupID)
            {
                using var rdr = Command("EXEC Alert.NotificationChannelGroup_Get").ExecuteReader();
                while (rdr.Read())
                {
                    if ((int)rdr["GroupID"] == groupID) return ((int)rdr["ChannelCount"], (int)rdr["RuleCount"]);
                }
                throw new AssertFailedException("Group not found");
            }

            public string GroupIDs(int channelID)
            {
                using var rdr = Command("EXEC Alert.NotificationChannel_Get @NotificationChannelID=@ChannelID", ("@ChannelID", channelID)).ExecuteReader();
                Assert.IsTrue(rdr.Read());
                return (string)rdr["GroupIDs"];
            }

            private int ScalarInt(string sql, params (string name, object value)[] parameters) => (int)Command(sql, parameters).ExecuteScalar();

            private SqlCommand Command(string sql, params (string name, object value)[] parameters)
            {
                var cmd = new SqlCommand(sql, cn, tran) { CommandTimeout = 120 };
                foreach (var (name, value) in parameters)
                {
                    cmd.Parameters.AddWithValue(name, value);
                }
                return cmd;
            }
        }
    }
}
