using DBADashWeb.Data;
using DBADashWeb.Security;
using DBADashWeb.Setup;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>Reading which version the repository is</summary>
public partial class RepositorySqlTests
{
    private static VersionCheck Versions(string databaseUser) =>
        new(connections, Options.Create(new AccessOptions { Administrators = { DatabaseUser = databaseUser } }), TimeProvider.System, NullLogger<VersionCheck>.Instance);

    [TestMethod]
    public async Task Version_IsReadWithTheLowestLevel()
    {
        var expected = Version.Parse((string)Query("SELECT TOP(1) Version FROM dbo.DBVersionHistory ORDER BY DeployDate DESC").Rows[0][0]);

        var version = await Versions("web_read").GetAsync();

        Assert.AreEqual(new RepositoryVersion(expected, false), version);
        Assert.IsNull(VersionNotice.For(version, VersionNotice.App, true), "Built together");
        Assert.IsNull(await Versions("web_other").GetAsync(), "Without permission it isn't known, and pages still work");
        // As the app's own login, which can't read it itself
        Assert.AreEqual(expected, (await SetupRepository.TestAsync(appConnectionString)).Version?.Version);
        Assert.AreEqual(expected, (await SetupRepository.TestAsync(ConnectionStringFor(Database))).Version?.Version);
    }

    [TestMethod]
    public async Task UpgradeInProgress_IsSeen()
    {
        Execute("EXEC sys.sp_updateextendedproperty @name = N'IsDBUpgradeInProgress', @value = N'Y'");
        try
        {
            Assert.IsTrue((await Versions("web_read").GetAsync())!.IsUpgrading);
        }
        finally
        {
            Execute("EXEC sys.sp_updateextendedproperty @name = N'IsDBUpgradeInProgress', @value = N'N'");
        }
    }
}
