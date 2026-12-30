using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Data;

/// <summary>
/// The repository, as the person using the page sees it.  This is the only way pages get data: each query runs as the person's database user,
/// and is checked against the instances they can see.
/// </summary>
public sealed class Repository(UserSession session, RepositoryConnections connections, InstanceScopes scopes)
{
    /// <summary>Runs a stored procedure for its first result.  Refused if it could return something for an instance the person can't see.</summary>
    public async Task<DataTable> QueryAsync(string procedure, IReadOnlyList<SqlParameter> parameters, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, otherNames) = await scopes.GetAsync(access);
        await InstanceGuard.CheckAsync(scope, procedure, parameters, id => DatabaseInstanceAsync(access, id, token), () => Task.FromResult(otherNames));
        return await RunAsync(access, procedure, CommandType.StoredProcedure, parameters, token);
    }

    /// <summary>The instances for the tree: the ones the person can see that match the filters.</summary>
    public async Task<DataTable> GetInstancesAsync(string? tagIDs, string? search, IReadOnlyList<string> groupByTags, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        var parameters = new List<SqlParameter>();
        if (!string.IsNullOrEmpty(tagIDs)) parameters.Add(new SqlParameter("@TagIDs", tagIDs));
        if (!string.IsNullOrWhiteSpace(search)) parameters.Add(new SqlParameter("@SearchString", $"%{EscapeLike(search.Trim())}%"));
        for (var i = 0; i < groupByTags.Count && i < 3; i++) parameters.Add(new SqlParameter(i == 0 ? "@GroupByTag" : "@GroupByTag" + (i + 1), groupByTags[i]));

        // Not limited to the person's instances by the procedure, so they are limited here
        var instances = await RunAsync(access, "dbo.Instances_Get", CommandType.StoredProcedure, parameters, token);
        foreach (var row in instances.Rows.Cast<DataRow>().Where(r => !scope.Includes((int)r["InstanceID"])).ToList()) instances.Rows.Remove(row);
        return instances;
    }

    /// <summary>The tags on the instances the person can see, for filtering and grouping.</summary>
    public async Task<IReadOnlyList<Tag>> GetTagsAsync(CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        const string assigned = """
            SELECT IT.TagID, I.InstanceID
            FROM dbo.InstanceTags IT
            JOIN dbo.Instances I ON I.Instance = IT.Instance
            WHERE I.IsActive = 1
            UNION ALL
            SELECT IT.TagID, I.InstanceID
            FROM dbo.InstanceIDsTags IT
            JOIN dbo.Instances I ON I.InstanceID = IT.InstanceID
            WHERE I.IsActive = 1
            """;
        const string start = "SELECT DISTINCT T.TagID, ISNULL(T.TagName,'') AS TagName, ISNULL(T.TagValue,'') AS TagValue FROM dbo.Tags T JOIN (" + assigned + ") A ON A.TagID = T.TagID";
        const string end = " ORDER BY TagName, TagValue";

        var tags = scope.IsRestricted
            ? await RunAsync(access, start + " WHERE EXISTS(SELECT 1 FROM @InstanceIDs S WHERE S.ID = A.InstanceID)" + end, CommandType.Text, [IDs("@InstanceIDs", scope.InstanceIDs)], token)
            : await RunAsync(access, start + end, CommandType.Text, [], token);
        return tags.Rows.Cast<DataRow>().Select(r => new Tag((int)r["TagID"], (string)r["TagName"], (string)r["TagValue"])).ToList();
    }

    public Task<DataTable> GetDatabasesAsync(int instanceID, CancellationToken token = default) =>
        QueryAsync("dbo.DatabasesByInstance_Get", [new SqlParameter("@InstanceID", instanceID)], token);

    /// <summary>The person's saved settings and database roles.  The settings are the Windows app's.</summary>
    public async Task<UserProfile> GetUserAsync(CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        SqlParameter Output(string name, SqlDbType type, int size = 0) => new(name, type, size) { Direction = ParameterDirection.Output };
        var (userID, timeZone, theme, isAdmin) = (Output("@UserID", SqlDbType.Int), Output("@TimeZone", SqlDbType.VarChar, 50), Output("@Theme", SqlDbType.VarChar, 50), Output("@IsAdmin", SqlDbType.Bit));
        var roles = await QueryAsync("DBADash.User_Get", [new SqlParameter("@UserName", access.RepositoryUserName), userID, Output("@ManageGlobalViews", SqlDbType.Bit), timeZone, theme, isAdmin], token);
        return new UserProfile(access.UserName, (int)userID.Value, timeZone.Value as string, theme.Value as string, isAdmin.Value is true,
            roles.Rows.Cast<DataRow>().Select(r => (string)r["name"]).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Saves the person's settings.  Whose they are comes from their sign-in, not from the page.</summary>
    public async Task SaveUserAsync(string? timeZone, string? theme, CancellationToken token = default)
    {
        var user = await GetUserAsync(token);
        await QueryAsync("DBADash.User_Upd", [new SqlParameter("@UserID", user.UserID), new SqlParameter("@TimeZone", (object?)timeZone ?? DBNull.Value), new SqlParameter("@Theme", (object?)theme ?? DBNull.Value)], token);
    }

    private async Task<int?> DatabaseInstanceAsync(UserAccess access, int databaseID, CancellationToken token)
    {
        var result = await RunAsync(access, "SELECT InstanceID FROM dbo.Databases WHERE DatabaseID = @DatabaseID", CommandType.Text, [new SqlParameter("@DatabaseID", databaseID)], token);
        return result.Rows.Count == 1 ? (int)result.Rows[0][0] : null;
    }

    private async Task<DataTable> RunAsync(UserAccess access, string text, CommandType type, IReadOnlyList<SqlParameter> parameters, CancellationToken token)
    {
        await using var open = await connections.OpenAsync(access.DatabaseUser, token);
        await using var command = new SqlCommand(text, open.Connection) { CommandType = type };
        command.Parameters.AddRange(parameters.ToArray());
        var table = new DataTable();
        await using (var reader = await command.ExecuteReaderAsync(token)) table.Load(reader);
        command.Parameters.Clear();
        return table;
    }

    private static SqlParameter IDs(string name, IEnumerable<int> ids)
    {
        var table = new DataTable();
        table.Columns.Add("ID", typeof(int));
        foreach (var id in ids) table.Rows.Add(id);
        return new SqlParameter(name, SqlDbType.Structured) { TypeName = "dbo.IDs", Value = table };
    }

    private static string EscapeLike(string text) => text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
}

public sealed record Tag(int TagID, string Name, string Value);

public sealed record UserProfile(string UserName, int UserID, string? TimeZone, string? Theme, bool IsAdmin, IReadOnlySet<string> Roles);
