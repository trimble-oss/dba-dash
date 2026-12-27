using DBADash.FailoverClusters;
using Microsoft.Management.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class FailoverClusterNodeEventCollectorTests
    {
        private static readonly DateTime Start = new(2026, 12, 20, 17, 21, 42, DateTimeKind.Utc);
        private const string Cluster = "Microsoft-Windows-FailoverClustering";

        [TestMethod]
        public void OnlyKnownSystemEvents()
        {
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", Cluster, 1177, Start, 5, " Quorum was lost\r\n", level: "critical"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "Other", 1177, Start, 6, "Same ID from a different source"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", Cluster, 41, Start, 7, "Not a cluster event"));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "EventLog", 6008, Start, 8, null));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", Cluster, 1641, Start, 9, "Any Operational event", FailoverClusterNodeEventCollector.OperationalEventName));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "disk", 157, Start, 10, "Disk 1 has been surprise removed."));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "iScsiPrt", 20, Start, 11, "Connection to the target was lost."));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "disk", 20, Start, 12, "Another of disk's events"));
            const string application = FailoverClusterNodeEventCollector.ApplicationEventName;
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "MsiInstaller", 1022, Start, 13, "Update", application, properties: ["SQL Server 2025 Database Engine Shared", "GDR 1165 (KB5136058)"]));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "Other", 1022, Start, 14, "Update", application, properties: ["SQL Server 2025 Database Engine Services", "GDR 1165 (KB5136058)"]));
            Assert.AreEqual(5, dt.Rows.Count);
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "MsiInstaller", 1022, Start, 15, "Update", application, properties: ["SQL Server 2025 Database Engine Services", "GDR 1165 (KB5136058)"]));
            Assert.AreEqual("GDR 1165 (KB5136058)", dt.Rows[5]["Message"]);
            Assert.AreEqual("disk", dt.Rows[3]["Component"]);
            Assert.AreEqual("Quorum was lost", dt.Rows[0]["Message"]);
            Assert.AreEqual("FailoverClustering", dt.Rows[0]["Component"]);
            Assert.AreEqual("critical", dt.Rows[0]["State"]);
            Assert.AreEqual(1177, dt.Rows[0]["EventID"]);
            Assert.AreEqual(DBNull.Value, dt.Rows[1]["Message"]);
            Assert.AreEqual(DBNull.Value, dt.Rows[1]["State"]);
            Assert.AreEqual("Operational log", dt.Rows[2]["EventName"]);
        }

        /// <summary>Any service that terminates is logged with the same IDs.  The cluster service is found by its key name in the event's data, as its name in the message is translated.</summary>
        [TestMethod]
        public void OnlyClusterServiceTerminated()
        {
            const string source = "Service Control Manager";
            static byte[] Name(string name) => System.Text.Encoding.Unicode.GetBytes(name + "\0");
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", source, 7031, Start, 1, "The Cluster Service service terminated unexpectedly.", level: "error", data: Name("ClusSvc")));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", source, 7034, Start, 2, "Der Dienst \"Clusterdienst\" wurde unerwartet beendet.", data: Name("ClusSvc")));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", source, 7034, Start, 3, "The SQL Server (MSSQLSERVER) service terminated unexpectedly.", data: Name("MSSQLSERVER")));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", source, 7034, Start, 4, "No service name"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", source, 7036, Start, 5, "The Cluster Service service entered the running state.", data: Name("ClusSvc")));
            Assert.AreEqual(2, dt.Rows.Count);
            Assert.AreEqual(source, dt.Rows[0]["Component"]);
        }

        [TestMethod]
        public void RestartDescribed()
        {
            var update = FailoverClusterNodeEventCollector.DescribeRestart([@"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (SQLN1)", "SQLN1", "Operating System: Service pack (Planned)", "0x80020010", "restart", "", @"NT AUTHORITY\SYSTEM"]);
            Assert.AreEqual((@"restarted by MoUsoCoreWorker.exe on behalf of NT AUTHORITY\SYSTEM: Operating System: Service pack (Planned)", true), update);
            var manual = FailoverClusterNodeEventCollector.DescribeRestart([@"C:\Windows\system32\shutdown.exe (SQLN1)", "SQLN1", "Other (Planned)", "0x80000000", "power off", "Hardware change", @"LAB\David"]);
            Assert.AreEqual((@"shut down by shutdown.exe on behalf of LAB\David: Other (Planned).  Comment: Hardware change", false), manual);
            Assert.IsTrue(FailoverClusterNodeEventCollector.DescribeRestart([@"C:\Windows\system32\svchost.exe (SQLN1)", "SQLN1", "Operating System: Security fix (Planned)", "0x80020012", "restart", "", "SYSTEM"])!.Value.IsWindowsUpdate,
                "From the reason code");
            Assert.IsNull(FailoverClusterNodeEventCollector.DescribeRestart(["Not enough fields"]));
        }

        [TestMethod]
        public void UpdateReasonCodes()
        {
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsUpdateReason("0x80020010"));
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsUpdateReason("0x80020003"));
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsUpdateReason("0x00020011"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsUpdateReason("0x80020004"), "Reconfiguration");
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsUpdateReason("0x500ff"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsUpdateReason("0x0"));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsUpdateReason(null));
        }

        [TestMethod]
        public void RestartAndUpdateEvents()
        {
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            const string updates = "Microsoft-Windows-WindowsUpdateClient";
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", "User32", 1074, Start, 1, "The process ...", properties:
                [@"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (SQLN1)", "SQLN1", "Operating System: Service pack (Planned)", "0x80020010", "restart", "", @"NT AUTHORITY\SYSTEM"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", updates, 19, Start, 2, "Installation Successful", properties: ["2026-12 Cumulative Update (KB5070000)", "guid", "1"]));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", updates, 19, Start, 3, null, properties: ["Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.467.96.0)"]));
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", updates, 19, Start, 4, null, properties: ["9NMZLZ57R3T7-Microsoft.HEVCVideoExtensions"]), "A Store app");
            Assert.IsFalse(FailoverClusterNodeEventCollector.AddEvent(dt, "SQLN1", updates, 19, Start, 2, "Installation Successful", properties: ["2026-12 Cumulative Update (KB5070000)", "guid", "1"]),
                "Read again by another query");
            Assert.AreEqual(2, dt.Rows.Count);
            Assert.AreEqual("Windows Update", dt.Rows[0]["Component"]);
            Assert.AreEqual(@"restarted by MoUsoCoreWorker.exe on behalf of NT AUTHORITY\SYSTEM: Operating System: Service pack (Planned)", dt.Rows[0]["Message"]);
            Assert.AreEqual("WindowsUpdateClient", dt.Rows[1]["Component"]);
            Assert.AreEqual("2026-12 Cumulative Update (KB5070000)", dt.Rows[1]["Message"]);
        }

        [TestMethod]
        public void RetryDelayDoubles()
        {
            CollectionAssert.AreEqual(new[] { 2.0, 4, 8, 16, 32, 60, 60 }, new[] { 1, 2, 3, 4, 5, 6, 100 }.Select(f => FailoverClusterNodeEventCollector.RetryDelay(f).TotalMinutes).ToArray());
        }

        /// <summary>A node that's up but can't be read is tried again less and less often, and given up on after a day</summary>
        [TestMethod]
        public void RetryUntilGivenUp()
        {
            var key = Guid.NewGuid().ToString();
            var now = Start;
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now));
            Assert.IsFalse(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 1, now));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(1)), "Waiting to try again");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N2", 1, now.AddMinutes(1)), "The other node hasn't been read");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 2, now.AddMinutes(1)), "SQL Server has started again");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(2)));
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(2).AddMilliseconds(-300)), "The collection started a moment earlier than the last one did");
            Assert.IsFalse(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 1, now.AddMinutes(2)));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(5)), "4 minutes after the second failure");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(6)));
            Assert.IsFalse(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 1, now.AddHours(23)));
            Assert.IsTrue(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 1, now.AddHours(24)), "Failing for a day");
            FailoverClusterNodeEventCollector.MarkComplete(key, "N1", 1);
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddDays(2)));
            Assert.IsFalse(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 2, now.AddDays(2)), "A new start begins again");
        }

        /// <summary>Updates can be logged as installed for a while after Windows starts, so a node read before then is read again</summary>
        [TestMethod]
        public void ReadAgainAfterWindowsStarts()
        {
            var key = Guid.NewGuid().ToString();
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            Assert.IsNull(FailoverClusterNodeEventCollector.GetReadAgain(dt, Start), "Hasn't restarted");
            FailoverClusterNodeEventCollector.AddEvent(dt, "N1", "EventLog", 6005, Start.AddHours(-5), 1, "Started");
            FailoverClusterNodeEventCollector.AddEvent(dt, "N1", "EventLog", 6005, Start, 2, "Started");
            var now = Start.AddMinutes(1);
            var readAgain = FailoverClusterNodeEventCollector.GetReadAgain(dt, now);
            Assert.AreEqual(Start.AddMinutes(15), readAgain);
            Assert.IsNull(FailoverClusterNodeEventCollector.GetReadAgain(dt, Start.AddMinutes(15)));

            FailoverClusterNodeEventCollector.MarkComplete(key, "N1", 1, readAgain);
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsAlreadyRead(key, "N1", 1));
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsAlreadyRead(key, "N1", 2), "Another start");
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, now.AddMinutes(2)));
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, Start.AddMinutes(15)));
            Assert.IsFalse(FailoverClusterNodeEventCollector.RecordFailure(key, "N1", 1, Start.AddMinutes(15)), "The first failure, so it's tried again");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsAlreadyRead(key, "N1", 1), "Still read once");
            Assert.IsTrue(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, Start.AddMinutes(17)));
            FailoverClusterNodeEventCollector.MarkComplete(key, "N1", 1);
            Assert.IsFalse(FailoverClusterNodeEventCollector.IsReadRequired(key, "N1", 1, Start.AddDays(1)));
        }

        [TestMethod]
        public void ReadFailedEvent()
        {
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            FailoverClusterNodeEventCollector.AddReadFailedEvent(dt, "N1", Start.AddMilliseconds(400), new AggregateException(new Exception("RPC server unavailable"), new Exception("Access denied")));
            var row = dt.Rows.Cast<System.Data.DataRow>().Single();
            Assert.AreEqual(FailoverClusterNodeEventCollector.ReadFailedEventName, row["EventName"]);
            Assert.AreEqual(Start, row["EventTime"], "At the start, as the read row is");
            Assert.AreEqual("Gave up reading the event logs after trying for 24 hours: RPC server unavailable  Access denied", row["Message"]);
        }

        [TestMethod]
        public void ReadFromBeforeItWasLastSeen()
        {
            var key = Guid.NewGuid().ToString();
            var lastSeen = Start.AddHours(-3); // Down for 3 hours
            Assert.AreEqual(Start.AddHours(-6).AddMinutes(-30), FailoverClusterNodeEventCollector.GetFrom(key, 1, Start.AddHours(-6), Start.AddHours(-5)));
            FailoverClusterNodeEventCollector.GetFrom(key, 1, Start.AddHours(-6), lastSeen);
            Assert.AreEqual(lastSeen.AddMinutes(-5), FailoverClusterNodeEventCollector.GetFrom(key, 2, Start, Start.AddMinutes(1)));
            Assert.AreEqual(lastSeen.AddMinutes(-5), FailoverClusterNodeEventCollector.GetFrom(key, 2, Start, Start.AddMinutes(3)), "The same until the next start");
        }

        [TestMethod]
        public void OldStartNotReadAfterServiceStart()
        {
            var key = Guid.NewGuid().ToString();
            Assert.IsNull(FailoverClusterNodeEventCollector.GetFrom(key, 1, Start.AddDays(-2), Start), "Read before the service restarted");
            Assert.IsNull(FailoverClusterNodeEventCollector.GetFrom(key, 1, Start.AddDays(-2), Start.AddMinutes(2)));
            Assert.AreEqual(Start.AddMinutes(-20), FailoverClusterNodeEventCollector.GetFrom(key, 2, Start.AddMinutes(10), Start.AddMinutes(11)), "A new start");
            Assert.IsNotNull(FailoverClusterNodeEventCollector.GetFrom(Guid.NewGuid().ToString(), 1, Start.AddHours(-23), Start), "Recent enough to have been missed");
        }

        /// <summary>This computer isn't in a cluster, but its System log has the same format</summary>
        [TestMethod]
        public void EventLogApiReads()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows only");
                return;
            }
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            FailoverClusterNodeEventCollector.ReadEventLog(dt, Environment.MachineName, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-1));
            foreach (System.Data.DataRow row in dt.Rows)
            {
                Assert.AreEqual("System log", row["EventName"]);
                Assert.IsTrue((DateTime)row["EventTime"] >= DateTime.UtcNow.AddDays(-30.1) && (DateTime)row["EventTime"] <= DateTime.UtcNow.AddDays(7));
                Assert.IsTrue((int)row["EventID"] is 41 or 6008 or 1074 or 19 or 6005 || (string)row["Component"] is "FailoverClustering" or "disk" or "iScsiPrt" or "Service Control Manager");
            }
        }

        [TestMethod]
        public void WmiQueryRuns()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows only");
                return;
            }
            using var session = CimSession.Create(null);
            try
            {
                var events = session.QueryInstances(@"root\cimv2", "WQL", FailoverClusterNodeEventCollector.BuildWmiQuery(DateTime.UtcNow.AddDays(-7), DateTime.UtcNow)).ToList();
                foreach (var ev in events)
                {
                    Assert.IsInstanceOfType<DateTime>(ev.CimInstanceProperties["TimeGenerated"].Value);
                    Assert.IsInstanceOfType<string>(ev.CimInstanceProperties["SourceName"].Value);
                    Assert.IsTrue(Convert.ToInt32(ev.CimInstanceProperties["EventCode"].Value) > 0);
                    Assert.IsTrue(Convert.ToInt32(ev.CimInstanceProperties["EventType"].Value) > 0);
                }
            }
            catch (CimException ex)
            {
                Assert.Inconclusive("WMI isn't available: " + ex.Message);
            }
        }
    }
}
