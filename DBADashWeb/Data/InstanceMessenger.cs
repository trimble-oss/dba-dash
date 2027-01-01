using DBADash;
using DBADash.Messaging;
using DBADashWeb.Security;
using DBADashWeb.Tree;
using System.Collections.Concurrent;
using System.Data;

namespace DBADashWeb.Data;

/// <summary>An instance to send a message about, as the repository has it</summary>
/// <param name="DatabaseName">One of its own databases, or null for all of them</param>
/// <param name="UtcOffsetMinutes">When it was last collected</param>
public sealed record MessageTarget(string ConnectionID, string? DatabaseName, int UtcOffsetMinutes, int ImportAgentID, DBADashAgent ImportAgent, DBADashAgent CollectAgent)
{
    public bool IsEnabled => ImportAgent.MessagingEnabled && CollectAgent.MessagingEnabled;
}

/// <param name="Message">What the service said</param>
/// <param name="Disabled">What wasn't collected because it is turned off, and could be anyway</param>
public sealed record CollectResult(string Message, bool IsDone, IReadOnlyList<string> Disabled);

/// <summary>
/// Does things on the monitored instances for the person using the page, by sending messages to the DBA Dash service.  Everything is checked here,
/// each time: that a profile of theirs allows it, for that instance, and that the web app has been allowed to.  Messages are made from what the
/// repository has for the instance, and the service only knows that they came from the web app, so what is asked for is logged here.  Changes
/// to an instance are logged in the repository too.
/// </summary>
public sealed class InstanceMessenger(UserSession session, Repository repository, InstanceScopes scopes, AvailableActions available, ServiceMessages service, ChangeLog log, RecentCollections recent, WorkLimits limits, ILogger<InstanceMessenger> logger)
{
    private const int CollectLifetimeSeconds = 600;

    /// <summary>How long the service has to start on a change, so that one isn't made long after it was asked for</summary>
    internal int ChangeLifetimeSeconds { get; set; } = 60;

    /// <summary>System sessions are up to this</summary>
    public const int LastSystemSession = 50;

    /// <summary>What a session was doing before this could well be over.  The service checks that it is still the same request too</summary>
    public static readonly TimeSpan KillWithin = TimeSpan.FromMinutes(5);

    /// <summary>These are part of other collections, or have to be collected in order</summary>
    private static readonly HashSet<string> NotOnTheirOwn = new(StringComparer.OrdinalIgnoreCase) { "QueryPlans", "QueryText", "SlowQueries", "SlowQueriesStats", "InternalPerformanceCounters", "SessionWaits", "RunningQueriesCursors" };

    public static bool CanCollect(string collection) => !NotOnTheirOwn.Contains(collection);

    /// <summary>The instances with what to offer the person for each of them</summary>
    public async Task<List<InstanceRow>> WithActionsAsync(IEnumerable<InstanceRow> instances)
    {
        var access = await session.GetAccessAsync();
        var allowed = new HashSet<InstanceAction>();
        foreach (var action in InstanceAction.All)
        {
            if (access.Has(action) && await available.IncludesAsync(action)) allowed.Add(action);
        }
        if (allowed.Count == 0) return instances.ToList();
        var (kill, forcePlans) = allowed.Contains(InstanceAction.KillSession) || allowed.Contains(InstanceAction.ForcePlans) ? await repository.GetAllowedChangesAsync() : (new HashSet<int>(), new HashSet<int>());
        var marked = new List<InstanceRow>();
        foreach (var instance in instances)
        {
            marked.Add(!instance.HasMessaging ? instance : instance with
            {
                CanRead = await CanAsync(InstanceAction.Read),
                CanCollect = await CanAsync(InstanceAction.Collect),
                CanRunJobs = !instance.IsAzure && await CanAsync(InstanceAction.Jobs),
                CanKillSessions = kill.Contains(instance.InstanceID) && await CanAsync(InstanceAction.KillSession),
                CanForcePlans = forcePlans.Contains(instance.InstanceID) && await CanAsync(InstanceAction.ForcePlans)
            });

            async Task<bool> CanAsync(InstanceAction action) => allowed.Contains(action) && await scopes.CanAsync(access, action, instance.InstanceID);
        }
        return marked;
    }

