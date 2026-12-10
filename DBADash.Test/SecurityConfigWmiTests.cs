using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>
    /// What the collector makes of the StdRegProv results for SQL Browser's start mode and the installed instances (checks 51 and 67), where the
    /// SecurityConfig collection couldn't read the registry - see <see cref="SecurityConfigWmi"/>.  The same meaning as SQLSecurityConfig.sql.
    /// </summary>
    [TestClass]
    public class SecurityConfigWmiTests
    {
        private const string SqlKey = @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";

        /// <summary>The service's Start value is the start mode as BrowserStartType has it: 2 Automatic, 3 Manual, 4 Disabled</summary>
        [TestMethod]
        [DataRow(2u)]
        [DataRow(3u)]
        [DataRow(4u)]
        public void BrowserStartTypeIsTheStartValue(uint start)
        {
            Assert.AreEqual((int)start, SecurityConfigWmi.BrowserStartType(0, start));
        }

        /// <summary>No SQLBrowser key (or Start value): SQL Browser isn't installed - NULL, as xp_regread returns</summary>
        [TestMethod]
        public void BrowserNotInstalled()
        {
            Assert.IsNull(SecurityConfigWmi.BrowserStartType(2, null!));
            Assert.IsNull(SecurityConfigWmi.BrowserStartType(0, null!));
        }

        /// <summary>A start mode that couldn't be read mustn't look like SQL Browser isn't installed - the checks would pass</summary>
        [TestMethod]
        public void BrowserUnreadableThrows()
        {
            var ex = Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.BrowserStartType(5, null!));
            StringAssert.Contains(ex.Message, "(access denied)");
            Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.BrowserStartType(6, 3u));
        }

        /// <summary>An instance for each value under Instance Names; none where the key isn't there.  Anything else couldn't be read.</summary>
        [TestMethod]
        public void InstanceCount()
        {
            Assert.AreEqual(2, SecurityConfigWmi.InstanceCount(0, new[] { "MSSQLSERVER", "SQL2022" }, SqlKey));
            Assert.AreEqual(0, SecurityConfigWmi.InstanceCount(0, null!, SqlKey), "A key with no values");
            Assert.AreEqual(0, SecurityConfigWmi.InstanceCount(2, null!, SqlKey), "No key - not installed");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.InstanceCount(5, null!, SqlKey)).Message, SqlKey);
        }

        /// <summary>A DWORD that isn't there is the default (NULL); one that couldn't be read throws rather than look like the default</summary>
        [TestMethod]
        public void DWordValue()
        {
            Assert.AreEqual(1, SecurityConfigWmi.DWordValue(0, 1u, "K", "V"));
            Assert.IsNull(SecurityConfigWmi.DWordValue(2, null!, "K", "V"));
            Assert.IsNull(SecurityConfigWmi.DWordValue(0, null!, "K", "V"));
            Assert.IsNull(SecurityConfigWmi.DWordValue(1, null!, "K", "V"), "The key is there but the value isn't (NumErrorLogs not set)");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.DWordValue(5, null!, "K", "V")).Message, @"K\V");
        }

        /// <summary>Strings are trimmed, and blank is NULL as sys.dm_server_registry has it</summary>
        [TestMethod]
        public void StringValue()
        {
            Assert.AreEqual("1433", SecurityConfigWmi.StringValue(0, " 1433 ", "K", "V"));
            Assert.IsNull(SecurityConfigWmi.StringValue(0, "", "K", "V"));
            Assert.IsNull(SecurityConfigWmi.StringValue(2, null!, "K", "V"));
            Assert.IsNull(SecurityConfigWmi.StringValue(1, null!, "K", "V"), "The key is there but the value isn't");
            Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.StringValue(5, null!, "K", "V"));
        }

        /// <summary>The instance's key comes from its value under Instance Names\SQL - MSSQLSERVER for the default instance.  It must be there.</summary>
        [TestMethod]
        public void InstanceKey()
        {
            Assert.AreEqual("MSSQLSERVER", SecurityConfigWmi.RegistryInstanceName(null!));
            Assert.AreEqual("SQL2022", SecurityConfigWmi.RegistryInstanceName("SQL2022"));
            Assert.AreEqual(@"SOFTWARE\Microsoft\Microsoft SQL Server\MSSQL16.SQL2022\MSSQLServer",
                SecurityConfigWmi.MSSQLServerKey(SecurityConfigWmi.InstanceId(0, "MSSQL16.SQL2022", "SQL2022")));
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.InstanceId(2, null!, "SQL2022")).Message, "SQL2022");
            Assert.IsTrue(SecurityConfigWmi.IsLocalDB("LOCALDB#SH1234"));
            Assert.IsFalse(SecurityConfigWmi.IsLocalDB("MSSQLSERVER"));
        }

        /// <summary>Ports listened on, without duplicates or blanks; NULL where there are none</summary>
        [TestMethod]
        public void JoinPorts()
        {
            Assert.AreEqual("1433,1500", SecurityConfigWmi.JoinPorts(new[] { "1433", null!, " ", "1500", "1433" }, "TcpPort"));
            Assert.IsNull(SecurityConfigWmi.JoinPorts(new[] { "", null! }, "TcpPort"));
        }

        /// <summary>
        /// A list too long to store isn't cut short - it could end in 1433 where the port is 14330, or lose a 1433 - so the read fails instead.
        /// One that just fits is kept whole.
        /// </summary>
        [TestMethod]
        public void PortsTooLongThrow()
        {
            var ports = Enumerable.Range(10000, 40).Select(p => p.ToString()).ToList(); // 40 x 5 digits + 39 commas = 239
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.JoinPorts(ports, "TcpPort")).Message, "TcpPort");

            var fits = Enumerable.Range(10000, 33).Select(p => p.ToString()).ToList(); // 33 x 5 + 32 = 197
            Assert.AreEqual(197, SecurityConfigWmi.JoinPorts(fits, "TcpPort")!.Length);
        }

        /// <summary>A key with no subkeys, or that isn't there, has none</summary>
        [TestMethod]
        public void SubKeys()
        {
            CollectionAssert.AreEqual(new[] { "IP1", "IPAll" }, SecurityConfigWmi.SubKeys(0, new[] { "IP1", "IPAll" }, "K"));
            Assert.AreEqual(0, SecurityConfigWmi.SubKeys(2, null!, "K").Length);
            Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.SubKeys(5, null!, "K"));
        }

        /// <summary>No instances is NULL, as SQLSecurityConfig.sql has it (LocalDB on its own)</summary>
        [TestMethod]
        public void InstalledInstanceCount()
        {
            Assert.IsNull(SecurityConfigWmi.InstalledInstanceCount(0));
            Assert.AreEqual(3, SecurityConfigWmi.InstalledInstanceCount(3));
        }
    }
}
