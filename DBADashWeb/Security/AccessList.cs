namespace DBADashWeb.Security;

/// <summary>The access profiles after a change</summary>
/// <param name="VersionID">0 if access has never been set</param>
public sealed record AccessVersion(int VersionID, IReadOnlyList<AccessProfile> Profiles)
{
    public static readonly AccessVersion None = new(0, []);
}

public sealed record AccessChange(int VersionID, string Change, string ChangedBy, DateTime ChangedDateUtc);

/// <summary>Where the access profiles are kept</summary>
public interface IAccessStore
{
    Task<AccessVersion> GetAsync(CancellationToken token);

    /// <summary>The last changes, newest first</summary>
    Task<IReadOnlyList<AccessChange>> GetHistoryAsync(CancellationToken token);

    /// <summary>The database users that the web app can be: the permission levels it can give people, and the ones it can send messages as</summary>
    Task<IReadOnlyList<string>> GetDatabaseUsersAsync(CancellationToken token);

    /// <summary>Replaces the profiles, if they haven't been changed since a version</summary>
    Task<AccessVersion> SaveAsync(IReadOnlyList<AccessProfile> profiles, string change, string changedBy, int basedOnVersionID, CancellationToken token);
}

/// <summary>The access profiles couldn't be read, so nobody can be matched to them</summary>
public sealed class AccessUnavailableException(Exception reason) : Exception("DBA Dash can't read who has access at the moment.", reason);

/// <summary>
/// The access profiles in use.  Read again every so often, as they can be changed on another web server.  If they can't be read the last ones
/// carry on being used.
/// </summary>
public sealed class AccessList(IAccessStore store, TimeProvider time, ILogger<AccessList> logger)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TryAgainAfter = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim reading = new(1, 1);
    private readonly Lock changing = new();
    private volatile State state = new(null, null, DateTimeOffset.MinValue);

    private sealed record State(AccessVersion? Version, Exception? Error, DateTimeOffset ReadAgain);

    public async Task<AccessVersion> GetAsync()
    {
        if (state.ReadAgain <= time.GetUtcNow())
        {
            // While it is read, others carry on with what there is.  At the start there is nothing, so they wait.
            if (await reading.WaitAsync(state.Version == null ? Timeout.InfiniteTimeSpan : TimeSpan.Zero))
            {
                try
                {
                    if (state.ReadAgain <= time.GetUtcNow()) await ReadAsync();
                }
                finally
                {
                    reading.Release();
                }
            }
        }
        var current = state;
        return current.Version ?? throw new AccessUnavailableException(current.Error!);
    }

    /// <summary>Uses a change that was made here straight away, unless a later one is used already</summary>
    public void Use(AccessVersion version)
    {
        lock (changing)
        {
            if (state.Version?.VersionID > version.VersionID) return;
            state = new State(version, null, time.GetUtcNow() + KeepFor);
        }
    }

    /// <summary>
    /// Uses what was read, unless a change was made here in the meantime: it could have been read before the change, and would bring back
    /// access that was just taken away.  The version isn't compared, as it is lower after the repository is restored from a backup.
    /// </summary>
    private void UseRead(State before, State read)
    {
        lock (changing)
        {
            if (ReferenceEquals(state, before)) state = read;
        }
    }

    private async Task ReadAsync()
    {
        var before = state;
        try
        {
            var version = await store.GetAsync(CancellationToken.None);
            if (AccessRules.Problems(version.Profiles) is { Count: > 0 } problems)
            {
                // Not written by the app, so there is no telling what was meant
                logger.LogError("The access profiles in the repository aren't valid, so only administrators have access: {Problems}", string.Join("  ", problems));
                version = version with { Profiles = [] };
            }
            UseRead(before, new State(version, null, time.GetUtcNow() + KeepFor));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The access profiles can't be read from the repository.  The account the web app runs as needs to be in the WebApp role, and the repository has to be the same version as the web app");
            UseRead(before, new State(before.Version, ex, time.GetUtcNow() + TryAgainAfter));
        }
    }
}
