using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace DBADashWeb.Data;

/// <summary>
/// The access profiles in the repository.  The only thing that uses the repository as the app's own login, which can run the procedures in the
/// Web schema and nothing else.
/// </summary>
public sealed class AccessStore(RepositoryConnections connections) : IAccessStore
{
    public async Task<AccessVersion> GetAsync(CancellationToken token) =>
        await ReadAsync("Web.Access_Get", [], r => new AccessVersion(r.GetInt32(0), JsonSerializer.Deserialize<List<AccessProfile>>(r.GetString(1))!), token) is [var version] ? version : AccessVersion.None;

    public async Task<IReadOnlyList<AccessChange>> GetHistoryAsync(CancellationToken token) =>
        await ReadAsync("Web.AccessHistory_Get", [], r => new AccessChange(r.GetInt32(0), r.GetString(1), r.GetString(2), DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc)), token);

    public async Task<IReadOnlyList<string>> GetDatabaseUsersAsync(CancellationToken token) => await ReadAsync("Web.PermissionLevels_Get", [], r => r.GetString(0), token);

    public async Task<AccessVersion> SaveAsync(IReadOnlyList<AccessProfile> profiles, string change, string changedBy, int basedOnVersionID, CancellationToken token)
    {
        SqlParameter[] parameters =
        [
            new("@Profiles", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(profiles) },
            new("@Change", SqlDbType.NVarChar, 1000) { Value = change.Length > 1000 ? change[..1000] : change },
            new("@ChangedBy", SqlDbType.NVarChar, 256) { Value = changedBy },
            new("@BasedOnVersionID", basedOnVersionID)
        ];
        return new AccessVersion((await ReadAsync("Web.Access_Upd", parameters, r => r.GetInt32(0), token)).Single(), profiles);
    }

    private async Task<List<T>> ReadAsync<T>(string procedure, SqlParameter[] parameters, Func<SqlDataReader, T> read, CancellationToken token)
    {
        await using var connection = await connections.OpenAsAppAsync(token);
        await using var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(token);
        var results = new List<T>();
        while (await reader.ReadAsync(token)) results.Add(read(reader));
        return results;
    }
}
