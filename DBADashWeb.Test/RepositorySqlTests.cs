using DBADash;
using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Security.Claims;

namespace DBADashWeb.Test;

/// <summary>
/// The repository as different people see it, against SQL Server.  Uses the server in the DBADASH_TEST_SQL connection string, or LocalDB, as the
/// SQL tests in DBADash.Test do.  Where the server allows SQL logins the app connects with one that can only impersonate, as it should be set up.
/// </summary>
[TestClass]
[TestCategory("SqlServer")]
public partial class RepositorySqlTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("DBADASH_TEST_SQL") is { Length: > 0 } cs ? cs : null;
    private static readonly string Database = "DBADashWebTest_" + Guid.NewGuid().ToString("N");
    private static bool hasLogin;
    private static RepositoryConnections connections = null!;
    private static string appConnectionString = null!;
    private static Dictionary<string, int> ids = null!;

    private static string ConnectionStringFor(string database) =>
        new SqlConnectionStringBuilder(Server ?? @"Data Source=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=60") { InitialCatalog = database }.ConnectionString;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        try
        {
            using var master = new SqlConnection(ConnectionStringFor("master"));
            master.Open();
        }
        catch (SqlException ex) when (Server == null)
        {
            Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
        }
        new DacpacUtility.DacpacService().ProcessDacPac(ConnectionStringFor("master"), Database, FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);

        Execute("""
            CREATE USER web_read WITHOUT LOGIN; ALTER ROLE AppReadOnly ADD MEMBER web_read;
            CREATE USER web_app WITHOUT LOGIN; ALTER ROLE App ADD MEMBER web_app;
            CREATE USER [web o'brien]] x] WITHOUT LOGIN; ALTER ROLE AppReadOnly ADD MEMBER [web o'brien]] x];
            CREATE USER web_other WITHOUT LOGIN;
            INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,EngineEdition,Alias)
            VALUES('SQL1','SQL1',1,3,NULL),('SQL2','SQL2',1,3,'SQL1 looks like this'),('SQL3','SQL3',1,3,NULL),('az','az|DB1',1,5,NULL),('az','az|DB2',1,5,NULL);
            INSERT INTO dbo.Tags(TagName,TagValue) VALUES('Team','Payments'),('Team','Web'),('Env','Prod'),('Env','Test');
            INSERT INTO dbo.InstanceIDsTags(InstanceID,TagID)
            SELECT I.InstanceID,T.TagID
            FROM (VALUES('SQL1','Payments'),('SQL1','Prod'),('SQL2','Payments'),('SQL2','Test'),('SQL3','Web'),('SQL3','Prod')) V(Instance,Value)
            JOIN dbo.Instances I ON I.Instance = V.Instance
            JOIN dbo.Tags T ON T.TagValue = V.Value;
            INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,IsActive,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on)
            SELECT InstanceID,CASE WHEN EngineEdition = 5 THEN RIGHT(ConnectionID,3) ELSE 'Sales' END,5,GETUTCDATE(),1,0,0,0,0,0,0,0,0,0,0 FROM dbo.Instances;
            """);
        SetUpMessaging();
        // A procedure as someone might write for a custom report, that tries to get back to the app's own login
        Execute("CREATE PROC UserReport.GoBack(@InstanceID INT) AS REVERT; SELECT USER_NAME() AS UserName;");
        Execute("GRANT EXECUTE ON SCHEMA::UserReport TO web_read;");
        Execute(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ReportData.sql")));
        PlanData.Add(ConnectionStringFor(Database));
        CreateReports();
        ids = Query("SELECT ConnectionID, InstanceID FROM dbo.Instances").Rows.Cast<DataRow>().ToDictionary(r => (string)r[0], r => (int)r[1]);

        var app = new SqlConnectionStringBuilder(ConnectionStringFor(Database));
        hasLogin = (int)Query("SELECT CAST(SERVERPROPERTY('IsIntegratedSecurityOnly') AS INT)").Rows[0][0] == 0;
        if (hasLogin)
        {
            var password = Guid.NewGuid() + "Aa1!";
            Execute($"CREATE LOGIN [{Database}] WITH PASSWORD = '{password}'; CREATE USER web_service FOR LOGIN [{Database}]; ALTER ROLE WebApp ADD MEMBER web_service; GRANT IMPERSONATE ON USER::web_read TO web_service; GRANT IMPERSONATE ON USER::web_app TO web_service; {string.Concat(InstanceAction.All.Select(a => a.DatabaseUser).Distinct().Select(u => $"GRANT IMPERSONATE ON USER::{u} TO web_service; "))} GRANT IMPERSONATE ON USER::[web o'brien]] x] TO web_service;");
            (app.IntegratedSecurity, app.UserID, app.Password) = (false, Database, password);
        }
        appConnectionString = app.ConnectionString;
        app.MaxPoolSize = 1; // So a connection that comes back with someone else's access is noticed
        connections = new RepositoryConnections(new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:Repository", app.ConnectionString)]).Build(), NullLogger<RepositoryConnections>.Instance);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        try
        {
            SqlConnection.ClearAllPools();
            using var master = new SqlConnection(ConnectionStringFor("master"));
            master.Open();
            using var command = new SqlCommand($"IF DB_ID('{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END; IF SUSER_ID('{Database}') IS NOT NULL DROP LOGIN [{Database}];", master);
            command.ExecuteNonQuery();
        }
        catch (SqlException)
        {
            // The server wasn't available - nothing to clean up
        }
    }

    private static string FindDacpac()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "DBADash.sln"))) root = root.Parent;
        var build = Path.Combine(root!.FullName, "DBADashBuild");
        var dacpac = Directory.Exists(build) ? Directory.GetDirectories(build).Select(d => new FileInfo(Path.Combine(d, DBValidations.DACPackFile))).Where(f => f.Exists).MaxBy(f => f.LastWriteTimeUtc) : null;
        var newestSql = Directory.EnumerateFiles(Path.Combine(root.FullName, "DBADashDB"), "*.sql", SearchOption.AllDirectories).Max(File.GetLastWriteTimeUtc);
        if (dacpac != null && dacpac.LastWriteTimeUtc >= newestSql) return dacpac.FullName;
        const string message = "Build the DBADashDB project first.  There is no DACPAC in DBADashBuild, or it is older than the SQL files.";
        if (Server == null) Assert.Inconclusive(message);
        throw new AssertFailedException(message);
    }

    private static DataTable Query(string sql)
    {
        using var cn = new SqlConnection(ConnectionStringFor(Database));
        using var command = new SqlCommand(sql, cn);
        cn.Open();
        var table = new DataTable();
        using var reader = command.ExecuteReader();
        table.Load(reader);
        return table;
    }

    /// <summary>Removes what a test adds when it ends, as the others use the same database and can be run in any order</summary>
    private static Cleanup Afterwards(string sql) => new(sql);

    private sealed class Cleanup(string sql) : IDisposable
    {
        public void Dispose() => Execute(sql);
    }

    private static void Execute(string sql)
    {
        using var cn = new SqlConnection(ConnectionStringFor(Database));
        using var command = new SqlCommand(sql, cn);
        cn.Open();
        command.ExecuteNonQuery();
    }

    private sealed class SignedIn(Person? person) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new AccessIdentity("someone", null, person))));
    }

    private static Repository RepositoryFor(AccessProfile profile, double hours = 1, string user = "someone")
    {
        profile = profile.Copy();
        profile.Members = [TestAccess.User(user)];
        return RepositoryFor(new Person(user, Person.Set([user]), Person.Set([]), DateTimeOffset.UtcNow.AddHours(hours - new SignInOptions().SessionHours)), new TestAccess(profile));
    }

    private static Repository RepositoryFor(Person? person, IAccessStore access) => new(SessionFor(person, TestAccess.Resolver(access)), connections, Scopes(), new WorkLimits(), NullLogger<Repository>.Instance);

    private static UserSession SessionFor(Person? person, AccessResolver resolver) => new(new SignedIn(person), resolver, TimeProvider.System);

    private static InstanceScopes Scopes() => new(connections, TimeProvider.System, NullLogger<InstanceScopes>.Instance);

    private static AccessProfile Profile(string databaseUser = "web_read") => new() { Name = "Test", DatabaseUser = databaseUser };

    private static async Task<string> VisibleAsync(AccessProfile profile) =>
        string.Join(",", (await RepositoryFor(profile).GetInstancesAsync(null, null, [])).Rows.Cast<DataRow>().Select(r => (string)r["ConnectionID"]).Where(c => c != Monitored).Order());

    private static AccessProfile ByTags(params List<string>[] scopes)
    {
        var profile = Profile();
        profile.TagScopes = [.. scopes];
        return profile;
    }

    private static AccessProfile ByInstance(params string[] instances)
    {
        var profile = Profile();
        profile.Instances = [.. instances];
        return profile;
    }

    private static AccessProfile Everything(string databaseUser = "web_read")
    {
        var profile = Profile(databaseUser);
        profile.AllInstances = true;
        return profile;
    }

    [TestMethod]
    public async Task Instances_AreTheOnesInTheProfile()
    {
        Assert.AreEqual("az|DB1,az|DB2,SQL1,SQL2,SQL3", await VisibleAsync(Everything()), true);
        Assert.AreEqual("SQL1", await VisibleAsync(ByInstance("sql1")));
        Assert.AreEqual("az|DB1", await VisibleAsync(ByInstance("az|DB1")));
        Assert.AreEqual("az|DB1,az|DB2", await VisibleAsync(ByInstance("az")));
        Assert.AreEqual("", await VisibleAsync(ByInstance("Gone")));
        Assert.AreEqual("", await VisibleAsync(ByInstance("SQL1 looks like this")), "A display name can be changed in the Windows app");
    }

    [TestMethod]
    public async Task Tags_CombineAsAlertRulesDo()
    {
        Assert.AreEqual("SQL1,SQL2", await VisibleAsync(ByTags(["Team:Payments"])));
        Assert.AreEqual("SQL1", await VisibleAsync(ByTags(["Team:Payments", "Env:Prod"])), "Both have to match");
        Assert.AreEqual("SQL1,SQL3", await VisibleAsync(ByTags(["Team:Payments", "Team:Web", "Env:Prod"])), "Either team");
        Assert.AreEqual("SQL2,SQL3", await VisibleAsync(ByTags(["Team:Web"], ["Env:Test"])), "Either entry");
        Assert.AreEqual("SQL1", await VisibleAsync(ByTags(["Team:Payments", "Team:Gone", "Env:Prod"])));
        Assert.AreEqual("", await VisibleAsync(ByTags(["Team:Gone"])));
        Assert.AreEqual("", await VisibleAsync(ByTags(["Team:Payments", "Region:EU"])));
    }

    [TestMethod]
    public async Task TagList_HasNoTagsOfOtherInstances()
    {
        CollectionAssert.AreEquivalent(new[] { "Payments", "Prod" }, (await RepositoryFor(ByInstance("SQL1")).GetTagsAsync()).Select(t => t.Value).ToList());
        Assert.AreEqual(4, (await RepositoryFor(Everything()).GetTagsAsync()).Count);
        Assert.AreEqual(0, (await RepositoryFor(ByInstance("Gone")).GetTagsAsync()).Count);
    }

    [TestMethod]
    public async Task OtherInstances_CannotBeAskedFor()
    {
        var repository = RepositoryFor(ByInstance("SQL1"));
        var database = (int)Query($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {ids["SQL3"]}").Rows[0][0];

        Assert.AreEqual(1, (await repository.GetDatabasesAsync(ids["SQL1"])).Rows.Count);
        await Assert.ThrowsAsync<InstanceAccessException>(() => repository.GetDatabasesAsync(ids["SQL3"]));
        await Assert.ThrowsAsync<InstanceAccessException>(() => repository.QueryAsync("dbo.DatabasesByInstance_Get", []));
        await Assert.ThrowsAsync<InstanceAccessException>(() => repository.QueryAsync("dbo.DatabasesByInstance_Get", [new SqlParameter("@InstanceID", ids["SQL1"]), new SqlParameter("@DatabaseID", database)]));
        Assert.AreEqual(1, (await RepositoryFor(Everything()).GetDatabasesAsync(ids["SQL3"])).Rows.Count);
    }

    [TestMethod]
    public async Task Search_IsNotAPattern()
    {
        Assert.AreEqual(0, (await RepositoryFor(Everything()).GetInstancesAsync(null, "SQL_", [])).Rows.Count);
        Assert.AreEqual(3, (await RepositoryFor(Everything()).GetInstancesAsync(null, " SQL ", [])).Rows.Count);
    }

    /// <summary>dbo.Instances_Get builds a query, which was cut short once it was over 4000 characters</summary>
    [TestMethod]
    public async Task Grouping_Works()
    {
        var instances = await RepositoryFor(ByInstance("SQL1", "SQL3")).GetInstancesAsync(null, "SQL", ["Team", "Env"]);

        CollectionAssert.AreEqual(new[] { "SQL1:Payments/Prod", "SQL3:Web/Prod" }, instances.Rows.Cast<DataRow>().Select(r => $"{r["ConnectionID"]}:{r["TagGroup"]}/{r["TagGroup2"]}").ToList());
    }

    [TestMethod]
    public async Task DatabaseRoles_StillApply()
    {
        SqlParameter[] Tag() => [new("@Instance", "SQL1"), new("@TagName", "A"), new("@TagValue", "B")];

        var denied = await Assert.ThrowsAsync<SqlException>(() => RepositoryFor(Everything()).QueryAsync("dbo.InstanceTags_Add", Tag()));
        Assert.AreEqual(229, denied.Number, denied.Message);
        var user = await RepositoryFor(Everything("web_app")).GetUserAsync();
        CollectionAssert.Contains(user.Roles.ToList(), "App");
        CollectionAssert.DoesNotContain((await RepositoryFor(Everything()).GetUserAsync()).Roles.ToList(), "App");
        Assert.IsFalse(user.IsAdmin);
    }

    [TestMethod]
    public async Task Settings_AreThePersonsOwn()
    {
        await RepositoryFor(Everything(), user: "alice").SaveUserAsync("GMT Standard Time", "Dark");

        Assert.AreEqual("Dark", (await RepositoryFor(Everything(), user: "alice").GetUserAsync()).Theme);
        Assert.IsNull((await RepositoryFor(Everything(), user: "bob").GetUserAsync()).Theme);
    }

    [TestMethod]
    public async Task EndedSession_GetsNothing()
    {
        await Assert.ThrowsAsync<SessionEndedException>(() => RepositoryFor(Everything(), hours: -1).GetTagsAsync());
        var nobody = RepositoryFor(null, new TestAccess(Everything()));
        await Assert.ThrowsAsync<SessionEndedException>(() => nobody.GetTagsAsync());
    }

    /// <summary>There is one connection in the pool, so each of these gets the one before's.</summary>
    [TestMethod]
    public async Task Connection_IsOnlyEverThePersons()
    {
        async Task<string> UserAsync(string user, string sql = "")
        {
            await using var open = await connections.OpenAsync(user, CancellationToken.None);
            await using var command = new SqlCommand(sql + " SELECT USER_NAME()", open.Connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        Assert.AreEqual("web_read", await UserAsync("web_read"));
        Assert.AreEqual("web_app", await UserAsync("web_app"));
        Assert.AreEqual("web o'brien] x", await UserAsync("web o'brien] x"));
        // Neither a batch nor a procedure can get back to the app's own login
        try { Assert.AreEqual("web_read", await UserAsync("web_read", "REVERT;")); } catch (SqlException) { /* Refused */ }
        try
        {
            var result = await RepositoryFor(ByInstance("SQL1")).QueryAsync("UserReport.GoBack", [new SqlParameter("@InstanceID", ids["SQL1"])]);
            Assert.AreEqual("web_read", result.Rows[0][0]);
        }
        catch (SqlException) { /* Refused */ }
        await Assert.ThrowsAsync<SqlException>(() => UserAsync("web_read", "SELECT 1/0; THROW 50000,'Failed',1;"));
        Assert.AreEqual("web_app", await UserAsync("web_app"));
        // A connection someone's query broke
        await Assert.ThrowsAsync<SqlException>(() => UserAsync("web_read", "RAISERROR('x',20,1) WITH LOG;"));
        Assert.AreEqual("web_app", await UserAsync("web_app"));
    }

    [TestMethod]
    public async Task AppsOwnLogin_CanOnlyBeUsersItIsGiven()
    {
        if (!hasLogin) Assert.Inconclusive("The server only has Windows logins, so the app is connected as an administrator.");
        await Assert.ThrowsAsync<SqlException>(() => connections.OpenAsync("web_other", CancellationToken.None));
        await Assert.ThrowsAsync<SqlException>(() => connections.OpenAsync("dbo", CancellationToken.None));
    }
}