    /// <summary>Reads something from an instance</summary>
    /// <param name="database">Null for all of the instance's databases</param>
    /// <param name="create">Makes the message, for the connection and database it is given</param>
    /// <returns>What the service sent back</returns>
    /// <exception cref="MessageException">It couldn't be read</exception>
    public async Task<DataSet> ReadAsync(int instanceID, string? database, Func<MessageTarget, MessageBase> create, CancellationToken token) =>
        (await AskAsync(InstanceAction.Read, instanceID, database, create, null, true, null, token)).Data ?? throw new MessageException("The DBA Dash service returned nothing.");

    /// <summary>Runs collections on an instance.  It carries on if the person leaves the page.</summary>
    /// <param name="evenIfDisabled">Whether to run ones that are turned off</param>
    public async Task<CollectResult> CollectAsync(int instanceID, IEnumerable<string> collections, bool evenIfDisabled, Action<string>? progress, CancellationToken token)
    {
        var types = collections.Where(CanCollect).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (types.Count == 0) throw new MessageException("This can't be collected on its own.");
        var reply = await AskAsync(InstanceAction.Collect, instanceID, null, target => new CollectionMessage(types, target.ConnectionID) { IgnoreDisabledSchedule = evenIfDisabled, Lifetime = CollectLifetimeSeconds },
            (_, _) => { recent.Start(instanceID, types); return Task.CompletedTask; }, false, progress, token);
        var disabled = reply.DisabledCollections ?? [];
        if (disabled.Count > 0) recent.Forget(instanceID, disabled);
        // As in the Windows app: what is turned off by configuration has nothing to read, except deadlocks, which are in system_health
        var pointless = (reply.ConfigurationDisabledCollections ?? []).Where(c => !string.Equals(c, nameof(CollectionType.Deadlocks), StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new CollectResult(reply.Message, reply.Type == ResponseMessage.ResponseTypes.Success, evenIfDisabled ? [] : disabled.Where(d => !pointless.Contains(d) && types.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList());
    }

    /// <summary>Ends a session, if it is still running what it was in the snapshot</summary>
    /// <returns>What to tell the person</returns>
    /// <exception cref="MessageException">It wasn't done</exception>
    public async Task<string> KillSessionAsync(int instanceID, DateTime snapshotUtc, int sessionID)
    {
        if (sessionID <= LastSystemSession) throw new MessageException("A system session can't be killed.");
        if (DateTime.UtcNow - snapshotUtc > KillWithin) throw new MessageException($"This snapshot is more than {KillWithin.TotalMinutes:0} minutes old.  Get the latest one, to see whether the session is still running.");
        var found = await repository.GetSnapshotSessionAsync(instanceID, snapshotUtc, sessionID) ?? throw new MessageException("This session isn't in the snapshot any more.");
        if (found.LoginName == null || found.StartTimeUtc == null) throw new MessageException("The snapshot doesn't have what is needed to be sure that it is still the same session.");
        await ChangeAsync(InstanceAction.KillSession, instanceID, null, target => new KillSessionMessage
        {
            ConnectionID = target.ConnectionID, SessionID = sessionID, ExpectedLoginName = found.LoginName, ExpectedStartTimeUtc = found.StartTimeUtc, Lifetime = ChangeLifetimeSeconds
        }, ChangeLogEntry.KillSession(found));
        return $"Session {sessionID} was killed.  Large transactions can take a while to roll back.";
    }

    /// <summary>Starts a SQL Server Agent job, or stops it</summary>
    /// <param name="step">The step to start from, or null for the first</param>
    /// <returns>What to tell the person</returns>
    /// <exception cref="MessageException">It wasn't done</exception>
    public async Task<string> RunJobAsync(int instanceID, Guid jobID, bool start, string? step)
    {
        var job = await repository.GetJobAsync(instanceID, jobID) ?? throw new MessageException("The instance doesn't have this job any more.");
        if (step != null && (!start || job.Steps.All(s => s.Name != step))) throw new MessageException("The job doesn't have this step any more.");
        var reply = await ChangeAsync(InstanceAction.Jobs, instanceID, null, target => new AgentJobExecutionMessage
        {
            ConnectionID = target.ConnectionID, JobId = jobID, StepName = step ?? string.Empty, JobAction = start ? AgentJobExecutionMessage.JobActions.StartJob : AgentJobExecutionMessage.JobActions.StopJob, Lifetime = ChangeLifetimeSeconds
        }, ChangeLogEntry.RunJob(job, start, step));
        return reply.Data?.Tables["RunJobMessages"] is { Rows: [var said, ..] } && said[0] is string { Length: > 0 } text ? text : $"Job '{job.Name}' was asked to {(start ? "start" : "stop")}.";
    }

    /// <summary>Has Query Store always use a plan for its query, or stop doing that</summary>
    /// <returns>What to tell the person</returns>
    /// <exception cref="MessageException">It wasn't done</exception>
    public async Task<string> ForcePlanAsync(StoredPlan plan, bool force, string? notes)
    {
        await ChangeAsync(InstanceAction.ForcePlans, plan.InstanceID, plan.Database, target => new QueryStorePlanForcingMessage
        {
            ConnectionID = target.ConnectionID, DatabaseName = target.DatabaseName, QueryID = plan.QueryID, PlanID = plan.PlanID, Lifetime = ChangeLifetimeSeconds,
            PlanForcingOperation = force ? QueryStorePlanForcingMessage.PlanForcingOperations.Force : QueryStorePlanForcingMessage.PlanForcingOperations.Unforce
        }, ChangeLogEntry.ForcePlan(plan, force, notes));
        return $"Plan {plan.PlanID} {(force ? "is" : "isn't")} forced for query {plan.QueryID}{(force ? null : " any more")}.";
    }

    /// <summary>Changes something on an instance.  It carries on if the person leaves the page, so that how it went is always logged.</summary>
    private async Task<ResponseMessage> ChangeAsync(InstanceAction action, int instanceID, string? database, Func<MessageTarget, MessageBase> create, ChangeLogEntry entry)
    {
        Guid? logged = null;
        try
        {
            var reply = await AskAsync(action, instanceID, database, create, async (message, access) =>
            {
                await log.AddAsync(action, entry, message.Id, access.UserName, CancellationToken.None);
                logged = message.Id;
            }, false, null, CancellationToken.None);
            await log.UpdateAsync(action, entry, logged!.Value, null);
            return reply;
        }
        catch (Exception ex) when (logged != null)
        {
            var unknown = ex is not MessageException or NoReplyException;
            await log.UpdateAsync(action, entry, logged.Value, unknown ? "Unknown.  There was no reply from the service" : ex.Message);
            if (ex is NoReplyException) throw new MessageException(ex.Message + "  This might have been done: check before you try again.");
            throw;
        }
    }

    /// <param name="starting">Runs once everything else has been checked.  It can still refuse</param>
    /// <param name="cancels">Whether the service should stop if the person stops waiting</param>
    private async Task<ResponseMessage> AskAsync(InstanceAction action, int instanceID, string? database, Func<MessageTarget, MessageBase> create, Func<MessageBase, UserAccess, Task>? starting, bool cancels, Action<string>? progress, CancellationToken token)
    {
        using var turn = await limits.StartMessageAsync((await CheckAsync()).UserName, token);
        // That can take minutes, and their access or the instance can have changed
        var access = await CheckAsync();
        if (!await available.IncludesAsync(action)) throw new MessageException("The web app isn't allowed to send this to the DBA Dash service.  An administrator can see why on the Access page.");
        var target = await repository.GetMessageTargetAsync(instanceID, database, token) ?? throw new MessageException("This instance isn't in DBA Dash any more, or doesn't have this database.");
        if (!target.IsEnabled) throw new MessageException("Messaging isn't enabled in the DBA Dash service for this instance.");

        var message = create(target);
        if ((message as IConnectionMessage)?.ConnectionID != target.ConnectionID) throw new InvalidOperationException("The message isn't for the instance that was checked.");
        message.CollectAgent = target.CollectAgent;
        message.ImportAgent = target.ImportAgent;
        message.Id = Guid.NewGuid();

        if (starting != null) await starting(message, access);
        logger.LogInformation("{UserName} sent {MessageType} for {ConnectionID}, database {Database}", access.UserName, message.GetType().Name, target.ConnectionID, target.DatabaseName);
        // Away from the page's thread, as what comes back can be large
        var reply = await Task.Run(() => service.AskAsync(action.DatabaseUser, target.ImportAgentID, message, cancels, progress, token), token);
        logger.LogInformation("{MessageType} {MessageId} for {UserName}: {Result} {Reply}", message.GetType().Name, message.Id, access.UserName, reply.Type, reply.Message);
        return reply.Type is ResponseMessage.ResponseTypes.Success or ResponseMessage.ResponseTypes.Warning ? reply : throw new MessageException(string.IsNullOrWhiteSpace(reply.Message) ? "The DBA Dash service couldn't do this." : reply.Message);

        async Task<UserAccess> CheckAsync()
        {
            var now = await session.GetAccessAsync();
            if (await scopes.CanAsync(now, action, instanceID)) return now;
            logger.LogWarning("{UserName} was refused {Action} on instance {InstanceID}, which their access doesn't include", now.UserName, action.Id, instanceID);
            throw new InstanceAccessException("You don't have access to do this on this instance.");
        }
    }
}

/// <summary>Which actions the web app has been allowed to do, by being given the database users for them.  Looked up again every minute.</summary>
public sealed class AvailableActions(IAccessStore store, TimeProvider time)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(1);

    private volatile Entry? entry;

    private sealed record Entry(Task<IReadOnlyList<string>> Users, DateTimeOffset Expires);

    public async Task<bool> IncludesAsync(InstanceAction action)
    {
        var current = entry;
        if (current == null || current.Expires <= time.GetUtcNow() || current.Users.IsFaulted) entry = current = new Entry(store.GetDatabaseUsersAsync(CancellationToken.None), time.GetUtcNow() + KeepFor);
        return (await current.Users).Contains(action.DatabaseUser, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Stops a collection from being run on an instance again straight away, by anyone</summary>
public sealed class RecentCollections(TimeProvider time)
{
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(30);

    /// <summary>These show what is happening now, so are worth running again</summary>
    private static readonly HashSet<string> Anytime = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(CollectionType.RunningQueries), nameof(CollectionType.AvailabilityGroups), nameof(CollectionType.AvailabilityReplicas), nameof(CollectionType.DatabasesHADR), nameof(CollectionType.RunningJobs), nameof(CollectionType.AGHealthEvents)
    };

    private readonly Dictionary<(int InstanceID, string Collection), DateTimeOffset> started = [];

    /// <exception cref="MessageException">One of them was run too recently, so none of them are</exception>
    public void Start(int instanceID, IReadOnlyList<string> collections)
    {
        lock (started)
        {
            var now = time.GetUtcNow();
            foreach (var old in started.Where(s => s.Value + Between <= now).Select(s => s.Key).ToList()) started.Remove(old);
            if (collections.FirstOrDefault(c => !Anytime.Contains(c) && started.ContainsKey(Key(instanceID, c))) is { } again) throw new MessageException($"{again} was collected for this instance less than {Between.TotalSeconds:0} seconds ago.");
            foreach (var collection in collections) started[Key(instanceID, collection)] = now;
        }
    }

    /// <summary>They weren't run after all</summary>
    public void Forget(int instanceID, IEnumerable<string> collections)
    {
        lock (started)
        {
            foreach (var collection in collections) started.Remove(Key(instanceID, collection));
        }
    }

    private static (int, string) Key(int instanceID, string collection) => (instanceID, collection.ToUpperInvariant());
}
