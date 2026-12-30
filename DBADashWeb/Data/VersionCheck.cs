using DBADash;
using DBADashWeb.Security;
using Microsoft.Extensions.Options;

namespace DBADashWeb.Data;

/// <summary>The version of DBA Dash that the repository was last upgraded to</summary>
/// <param name="IsUpgrading">Whether it is being upgraded now</param>
public sealed record RepositoryVersion(Version Version, bool IsUpgrading);

/// <summary>What to tell people when the web app and the repository are different versions</summary>
/// <param name="Command">What to run to put it right, where there is something</param>
public sealed record VersionNotice(string Text, string? Command = null)
{
    /// <summary>The version of the web app</summary>
    public static Version App { get; } = typeof(VersionNotice).Assembly.GetName().Version!;

    /// <param name="repository">Null if it isn't known</param>
    /// <param name="isAdministrator">Whether to say how to put it right</param>
    /// <returns>Null if there is nothing to say</returns>
    public static VersionNotice? For(RepositoryVersion? repository, Version app, bool isAdministrator)
    {
        if (repository == null) return null;
        if (repository.IsUpgrading) return new VersionNotice("The repository is being upgraded. Some pages might not work until it has finished.");
        var (web, database) = (Release(app), Release(repository.Version));
        // As in the Windows app, a patch release (the third number) isn't a different version
        var compared = (app.Major, app.Minor).CompareTo((repository.Version.Major, repository.Version.Minor));
        if (compared == 0) return null;
        if (!isAdministrator) return new VersionNotice("The web app and the repository are different versions of DBA Dash, so some pages might not work. Ask whoever looks after DBA Dash to upgrade them to the same version.");
        return compared < 0
            ? new VersionNotice($"The web app is version {web}, and the repository is newer: {database}. Some pages might not work until they match. Upgrade the web app by running this as an administrator on the web server, in the web app's folder:",
                $@"powershell -ExecutionPolicy Bypass -File .\UpgradeDBADash.ps1 -Tag {database}")
            : new VersionNotice($"The web app is version {web}, and the repository is older: {database}. Some pages might not work until they match. Upgrade the DBA Dash service to {web}, which upgrades the repository too.");
    }

    // As releases are tagged
    private static string Release(Version version) => $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
}

/// <summary>
/// The repository's version.  Read again every so often, as either can be upgraded while pages are open.  It says nothing about an instance, so
/// it is read once for everyone, with the administrators' permission level.
/// </summary>
public sealed class VersionCheck(RepositoryConnections connections, IOptions<AccessOptions> access, TimeProvider time, ILogger<VersionCheck> logger)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim reading = new(1, 1);
    private volatile State state = new(null, DateTimeOffset.MinValue);

    private sealed record State(RepositoryVersion? Version, DateTimeOffset ReadAgain);

    /// <summary>Null if it can't be read, which is no reason to stop a page from working</summary>
    public async Task<RepositoryVersion?> GetAsync()
    {
        // While it is read, others carry on with what there is
        if (state.ReadAgain <= time.GetUtcNow() && await reading.WaitAsync(TimeSpan.Zero))
        {
            try
            {
                var version = await ReadAsync();
                if (version != null && version != state.Version && VersionNotice.For(version, VersionNotice.App, true) is { } notice) logger.LogWarning("{Notice} {Command}", notice.Text, notice.Command);
                state = new State(version, time.GetUtcNow() + KeepFor);
            }
            finally
            {
                reading.Release();
            }
        }
        return state.Version;
    }

    private async Task<RepositoryVersion?> ReadAsync()
    {
        try
        {
            await using var open = await connections.OpenAsync(access.Value.Administrators.DatabaseUser, CancellationToken.None);
            var (version, isUpgrading) = await Task.Run(() => DBValidations.GetDBVersion(open.Connection));
            return new RepositoryVersion(version, isUpgrading);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The repository's version can't be read, so it can't be compared with the web app's");
            return null;
        }
    }
}
