using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>Access profiles in the repository, and the permission levels that are created with it</summary>
public partial class RepositorySqlTests
{
    [TestMethod]
    public async Task AccessProfiles_AreKeptWithTheirHistory()
    {
        var store = new AccessStore(connections);
        Execute("DELETE Web.AccessVersion");
        Assert.AreSame(AccessVersion.None, await store.GetAsync(default));
        var profile = ByTags(["Team:Payments", "Env:Prod"], ["Team:Web"]);
        profile.Members = [new AccessMember("S-1-5-21-1", "DOMAIN\\O'Brien [team]", true)];

        var first = await store.SaveAsync([profile], "Added Test", "DOMAIN\\admin", 0, default);
        var read = await store.GetAsync(default);

        Assert.AreEqual(first.VersionID, read.VersionID);
        Assert.AreEqual(profile.Members[0], read.Profiles.Single().Members.Single());
        CollectionAssert.AreEqual(new[] { "Team:Payments", "Env:Prod" }, read.Profiles[0].TagScopes[0]);
        var second = await store.SaveAsync([], new string('x', 2000), "DOMAIN\\admin", first.VersionID, default);
        var late = await Assert.ThrowsAsync<SqlException>(() => store.SaveAsync([profile], "Added again", "DOMAIN\\other", first.VersionID, default));
        Assert.AreEqual(50000, late.Number, "Someone else's change isn't lost");
        Assert.AreEqual(second.VersionID, (await store.GetAsync(default)).VersionID);
        CollectionAssert.AreEqual(new[] { second.VersionID, first.VersionID }, (await store.GetHistoryAsync(default)).Select(h => h.VersionID).ToList());
        Assert.AreEqual(2, Query("SELECT 1 FROM dbo.UserActionLog WHERE action_type = 'WebAccess' AND user_name = 'DOMAIN\\admin' AND JSON_VALUE(details,'$.VersionID') IS NOT NULL").Rows.Count);
    }

    [TestMethod]
    public async Task PermissionLevels_AreTheUsersTheAppCanBe()
    {
        var levels = await new AccessStore(connections).GetDatabaseUsersAsync(default);

        CollectionAssert.IsSubsetOf(new[] { "WebReadOnly", "WebCustomReports", "WebSecurityReports", "web_read" }, levels.ToList());
        CollectionAssert.DoesNotContain(levels.ToList(), "dbo");
        CollectionAssert.DoesNotContain(levels.ToList(), "guest");
        if (hasLogin) CollectionAssert.DoesNotContain(levels.ToList(), "web_other", "It hasn't been given to the app");
    }

    /// <summary>What makes it safe to keep who has access in the same database as everything else</summary>
    [TestMethod]
    public async Task NoLevel_CanSeeOrChangeAccess()
    {
        foreach (var level in new[] { "WebReadOnly", "WebCustomReports", "WebSecurityReports", "web_app" })
        {
            foreach (var procedure in new[] { "Web.Access_Get", "Web.AccessHistory_Get", "Web.PermissionLevels_Get", "Web.Access_Upd" })
            {
                var denied = await Assert.ThrowsAsync<SqlException>(() => RepositoryFor(Everything(level)).QueryAsync(procedure, []));
                Assert.AreEqual(229, denied.Number, $"{level} {procedure}: {denied.Message}");
            }
            Assert.AreEqual(0, Query($"EXECUTE AS USER = '{level}'; SELECT HAS_PERMS_BY_NAME('Web.AccessVersion','OBJECT','SELECT') AS Allowed; REVERT;").Rows[0][0]);
        }
    }

    [TestMethod]
    public async Task StandardLevels_HaveTheirRoles()
    {
        async Task<string> RolesAsync(string level) => string.Join(",", (await RepositoryFor(Everything(level)).GetUserAsync()).Roles.Where(r => r != "public").Order(StringComparer.Ordinal));

        Assert.AreEqual("AppReadOnly", await RolesAsync("WebReadOnly"));
        Assert.AreEqual("AppReadOnly,RunUserReports", await RolesAsync("WebCustomReports"));
        Assert.AreEqual("AppReadOnly,RunUserReports,SecurityReports", await RolesAsync("WebSecurityReports"));
    }

    [TestMethod]
    public void TheAppsOwnLogin_HasNoData()
    {
        if (!hasLogin) Assert.Inconclusive("The server doesn't allow SQL logins, so the app has the login of whoever runs the tests");
        var allowed = Query("""
            EXECUTE AS USER = 'web_service';
            SELECT HAS_PERMS_BY_NAME('dbo.Instances','OBJECT','SELECT') + HAS_PERMS_BY_NAME('dbo.Instances_Get','OBJECT','EXECUTE') + HAS_PERMS_BY_NAME('Web.AccessVersion','OBJECT','SELECT') + HAS_PERMS_BY_NAME('dbo.UserActionLog_Add','OBJECT','EXECUTE') AS Allowed;
            REVERT;
            """);
        Assert.AreEqual(0, allowed.Rows[0][0]);
    }
}
