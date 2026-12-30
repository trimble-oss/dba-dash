using DBADashWeb.Data;
using DBADashWeb.Security;
using DBADashWeb.Setup;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>What setup does in the repository</summary>
public partial class RepositorySqlTests
{
    [TestMethod]
    public async Task Setup_GivesTheServiceItsRole()
    {
        const string login = @"NT AUTHORITY\LOCAL SERVICE";
        var existed = Query($"SELECT 1 WHERE SUSER_ID(N'{login}') IS NOT NULL").Rows.Count > 0;
        try
        {
            var info = await SetupRepository.TestAsync(ConnectionStringFor(Database));
            Assert.IsTrue(info.IsReady);
            Assert.IsTrue(info.IsOwner);
            Assert.IsFalse(await SetupRepository.HasRoleAsync(ConnectionStringFor(Database), login));

            var sql = SetupRepository.GrantToWindowsLogin(Database, login);
            await SetupRepository.RunAsync(ConnectionStringFor(Database), sql);
            await SetupRepository.RunAsync(ConnectionStringFor(Database), sql); // Setup can be run again

            Assert.IsTrue(await SetupRepository.HasRoleAsync(ConnectionStringFor(Database), login));
            Assert.AreEqual(1, Query($"SELECT 1 FROM sys.database_role_members WHERE member_principal_id = USER_ID(N'{login}')").Rows.Count, "Nothing but WebApp");
        }
        finally
        {
            Execute($"IF USER_ID(N'{login}') IS NOT NULL DROP USER [{login}];" + (existed ? null : $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];"));
        }
    }

    [TestMethod]
    public async Task Setup_OnlyAddsAccessToStartWith()
    {
        Execute("DELETE Web.AccessVersion");
        AccessMember[] people = [new("S-1-5-21-1", @"DOMAIN\Everyone", true)];

        Assert.IsTrue(await SetupRepository.AddFirstAccessAsync(ConnectionStringFor(Database), people, @"DOMAIN\admin"));
        Assert.IsFalse(await SetupRepository.AddFirstAccessAsync(ConnectionStringFor(Database), people, @"DOMAIN\admin"), "Access could have been changed since");

        var profile = (await new AccessStore(connections).GetAsync(default)).Profiles.Single();
        Assert.AreEqual("WebReadOnly", profile.DatabaseUser);
        Assert.IsEmpty(AccessRules.Problems([profile]));
    }

    [TestMethod]
    public async Task Setup_WithASqlLogin_ChecksItsRole()
    {
        if (!hasLogin) Assert.Inconclusive("The server doesn't allow SQL logins");
        var info = await SetupRepository.TestAsync(appConnectionString);

        Assert.IsTrue(info.IsReady);
        Assert.IsFalse(info.IsOwner);
        Assert.IsTrue(info.CanUseWeb);
        Assert.AreEqual("web_service", info.UserName);
    }
}
