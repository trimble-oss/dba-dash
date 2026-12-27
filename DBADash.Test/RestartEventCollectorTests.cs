using DBADash.EventLogs;
using Microsoft.Management.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Test
{
    [TestClass]
    public class RestartEventCollectorTests
    {
        private static readonly DateTime Start = new(2026, 12, 20, 17, 21, 42, DateTimeKind.Utc);
        private const string Service = "MSSQL$SQL1";
        private const string Updates = "Microsoft-Windows-WindowsUpdateClient";

        private static bool Add(DataTable dt, string eventName, string source, int id, string? message = null, string? service = null, params string[] properties) =>
            RestartEventCollector.AddEvent(dt, Service, eventName, new WindowsEvent(source, id, Start, dt.Rows.Count + 1, message, null, properties,
                service == null ? null : System.Text.Encoding.Unicode.GetBytes(service + "\0")));

        [TestMethod]
        public void OnlyEventsThatExplainARestart()
        {
            var dt = RestartEventCollector.CreateTable();
            const string system = RestartEventCollector.SystemEventName, application = RestartEventCollector.ApplicationEventName, scm = "Service Control Manager";
            Assert.IsTrue(Add(dt, system, "EventLog", 6005));
            Assert.IsTrue(Add(dt, system, "EventLog", 6008));
            Assert.IsTrue(Add(dt, system, "Microsoft-Windows-Kernel-Power", 41));
            Assert.IsFalse(Add(dt, system, "Other", 41), "Same ID from a different source");
            Assert.IsFalse(Add(dt, system, "EventLog", 6013), "Uptime");

            Assert.IsTrue(Add(dt, system, scm, 7034, "Der Dienst wurde unerwartet beendet.", Service));
            Assert.IsFalse(Add(dt, system, scm, 7034, "Another instance", "MSSQLSERVER"));
            Assert.IsFalse(Add(dt, system, scm, 7034, "Another service of this instance", "MSSQLLaunchpad$SQL1"));
            Assert.IsFalse(Add(dt, system, scm, 7036, "Entered the running state", Service));
            Assert.IsFalse(Add(dt, system, scm, 7031, "No service name"));

            Assert.IsTrue(Add(dt, application, Service, 17148));
            Assert.IsTrue(Add(dt, application, Service, 17147));
            Assert.IsTrue(Add(dt, application, Service, 6006, "Server shut down by request from login LAB\\David."));
            Assert.IsFalse(Add(dt, application, "MSSQLSERVER", 17148), "Another instance");
            Assert.IsFalse(Add(dt, application, "Microsoft-Windows-Winlogon", 6006), "Same ID from a different source");
            Assert.IsFalse(Add(dt, application, Service, 17162), "SQL Server starting");
            Assert.IsTrue(Add(dt, application, "MsiInstaller", 1022, properties: ["SQL Server 2022 Database Engine Services", "Hotfix 4325 for SQL Server Database Services  Core Instance (64-bit) (KB5125472)", "(NULL)"]));
            Assert.AreEqual("Hotfix 4325 for SQL Server Database Services  Core Instance (64-bit) (KB5125472)", dt.Rows[7]["Message"]);
            Assert.IsFalse(Add(dt, application, "MsiInstaller", 1022, properties: ["SQL Server 2022 Database Engine Shared", "Hotfix 4325 (KB5125472)"]), "Shared by all instances");
            Assert.IsFalse(Add(dt, application, "MsiInstaller", 1022, properties: ["Microsoft Office", "Update (KB5000000)"]));
            Assert.IsFalse(Add(dt, application, "MsiInstaller", 1022, "No fields"));
            Assert.AreEqual(8, dt.Rows.Count);
            Assert.AreEqual("Kernel-Power", dt.Rows[2]["Component"]);
        }

        /// <summary>What Restart-Computer logs.  The code is used, as the text depends on the language of Windows</summary>
        [TestMethod]
        [DataRow("No title for this reason could be found", "0x80070015")]
        [DataRow("Kein Titel", "0x80070015")]
        public void UntitledReasonLeftOut(string reason, string code) => Assert.AreEqual((@"restarted by wmiprvse.exe on behalf of LAB\David", false),
            WindowsEventLog.DescribeRestart([@"C:\Windows\system32\wbem\wmiprvse.exe (S1)", "S1", reason, code, "restart", "", @"LAB\David"]));

        [TestMethod]
        public void RestartsAndUpdatesDescribed()
        {
            var dt = RestartEventCollector.CreateTable();
            Assert.IsTrue(Add(dt, RestartEventCollector.SystemEventName, "User32", 1074, "The process ...", null,
                @"C:\Windows\servicing\TrustedInstaller.exe (S1)", "S1", "Operating System: Upgrade (Planned)", "0x80020003", "restart", "", @"NT AUTHORITY\SYSTEM"));
            Assert.IsTrue(Add(dt, RestartEventCollector.SystemEventName, "User32", 1074, "The process ...", null,
                @"C:\Windows\System32\RuntimeBroker.exe (S1)", "S1", "Other (Unplanned)", "0x0", "restart", "", @"LAB\David"));
            Assert.IsTrue(Add(dt, RestartEventCollector.SystemEventName, Updates, 19, "Installation Successful", null, "2026-12 Cumulative Update (KB5070000)"));
            Assert.IsFalse(Add(dt, RestartEventCollector.SystemEventName, Updates, 19, null, null, "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602"));
            Assert.AreEqual("Windows Update", dt.Rows[0]["Component"]);
            Assert.AreEqual("User32", dt.Rows[1]["Component"]);
            Assert.AreEqual(@"restarted by RuntimeBroker.exe on behalf of LAB\David: Other (Unplanned)", dt.Rows[1]["Message"]);
            Assert.AreEqual("2026-12 Cumulative Update (KB5070000)", dt.Rows[2]["Message"]);
        }

        [TestMethod]
        public void ReadAgainForUpdatesAfterWindowsStarts()
        {
            var dt = RestartEventCollector.CreateTable();
            Assert.IsNull(RestartEventCollector.GetReadAgain(dt, Start), "Windows hasn't restarted");
            Add(dt, RestartEventCollector.SystemEventName, "EventLog", 6005);
            Assert.AreEqual(Start.AddMinutes(15), RestartEventCollector.GetReadAgain(dt, Start.AddMinutes(3)));
            Assert.IsNull(RestartEventCollector.GetReadAgain(dt, Start.AddMinutes(15)));
        }

        [TestMethod]
        public void FailureDescribed()
        {
            Assert.AreEqual("Gave up reading the event logs after trying for 24 hours: RPC server unavailable  Access denied",
                EventReadTracker.DescribeFailure(new AggregateException(new Exception("RPC server unavailable"), new Exception("Access denied"))));
        }

        /// <summary>The server does as much work for each attempt, so it gives up sooner than if it can't connect</summary>
        [TestMethod]
        public void GivesUpSoonerIfItTimesOut()
        {
            Assert.IsTrue(WindowsEventLog.IsQueryTimeout(TimeSpan.FromSeconds(60)));
            Assert.IsFalse(WindowsEventLog.IsQueryTimeout(TimeSpan.FromSeconds(21)));
            StringAssert.StartsWith(EventReadTracker.DescribeFailure(new TimeoutException("Slow")), "Gave up reading the event logs after trying 4 times: Slow");
            var tracker = new EventReadTracker();
            for (var i = 1; i <= 4; i++)
            {
                Assert.AreEqual(i == 4, tracker.RecordFailure("A", "TIMEOUT", 1, Start.AddMinutes(i), true), $"Attempt {i}");
                Assert.IsFalse(tracker.RecordFailure("A", "CONNECT", 1, Start.AddMinutes(i)));
            }
            Assert.IsFalse(tracker.RecordFailure("A", "CONNECT", 1, Start.AddMinutes(5), true), "The first timeout, once it could connect");
            Assert.IsTrue(tracker.RecordFailure("A", "CONNECT", 1, Start.AddHours(25)));
        }

        /// <summary>A shorter period is faster over WMI.  A server that was off for days is still read from when it was last seen, up to 7 days.</summary>
        [TestMethod]
        public void WmiFromLastSeen()
        {
            Assert.AreEqual(Start.AddDays(-7), RestartEventCollector.GetWmiFrom(Start, null));
            Assert.AreEqual(Start.AddHours(-26), RestartEventCollector.GetWmiFrom(Start, Start.AddHours(-1)));
            Assert.AreEqual(Start.AddHours(-97), RestartEventCollector.GetWmiFrom(Start, Start.AddHours(-72)));
            Assert.AreEqual(Start.AddDays(-7), RestartEventCollector.GetWmiFrom(Start, Start.AddDays(-10)));
            var tracker = new EventReadTracker();
            tracker.GetFrom("A", 1, Start.AddDays(-1), Start.AddHours(-1));
            Assert.IsFalse(tracker.IsLastSeenKnown("A"));
            tracker.GetFrom("A", 2, Start, Start.AddMinutes(3));
            Assert.IsTrue(tracker.IsLastSeenKnown("A"));
        }

        /// <summary>Formatting a message can be a call to the server, so it's not for events that are left out</summary>
        [TestMethod]
        public void OnlyWantedEventsAreFormatted()
        {
            var formatted = 0;
            var dt = RestartEventCollector.CreateTable();
            bool AddTerminated(string service) => RestartEventCollector.AddEvent(dt, Service, RestartEventCollector.SystemEventName,
                new WindowsEvent("Service Control Manager", 7034, Start, dt.Rows.Count + 1, null, null, [], System.Text.Encoding.Unicode.GetBytes(service + "\0")) { Describe = () => $"Message {++formatted}" });
            Assert.IsFalse(AddTerminated("Other"));
            Assert.AreEqual(0, formatted);
            Assert.IsTrue(AddTerminated(Service));
            Assert.AreEqual("Message 1", dt.Rows[0]["Message"]);
        }

        [TestMethod]
        [DataRow("SQL Server 2022 Database Engine Services", 16, true)]
        [DataRow("SQL Server 2019 Database Engine Services", 16, false)]
        [DataRow("SQL Server 2008 R2 Database Engine Services", 10, true)]
        [DataRow("SQL Server 2028 Database Engine Services", 18, true, DisplayName = "A version it doesn't know")]
        [DataRow("SQL Server 2019 Database Engine Services", null, true)]
        public void UpdatesForOtherVersionsLeftOut(string product, int? majorVersion, bool isIncluded) =>
            Assert.AreEqual(isIncluded ? "KB5125472" : null, WindowsEventLog.GetDatabaseEngineUpdate([product, "KB5125472"], majorVersion));

        /// <summary>
        /// This computer's logs, with the event log API and then over WMI.  Both find the same events: WMI only has whole seconds, so they're compared without the time.
        /// The end is a while ago, so that nothing is logged between the two.
        /// </summary>
        [TestMethod]
        public void BothWaysReadTheSameEvents()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows only");
                return;
            }
            var startTime = DateTime.UtcNow.AddHours(-1);
            var api = RestartEventCollector.CreateTable();
            RestartEventCollector.ReadEventLog(api, Environment.MachineName, "MSSQLSERVER", startTime);
            var wmi = RestartEventCollector.CreateTable();
            try
            {
                RestartEventCollector.ReadWMI(wmi, Environment.MachineName, "MSSQLSERVER", startTime, RestartEventCollector.GetWmiFrom(startTime, null));
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is CimException))
            {
                Assert.Inconclusive("WMI isn't available: " + ex.Message);
            }
            static List<string> Events(DataTable dt) => dt.Rows.Cast<DataRow>().Select(r => $"{r["EventName"]}|{r["Component"]}|{r["EventID"]}|{(r["EventID"] is 1074 or 19 or 1022 ? r["Message"] : null)}").OrderBy(e => e).ToList();
            Console.WriteLine(string.Join("\n", Events(api)));
            CollectionAssert.AreEqual(Events(api), Events(wmi));
        }
    }
}
