using DBADashWeb.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

[TestClass]
public class VersionTests
{
    private static VersionNotice? Notice(string app, string repository, bool isAdministrator = true, bool isUpgrading = false) =>
        VersionNotice.For(new RepositoryVersion(Version.Parse(repository), isUpgrading), Version.Parse(app), isAdministrator);

    [TestMethod]
    [DataRow("4.28.1.0", "4.28.1")]
    [DataRow("4.28.0.0", "4.28.1")]
    [DataRow("4.28.1.0", "4.28.0")]
    public void SameVersion_SaysNothing(string app, string repository) => Assert.IsNull(Notice(app, repository));

    [TestMethod]
    public void OlderWebApp_IsTheOneToUpgrade()
    {
        var notice = Notice("4.28.1.0", "4.30")!;

        StringAssert.Contains(notice.Text, "The web app is version 4.28.1, and the repository is newer: 4.30.0.");
        StringAssert.Contains(notice.Text, "Upgrade the web app");
        StringAssert.EndsWith(notice.Command!, "-Tag 4.30.0", "The repository's version, which might not be the latest");
        Assert.IsNotNull(Notice("4.28.1", "5.0.0"));
        StringAssert.Contains(Notice("4.9.0", "4.10.0")!.Text, "newer", "Compared as numbers");
    }

    [TestMethod]
    public void NewerWebApp_NeedsTheServiceUpgraded()
    {
        var notice = Notice("4.29.0.0", "4.28.1")!;

        StringAssert.Contains(notice.Text, "The web app is version 4.29.0, and the repository is older: 4.28.1.");
        StringAssert.Contains(notice.Text, "Upgrade the DBA Dash service to 4.29.0");
        Assert.IsNull(notice.Command);
    }

    [TestMethod]
    public void OtherPeople_AreToldWhoToAsk()
    {
        var notice = Notice("4.28.1", "4.29.0", isAdministrator: false)!;

        Assert.IsNull(notice.Command);
        StringAssert.Contains(notice.Text, "Ask whoever looks after DBA Dash");
        Assert.AreEqual(notice, Notice("4.28.1", "4.29.0", isAdministrator: false), "Closing it closes it until it says something else");
    }

    [TestMethod]
    public void WhileTheRepositoryIsUpgraded_ThatIsWhatItSays()
    {
        StringAssert.Contains(Notice("4.29.0", "4.28.1", isUpgrading: true)!.Text, "being upgraded");
        Assert.IsNull(VersionNotice.For(null, new Version(4, 28, 1), true), "It couldn't be read");
    }
}
