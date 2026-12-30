using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Collections.Concurrent;
using System.Data;

namespace DBADashWeb.Data;

/// <summary>Works out which instances people can see from their access profiles, and keeps the answer for a minute.</summary>
public sealed class InstanceScopes(RepositoryConnections connections, TimeProvider time, ILogger<InstanceScopes> logger)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (Task<Entry> Task, DateTimeOffset Expires)> cache = new(StringComparer.Ordinal);

    /// <param name="Scope">What can be seen</param>
    /// <param name="OtherNames">Names of instances that can't be</param>
    public sealed record Entry(InstanceScope Scope, ISet<string> OtherNames);

    public async Task<Entry> GetAsync(UserAccess access)
    {
        return access.AllInstances ? new Entry(InstanceScope.All, new HashSet<string>()) : await GetAsync(access.DatabaseUser, access.Profiles);
    }

    /// <summary>Can the person do something on an instance?  It has to be one that they see, and in a profile that allows it.</summary>
    public async Task<bool> CanAsync(UserAccess access, InstanceAction action, int instanceID)
    {
        var profiles = access.ActionProfiles.Where(p => p.Actions.Contains(action.Id)).ToList();
        if (profiles.Count == 0 || !(await GetAsync(access)).Scope.Includes(instanceID)) return false;
        return profiles.Any(p => p.AllInstances) || (await GetAsync(access.DatabaseUser, profiles)).Scope.Includes(instanceID);
    }

    private async Task<Entry> GetAsync(string databaseUser, IReadOnlyList<AccessProfile> profiles)
    {
        var now = time.GetUtcNow();
        var current = cache.AddOrUpdate(UserAccess.ScopeKey(databaseUser, profiles), _ => (LoadAsync(profiles, databaseUser), now + KeepFor), (_, old) => old.Expires > now && !old.Task.IsFaulted ? old : (LoadAsync(profiles, databaseUser), now + KeepFor));
        return await current.Task;
    }

    /// <summary>What some profiles that don't have every instance are for</summary>
    internal async Task<Entry> LoadAsync(IReadOnlyList<AccessProfile> profiles, string databaseUser)
    {
        await using var open = await connections.OpenAsync(databaseUser, CancellationToken.None);

        var all = await InstancesAsync(open.Connection, null);
        var tags = new List<(int TagID, string Name, string Text)>();
        await using (var command = new SqlCommand("SELECT TagID, TagName, TagValue FROM dbo.Tags", open.Connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                tags.Add((reader.GetInt32(0), name, name + ":" + (reader.IsDBNull(2) ? string.Empty : reader.GetString(2))));
            }
        }

        var visible = new Dictionary<int, ScopeInstance>();
        foreach (var profile in profiles)
        {
            foreach (var name in profile.Instances)
            {
                var found = all.Where(i => string.Equals(i.ConnectionID, name, StringComparison.OrdinalIgnoreCase) || string.Equals(i.Instance, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count == 0) logger.LogWarning("Access profile {ProfileName} has instance {Instance}, which isn't in the repository", profile.Name, name);
                foreach (var instance in found) visible[instance.InstanceID] = instance;
            }

            foreach (var scope in profile.TagScopes)
            {
                if (TagIDs(scope, tags) is not { } tagIDs)
                {
                    logger.LogWarning("Access profile {ProfileName} has tags {Tags}, which aren't all in the repository, so they match nothing", profile.Name, string.Join(", ", scope));
                    continue;
                }
                foreach (var instance in await InstancesAsync(open.Connection, string.Join(",", tagIDs))) visible[instance.InstanceID] = instance;
            }
        }

        var others = all.Where(i => !visible.ContainsKey(i.InstanceID)).SelectMany(InstanceScope.Names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new Entry(InstanceScope.Only(visible.Values), others);
    }

    /// <summary>
    /// The IDs of a list of Name:Value tags.  Null if a tag that has to match doesn't exist: dbo.Instances_Get would leave it out, and give access
    /// to everything the rest match, or to every instance if there was nothing left.
    /// </summary>
    internal static List<int>? TagIDs(IReadOnlyCollection<string> scope, IReadOnlyCollection<(int TagID, string Name, string Text)> tags)
    {
        var found = tags.Where(t => scope.Contains(t.Text, StringComparer.OrdinalIgnoreCase)).ToList();
        var missing = scope.Where(s => !found.Any(f => string.Equals(f.Text, s, StringComparison.OrdinalIgnoreCase)));
        // A missing value is only an alternative that can't match, if there is another for the same tag
        if (found.Count == 0 || missing.Any(m => !found.Any(f => m.StartsWith(f.Name + ":", StringComparison.OrdinalIgnoreCase)))) return null;
        return found.Select(t => t.TagID).ToList();
    }

    private static async Task<List<ScopeInstance>> InstancesAsync(SqlConnection connection, string? tagIDs)
    {
        await using var command = new SqlCommand("dbo.Instances_Get", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("@TagIDs", (object?)tagIDs ?? DBNull.Value);
        command.Parameters.AddWithValue("@IsActive", DBNull.Value); // Deleted instances too, as some reports can still show them
        await using var reader = await command.ExecuteReaderAsync();
        var instances = new List<ScopeInstance>();
        var (id, instance, connectionID, display, group) = (reader.GetOrdinal("InstanceID"), reader.GetOrdinal("Instance"), reader.GetOrdinal("ConnectionID"), reader.GetOrdinal("InstanceDisplayName"), reader.GetOrdinal("InstanceGroupName"));
        while (await reader.ReadAsync())
        {
            instances.Add(new ScopeInstance(reader.GetInt32(id), reader.GetString(instance), reader.GetString(connectionID), reader.GetString(display), reader.GetString(group)));
        }
        return instances;
    }
}
