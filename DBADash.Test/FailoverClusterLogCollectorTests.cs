using DBADash.FailoverClusters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>The failover cluster diagnostics log, with events as a SQL Server 2025 cluster wrote them</summary>
    [TestClass]
    public class FailoverClusterLogCollectorTests
    {
        private const string LogFolder = @"E:\MSSQL17.MSSQLSERVER\MSSQL\LOG\";

        internal static string Info(string time, string node, string message) =>
            $@"<event name=""info_message"" package=""sql_cluster_resource"" timestamp=""{time}""><data name=""data""><value><![CDATA[{message}]]></value></data><data name=""instance_name""><value><![CDATA[MSSQLSERVER]]></value></data><data name=""node_name""><value><![CDATA[{node}]]></value></data></event>";

        internal static string Health(string time, int state, string stateDescription) =>
            $@"<event name=""component_health_result"" package=""sql_cluster_resource"" timestamp=""{time}""><data name=""state""><value>{state}</value></data><data name=""failure_condition_level""><value>3</value></data><data name=""creation_time""><value><![CDATA[2026-12-20 09:19:54.247]]></value></data><data name=""component_type""><value><![CDATA[instance]]></value></data><data name=""component""><value><![CDATA[system]]></value></data><data name=""state_desc""><value><![CDATA[{stateDescription}]]></value></data><data name=""data""><value><system spinlockBackoffs=""5"" nonYieldingTasksReported=""7""><detail>SELECT secret</detail></system></value></data><data name=""instance_name""><value><![CDATA[MSSQLSERVER]]></value></data><data name=""node_name""><value><![CDATA[SQLN2]]></value></data></event>";

        private static DataTable Parse(TimeSpan? window, params string[] events)
        {
            var dt = FailoverClusterLogCollector.CreateTable();
            FailoverClusterLogCollector.AddEvents(dt, events, window, new HashSet<string>());
            return dt;
        }

        [TestMethod]
        public void InfoMessages()
        {
            var failure = Info("2026-12-20T17:20:41.430Z", "SQLN2", "[sqsrvres] Failure detected, SQL Server is down");
            var dt = Parse(TimeSpan.FromMinutes(15),
                failure,
                failure, // Read twice
                Info("2026-12-20T17:20:37.360Z", "SQLN2", ""),
                Info("2026-12-20T17:20:44.113Z", "SQLN2", "[sqsrvres] The private property HealthCheckTimeout is 60000"),
                Info("2026-12-20T17:20:44.113Z", "SQLN2", "[sqsrvres] The property LogIsEnabled is 1"),
                Info("2026-12-20T17:20:45.402Z", "SQLN2", "[sqsrvres] SQL Server component 'system' health state has been changed from '' to 'clean' at 2026-12-20 09:20:45.400"),
                Info("2026-12-20T17:00:00.000Z", "SQLN2", "[sqsrvres] Too long before the last event"),
                "<event",
                Info("2026-12-20T17:20:43.584Z", "SQLN2", "[sqsrvres] SQL Server component 'system' health state has been changed from 'clean' to 'error' at 2026-12-20 09:20:43.400"));

            Assert.AreEqual(2, dt.Rows.Count);
            Assert.AreEqual("Failure detected, SQL Server is down", dt.Rows[0]["Message"]);
            Assert.AreEqual("SQLN2", dt.Rows[0]["NodeName"]);
            Assert.AreEqual(new DateTime(2026, 12, 20, 17, 20, 41, 430), dt.Rows[0]["EventTime"]);
            StringAssert.Contains((string)dt.Rows[1]["Message"], "from 'clean' to 'error'");
        }

        [TestMethod]
        public void OnlyUnhealthyChecks()
        {
            var dt = Parse(null,
                Health("2026-12-20T17:19:54.248Z", 1, "clean"),
                Health("2026-12-20T17:19:54.249Z", 0, "unknown"),
                Health("2026-12-20T17:20:14.248Z", 3, "error"));
            var row = dt.Rows.Cast<DataRow>().Single();
            Assert.AreEqual("system", row["Component"]);
            Assert.AreEqual("error", row["State"]);
            Assert.AreEqual("spinlockBackoffs=5, nonYieldingTasksReported=7", row["Message"], "The counters, without the detail, which can have query text");
        }

        [TestMethod]
        public void FileStartTimeFromName()
        {
            var started = FailoverClusterLogCollector.FileStartTime(LogFolder + "SQLN1_MSSQLSERVER_SQLDIAG_0_134422609024230000.xel");
            Assert.AreEqual(new DateTime(2026, 12, 20, 17, 21, 42, 423, DateTimeKind.Utc), started);
            Assert.IsNull(FailoverClusterLogCollector.FileStartTime(LogFolder + "other.xel"));
        }

        [TestMethod]
        public void FilesEitherSideOfTheStart()
        {
            // The lab cluster's files
            string[] files =
            [
                LogFolder + "SQLN1_MSSQLSERVER_SQLDIAG_0_134422430673040000.xel", // 12:24
                LogFolder + "SQLN1_MSSQLSERVER_SQLDIAG_0_134422487562700000.xel", // 13:59
                LogFolder + "SQLN1_MSSQLSERVER_SQLDIAG_0_134422609024230000.xel", // 17:21:42
                LogFolder + "SQLN2_MSSQLSERVER_SQLDIAG_0_134422485775560000.xel", // 13:56
                LogFolder + "SQLN2_MSSQLSERVER_SQLDIAG_0_134422495247260000.xel", // 14:12
                LogFolder + "SQLN2_MSSQLSERVER_SQLDIAG_0_134422608441090000.xel" // 17:20:44
            ];
            CollectionAssert.AreEqual(new[] { files[2], files[5] }, FailoverClusterLogCollector.SelectFiles(files, new DateTime(2026, 12, 20, 17, 21, 42)), "On both nodes, latest first");
            CollectionAssert.AreEqual(new[] { files[4], files[1], files[3] }, FailoverClusterLogCollector.SelectFiles(files, new DateTime(2026, 12, 20, 14, 12, 5)), "Three starts in the hour, and not the files after it");
            CollectionAssert.AreEqual(new[] { files[0] }, FailoverClusterLogCollector.SelectFiles(files, new DateTime(2026, 12, 20, 12, 24, 28)));
            Assert.AreEqual(0, FailoverClusterLogCollector.SelectFiles(files, new DateTime(2026, 12, 1)).Count, "The files for the start have been overwritten");
        }

        [TestMethod]
        public void ReadOncePerStart()
        {
            var key = Guid.NewGuid().ToString();
            Assert.IsTrue(FailoverClusterLogCollector.IsReadRequired(key, 1));
            FailoverClusterLogCollector.MarkComplete(key, 1);
            Assert.IsFalse(FailoverClusterLogCollector.IsReadRequired(key, 1));
            Assert.IsTrue(FailoverClusterLogCollector.IsReadRequired(key, 2), "SQL Server has started again");
        }

        /// <summary>Table-valued parameters bind by ordinal, so the columns have to be in the same order as the type.</summary>
        [TestMethod]
        public void TableMatchesTableType()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DBADash.sln"))) dir = dir.Parent;
            if (dir == null) Assert.Inconclusive("Repository root (the directory containing DBADash.sln) was not found.");
            var expected = DeadlockTableContractTests.ParseTableTypeColumns(File.ReadAllText(Path.Combine(dir!.FullName, "DBADashDB", "dbo", "User Defined Types", "FailoverClusterEvents.sql")));
            var actual = FailoverClusterLogCollector.CreateTable().Columns.Cast<DataColumn>().Select(c => c.ColumnName);
            Assert.AreEqual(string.Join(", ", expected), string.Join(", ", actual));
        }
    }
}
