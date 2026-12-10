using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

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
            Assert.ThrowsExactly<InvalidOperationException>(() => SecurityConfigWmi.BrowserStartType(1, 3u));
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

        /// <summary>No instances is NULL, as SQLSecurityConfig.sql has it (LocalDB on its own)</summary>
        [TestMethod]
        public void InstalledInstanceCount()
        {
            Assert.IsNull(SecurityConfigWmi.InstalledInstanceCount(0));
            Assert.AreEqual(3, SecurityConfigWmi.InstalledInstanceCount(3));
        }
    }
}
