namespace DBADashWeb.Security;

/// <summary>
/// Something that is done on the monitored instances, by sending a message to the DBA Dash service.  Each access profile has a list of the ones
/// it allows, for its own instances.  They aren't part of a permission level, which is only for what is in the repository.
/// </summary>
/// <param name="Id">What access profiles have in them</param>
/// <param name="DatabaseUser">
/// The user in the repository database that the message is sent as, and nothing else is done as.  It has the roles for the message and no others, which let it log what it is for.
/// The web app can't be it until someone grants that to the WebApp role, so whoever looks after the repository decides what the web app can do.
/// </param>
public sealed record InstanceAction(string Id, string Name, string Description, string DatabaseUser)
{
    /// <summary>For messages that the repository only wants the Messaging role for</summary>
    public const string MessagingUser = "WebMessaging";

    public static readonly InstanceAction Collect = new("Collect", "Collect now", "Run a collection straight away, instead of waiting for its schedule", MessagingUser);

    public static readonly InstanceAction Read = new("Read", "Read from the instances", "Live query plans, Query Store and the current definitions of tables.  These have query text and values that might not be in the repository", MessagingUser);

    /// <summary>These change something on the instance, so each has a user of its own to be allowed separately, and is logged in the repository</summary>
    public static readonly InstanceAction Jobs = new("Jobs", "Start and stop jobs", "SQL Server Agent jobs, from Job Status and Running Jobs.  Only the jobs that the DBA Dash service allows", "WebJobs");

    public static readonly InstanceAction KillSession = new("KillSession", "Kill sessions", "End a session in a recent Running Queries snapshot, which rolls back what it was doing", "WebKillSession");

    public static readonly InstanceAction ForcePlans = new("ForcePlans", "Force query plans", "Force and unforce plans in Query Store.  They need to read from the instances too, to see them", "WebPlanForcing");

    public static readonly IReadOnlyList<InstanceAction> All = [Collect, Read, Jobs, KillSession, ForcePlans];


    public static InstanceAction? Find(string? id) => All.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));

    /// <summary>Is it one of the users that messages are sent as?  People can't be given one as their permission level.</summary>
    public static bool IsActionUser(string databaseUser) => All.Any(a => string.Equals(a.DatabaseUser, databaseUser.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>What has to be run in the repository for the web app to be able to send messages as a user</summary>
    public static string GrantFor(string databaseUser) => $"GRANT IMPERSONATE ON USER::{databaseUser} TO WebApp";
}
