using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Data;

/// <summary>
/// The repository, as the person using the page sees it.  This is the only way pages get data: each query runs as the person's database user,
/// and is checked against the instances they can see.
/// </summary>
public sealed class Repository(UserSession session, RepositoryConnections connections, InstanceScopes scopes, WorkLimits limits, ILogger<Repository> logger)
{
    public const int ReportTimeoutSeconds = 120;

    /// <summary>Runs a stored procedure for its first result.  Refused if it could return something for an instance the person can't see.</summary>
    public async Task<DataTable> QueryAsync(string procedure, IReadOnlyList<SqlParameter> parameters, CancellationToken token = default)
    {
        var access = await CheckAsync(procedure, parameters, token);
        return await RunAsync(access, procedure, CommandType.StoredProcedure, parameters, token);
    }

    /// <summary>Runs a report's stored procedure for all of its results, up to a number of rows of each.  Refused as <see cref="QueryAsync"/> is.</summary>
    public async Task<ReportData> RunReportAsync(string procedure, IReadOnlyList<SqlParameter> parameters, int maxRows, CancellationToken token)
    {
        var access = await CheckAsync(procedure, parameters, token);
        using var turn = await limits.StartQueryAsync(access.UserName, token);
        await using var open = await connections.OpenAsync(access.DatabaseUser, token);
        var messages = new List<string>();
        // Only what the procedure says itself (PRINT and RAISERROR), not the warnings that come the same way
        void Message(object sender, SqlInfoMessageEventArgs e) => messages.AddRange(e.Errors.Cast<SqlError>().Where(x => x.Number is 0 or 50000).Select(x => x.Message));
        open.Connection.InfoMessage += Message;
        await using var command = new SqlCommand(procedure, open.Connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = ReportTimeoutSeconds };
        command.Parameters.AddRange(parameters.ToArray());
        try
        {
            // Read off the page's thread, which the rest of the page is waiting for
            await using var stop = token.Register(command.Cancel);
            await using var reader = await command.ExecuteReaderAsync(token);
            var data = await Task.Run(() => ReportResultLoader.Load(reader, maxRows), token);
            return new ReportData(data, messages);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            command.Parameters.Clear();
            open.Connection.InfoMessage -= Message;
        }
    }

    /// <summary>
    /// Reads something about one instance with code that is shared with the other apps.  Refused if the person can't see the instance, but it is up
    /// to the code to read nothing about any other.
    /// </summary>
    public async Task<T> ReadInstanceAsync<T>(int instanceID, Func<SqlConnection, CancellationToken, T> read, CancellationToken token)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        if (!scope.Includes(instanceID)) throw Refused(access, instanceID);
        using var turn = await limits.StartQueryAsync(access.UserName, token);
        await using var open = await connections.OpenAsync(access.DatabaseUser, token);
        try
        {
            return await Task.Run(() => read(open.Connection, token), token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    /// <summary>
    /// What is needed to send a message about an instance, or null if it isn't there any more, or doesn't have the database.  An Azure SQL database is
    /// an instance of its own, and the service would connect to any other on the server that it was given the name of, so the name has to be one the
    /// repository has for this instance.
    /// </summary>
    /// <param name="database">Null for the whole instance</param>
    public async Task<MessageTarget?> GetMessageTargetAsync(int instanceID, string? database, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        if (!scope.Includes(instanceID)) throw Refused(access, instanceID);
        const string query = """
            SELECT I.ConnectionID, I.UTCOffset, I.ImportAgentID, I.CollectAgentID, D.name
            FROM dbo.Instances I
            LEFT JOIN dbo.Databases D ON D.InstanceID = I.InstanceID AND D.IsActive = 1 AND (D.name = @Database OR (I.EngineEdition = 5 AND @Database IS NULL))
            WHERE I.InstanceID = @InstanceID
            AND I.IsActive = 1
            AND (D.name IS NOT NULL OR (I.EngineEdition <> 5 AND @Database IS NULL))
            """;
        var found = await RunAsync(access, query, CommandType.Text, [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@Database", SqlDbType.NVarChar, 128) { Value = string.IsNullOrEmpty(database) ? DBNull.Value : database }], token);
        if (found.Rows is not { Count: 1 } || found.Rows[0] is not { } row || row["ImportAgentID"] is not int importAgent || row["CollectAgentID"] is not int collectAgent) return null;
        var import = await AgentAsync(importAgent);
        return new MessageTarget((string)row["ConnectionID"], row["name"] as string, row["UTCOffset"] as int? ?? 0, importAgent, import, collectAgent == importAgent ? import : await AgentAsync(collectAgent));

        async Task<DBADash.DBADashAgent> AgentAsync(int id)
        {
            using var reader = (await RunAsync(access, "dbo.DBADashAgent_Get", CommandType.StoredProcedure, [new SqlParameter("@DBADashAgentID", id)], token)).CreateDataReader();
            return reader.Read() ? DBADash.DBADashAgent.FromRecord(reader) : throw new InvalidOperationException($"There is no DBA Dash service {id}.");
        }
    }

    /// <summary>The choices for a report's parameter, from the procedure it names</summary>
    public async Task<DataTable> GetPickerItemsAsync(string procedure, CancellationToken token = default) => await QueryAsync(procedure, [], token);

    /// <summary>The custom reports the person's database user can run, as dbo.CustomReport_Get returns them.  They have no data in them.</summary>
    public async Task<DataTable> GetCustomReportsAsync(CancellationToken token = default) =>
        await RunAsync(await session.GetAccessAsync(), "dbo.CustomReport_Get", CommandType.StoredProcedure, [], token);

    /// <summary>The folders reports have been put in: schema, procedure and path</summary>
    public async Task<DataTable> GetReportFoldersAsync(CancellationToken token = default) =>
        await RunAsync(await session.GetAccessAsync(), "dbo.CustomReportFolder_Get", CommandType.StoredProcedure, [], token);

    /// <summary>The tags of the instances the person can see, for reports that are only for some tags</summary>
    public async Task<ILookup<int, ReportTag>> GetInstanceTagsAsync(CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        var tags = await RunAsync(access, "dbo.InstanceTagValues_Get", CommandType.StoredProcedure, [], token);
        return tags.Rows.Cast<DataRow>().Where(r => scope.Includes((int)r[0])).ToLookup(r => (int)r[0], r => new ReportTag { TagName = r[1] as string, TagValue = r[2] as string });
    }

    /// <summary>The thresholds SQL Patching is coloured by</summary>
    public async Task<PatchingThresholds> GetPatchingThresholdsAsync(CancellationToken token = default)
    {
        var values = await GetSettingsAsync("GUI%Threshold", token);
        return PatchingThresholds.From(values.GetValueOrDefault);
    }

    /// <summary>How long a sleeping session can have a transaction open for before it is a problem</summary>
    public async Task<IdleTransactionThresholds> GetIdleTransactionThresholdsAsync(CancellationToken token = default)
    {
        var values = await GetSettingsAsync("Idle%ThresholdForSleepingSessionWithOpenTran", token);
        double Value(string name, double otherwise) => values.GetValueOrDefault(name) is { } value ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : otherwise;
        return new IdleTransactionThresholds(Value(IdleTransactionThresholds.WarningSetting, IdleTransactionThresholds.Default.WarningSec), Value(IdleTransactionThresholds.CriticalSetting, IdleTransactionThresholds.Default.CriticalSec));
    }

    /// <summary>The repository's settings with names like this, without the ones that aren't set</summary>
    private async Task<Dictionary<string, object?>> GetSettingsAsync(string like, CancellationToken token)
    {
        var settings = await RunAsync(await session.GetAccessAsync(), "SELECT SettingName, SettingValue FROM dbo.Settings WHERE SettingName LIKE @Name", CommandType.Text, [new SqlParameter("@Name", like)], token);
        return settings.Rows.Cast<DataRow>().Where(r => r[1] is not DBNull).ToDictionary(r => (string)r[0], r => (object?)r[1], StringComparer.OrdinalIgnoreCase);
    }

    #region Plans and deadlocks

    /// <summary>A deadlock's graph, or null if it wasn't kept</summary>
    public async Task<string?> GetDeadlockGraphAsync(int instanceID, DateTime eventTimeUtc, byte[] hash, CancellationToken token = default)
    {
        var graph = await QueryAsync("dbo.DeadlockGraph_Get", [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@EventTime", SqlDbType.DateTime2) { Scale = 3, Value = eventTimeUtc }, new SqlParameter("@DeadlockHash", SqlDbType.Binary, 16) { Value = hash }], token);
        return graph.Rows.Count == 1 ? graph.Rows[0][0] as string : null;
    }

    /// <summary>
    /// The plan of a statement in Query Stats, or null if it wasn't captured.  The procedure isn't given an instance to check, but says which one
    /// the statement ran on, so that is checked before anything is returned.
    /// </summary>
    public async Task<string?> GetQueryStatsPlanAsync(long statementID, byte[] planHash, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        var plan = await RunAsync(access, "dbo.QueryStatsPlan_Get", CommandType.StoredProcedure, [new SqlParameter("@StatementID", statementID), new SqlParameter("@query_plan_hash", SqlDbType.Binary, 8) { Value = planHash }], token);
        if (plan.Rows.Count == 0) return null;
        if (!scope.Includes((int)plan.Rows[0]["InstanceID"])) throw Refused(access, (int)plan.Rows[0]["InstanceID"]);
        return Unzip(plan.Rows[0]["query_plan_compressed"]);
    }

    /// <summary>The definition of a table or view in the schema snapshots.  Null if the database has none, and without text if they don't have it</summary>
    public async Task<Definition?> GetDefinitionAsync(int instanceID, string database, string schema, string name, CancellationToken token = default)
    {
        SqlParameter Name(string parameter, string value) => new(parameter, SqlDbType.NVarChar, 128) { Value = value };
        var found = await QueryAsync("dbo.SchemaSnapshotObject_Get", [new SqlParameter("@InstanceID", instanceID), Name("@DatabaseName", database), Name("@SchemaName", schema), Name("@ObjectName", name)], token);
        return found.Rows.Count == 0 ? null : new Definition(Unzip(found.Rows[0]["DDL"]), (DateTime)found.Rows[0]["LastValidated"]);
    }

    /// <summary>When an object was created, changed and dropped, the latest first.  DDLID and DDLIDOld are the definitions after and before</summary>
    public Task<DataTable> GetObjectChangesAsync(long objectID, CancellationToken token = default) => QueryAsync("dbo.DDLHistoryForObject_Get", ObjectChanges(objectID), token);

    private static SqlParameter[] ObjectChanges(long objectID) => [new("@ObjectID", objectID), new("@PageSize", 200), new("@PageNumber", 1)];

    /// <summary>Definitions that an object has had, by their ID.  Definitions are kept once for all of the instances, so one that it hasn't had is left out</summary>
    public async Task<Dictionary<long, string>> GetObjectDefinitionsAsync(long objectID, IEnumerable<long> ids, CancellationToken token = default)
    {
        var access = await CheckAsync("dbo.DDLHistoryForObject_Get", ObjectChanges(objectID), token);
        const string definition = "SELECT D.DDL FROM dbo.DDL D WHERE D.DDLID = @DDLID AND EXISTS(SELECT 1 FROM dbo.DDLHistory H WHERE H.ObjectID = @ObjectID AND H.DDLID = D.DDLID)";
        var definitions = new Dictionary<long, string>();
        foreach (var id in ids.Distinct())
        {
            var found = await RunAsync(access, definition, CommandType.Text, [new SqlParameter("@DDLID", id), new SqlParameter("@ObjectID", objectID)], token);
            if (found.Rows.Count > 0) definitions[id] = Unzip(found.Rows[0][0]) ?? string.Empty;
        }
        return definitions;
    }

    /// <summary>
    /// The plan of a query in a running queries snapshot, or null if there isn't one.  Plans are kept once for all of the instances, so someone who
    /// can't see them all has to have the instance the query ran on, and it has to have been in the snapshot.
    /// </summary>
    public async Task<string?> GetRunningQueryPlanAsync(RunningQueryPlan query, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        SqlParameter[] Key() =>
        [
            new("@plan_handle", SqlDbType.VarBinary, 64) { Value = query.PlanHandle }, new("@query_plan_hash", SqlDbType.Binary, 8) { Value = query.PlanHash },
            new("@statement_start_offset", query.StatementStart), new("@statement_end_offset", query.StatementEnd)
        ];
        if (scope.IsRestricted)
        {
            const string ran = """
                SELECT TOP(1) 1
                FROM dbo.RunningQueries
                WHERE InstanceID = @InstanceID
                AND SnapshotDateUTC = @SnapshotDate
                AND plan_handle = @plan_handle
                AND query_plan_hash = @query_plan_hash
                AND statement_start_offset = @statement_start_offset
                AND statement_end_offset = @statement_end_offset
                """;
            var found = scope.Includes(query.InstanceID) ? await RunAsync(access, ran, CommandType.Text, [.. Key(), new SqlParameter("@InstanceID", query.InstanceID), new SqlParameter("@SnapshotDate", SqlDbType.DateTime2) { Value = query.SnapshotDateUtc }], token) : null;
            if (found is not { Rows.Count: > 0 }) throw Refused(access, query.InstanceID);
        }
        var plan = await RunAsync(access, "dbo.QueryPlan_Get", CommandType.StoredProcedure, Key(), token);
        return plan.Rows.Count == 0 ? null : Unzip(plan.Rows[0][0]);
    }

    private static string? Unzip(object value) => value is byte[] { Length: > 0 } compressed ? DBADash.SMOBaseClass.Unzip(compressed) : null;

    #endregion Plans and deadlocks

    private async Task<UserAccess> CheckAsync(string procedure, IReadOnlyList<SqlParameter> parameters, CancellationToken token)
    {
        var access = await session.GetAccessAsync();
        var (scope, otherNames) = await scopes.GetAsync(access);
        try
        {
            await InstanceGuard.CheckAsync(scope, procedure, parameters, (name, id) => OwnerAsync(access, name, id, token), () => Task.FromResult(otherNames));
        }
        catch (InstanceAccessException ex)
        {
            logger.LogWarning("{UserName} was refused {Procedure}: {Reason}", access.UserName, procedure, ex.Message);
            throw;
        }
        return access;
    }

    /// <summary>The page doesn't offer these, so it is worth knowing that someone asked</summary>
    private InstanceAccessException Refused(UserAccess access, int instanceID)
    {
        logger.LogWarning("{UserName} was refused instance {InstanceID}, which they don't have access to", access.UserName, instanceID);
        return new InstanceAccessException("You don't have access to this instance.");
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

    /// <summary>The instances whose service lets sessions be killed, and plans be forced</summary>
    public async Task<(IReadOnlySet<int> Kill, IReadOnlySet<int> ForcePlans)> GetAllowedChangesAsync(CancellationToken token = default)
    {
        var rows = await RunAsync(await session.GetAccessAsync(), "SELECT I.InstanceID, A.KillSessionEnabled, A.PlanForcingEnabled FROM dbo.Instances I JOIN dbo.DBADashAgent A ON A.DBADashAgentID = I.CollectAgentID WHERE I.IsActive = 1", CommandType.Text, [], token);
        return (With("KillSessionEnabled"), With("PlanForcingEnabled"));

        HashSet<int> With(string column) => rows.Rows.Cast<DataRow>().Where(r => r[column] is true).Select(r => (int)r["InstanceID"]).ToHashSet();
    }

    /// <summary>A session as it was in a snapshot, or null if it wasn't in it</summary>
    public async Task<SnapshotSession?> GetSnapshotSessionAsync(int instanceID, DateTime snapshotUtc, int sessionID, CancellationToken token = default)
    {
        var rows = await QueryAsync("dbo.RunningQueries_Get", [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@SnapshotDate", SqlDbType.DateTime2) { Value = snapshotUtc }, new SqlParameter("@SessionID", sessionID)], token);
        if (rows.Rows.Count == 0) return null;
        var row = rows.Rows[0];
        string? Text(string column) => row[column] as string is { Length: > 0 } text ? text : null;
        return new SnapshotSession(instanceID, snapshotUtc, sessionID, Text("login_name"), row["start_time_utc"] as DateTime? ?? row["last_request_start_time_utc"] as DateTime?, Text("host_name"), Text("program_name"), Text("database_name"), Text("text") ?? Text("command"));
    }

    /// <summary>A SQL Server Agent job with its steps, or null if the instance doesn't have it any more</summary>
    public async Task<AgentJob?> GetJobAsync(int instanceID, Guid jobID, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        if (!scope.Includes(instanceID)) throw Refused(access, instanceID);
        var found = await RunAsync(access, "SELECT name FROM dbo.Jobs WHERE InstanceID = @InstanceID AND job_id = @JobID AND IsActive = 1", CommandType.Text, [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@JobID", jobID)], token);
        if (found.Rows.Count == 0) return null;
        var steps = await QueryAsync("dbo.JobSteps_Get", [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@JobID", jobID)], token);
        return new AgentJob(instanceID, jobID, (string)found.Rows[0]["name"], steps.Rows.Cast<DataRow>().Select(r => ((int)r["step_id"], (string)r["step_name"])).ToList());
    }

    /// <summary>When another snapshot of an instance's running queries is from, or null if there isn't one</summary>
    public async Task<DateTime?> GetSnapshotAsync(int instanceID, DateTime snapshotUtc, SnapshotTo to, CancellationToken token = default)
    {
        var access = await session.GetAccessAsync();
        var (scope, _) = await scopes.GetAsync(access);
        if (!scope.Includes(instanceID)) throw Refused(access, instanceID);
        var (where, order) = to switch
        {
            SnapshotTo.Previous => (" AND SnapshotDateUTC < @SnapshotDate", " DESC"),
            SnapshotTo.Next => (" AND SnapshotDateUTC > @SnapshotDate", ""),
            _ => ("", " DESC")
        };
        var found = await RunAsync(access, $"SELECT TOP(1) SnapshotDateUTC FROM dbo.RunningQueriesSummary WHERE InstanceID = @InstanceID{where} ORDER BY SnapshotDateUTC{order}", CommandType.Text,
            [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@SnapshotDate", SqlDbType.DateTime2) { Value = snapshotUtc }], token);
        return found.Rows.Count == 0 ? null : (DateTime)found.Rows[0][0];
    }

    /// <summary>The latest snapshot of an instance's running queries, and the latest that a session is in.  Null if there isn't one</summary>
    public async Task<(DateTime? Session, DateTime? Instance)> GetLatestSnapshotsAsync(int instanceID, int sessionID, CancellationToken token = default)
    {
        var row = (await QueryAsync("dbo.RunningQueriesSessionLatestSnapshot_Get", [new SqlParameter("@InstanceID", instanceID), new SqlParameter("@session_id", sessionID)], token)).Rows[0];
        return (row["SessionLatestSnapshotUTC"] as DateTime?, row["InstanceLatestSnapshotUTC"] as DateTime?);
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

    /// <summary>The instance that one of <see cref="InstanceGuard.OwnedIDs"/> belongs to</summary>
    private async Task<int?> OwnerAsync(UserAccess access, string name, long id, CancellationToken token)
    {
        var query = name.ToUpperInvariant() switch
        {
            "DATABASEID" => "SELECT InstanceID FROM dbo.Databases WHERE DatabaseID = @ID",
            "DRIVEID" => "SELECT InstanceID FROM dbo.Drives WHERE DriveID = @ID",
            "FILEID" => "SELECT D.InstanceID FROM dbo.DBFiles F JOIN dbo.Databases D ON D.DatabaseID = F.DatabaseID WHERE F.FileID = @ID",
            "OBJECTID" => "SELECT D.InstanceID FROM dbo.DBObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID WHERE O.ObjectID = @ID",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var result = await RunAsync(access, query, CommandType.Text, [new SqlParameter("@ID", id)], token);
        return result.Rows.Count == 1 ? (int)result.Rows[0][0] : null;
    }

    private async Task<DataTable> RunAsync(UserAccess access, string text, CommandType type, IReadOnlyList<SqlParameter> parameters, CancellationToken token)
    {
        using var turn = await limits.StartQueryAsync(access.UserName, token);
        await using var open = await connections.OpenAsync(access.DatabaseUser, token);
        await using var command = new SqlCommand(text, open.Connection) { CommandType = type };
        command.Parameters.AddRange(parameters.ToArray());
        var table = new DataTable();
        await using (var reader = await command.ExecuteReaderAsync(token)) table.Load(reader);
        command.Parameters.Clear();
        return table;
    }

    internal static SqlParameter IDs(string name, IEnumerable<int> ids)
    {
        var table = new DataTable();
        table.Columns.Add("ID", typeof(int));
        foreach (var id in ids) table.Rows.Add(id);
        return new SqlParameter(name, SqlDbType.Structured) { TypeName = "dbo.IDs", Value = table };
    }

    private static string EscapeLike(string text) => text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
}

public enum SnapshotTo { Previous, Next, Latest }

/// <param name="StartTimeUtc">When its request started, or its last one if it was idle</param>
/// <param name="Text">What it was running</param>
public sealed record SnapshotSession(int InstanceID, DateTime SnapshotDateUtc, int SessionID, string? LoginName, DateTime? StartTimeUtc, string? HostName, string? ProgramName, string? DatabaseName, string? Text);

public sealed record AgentJob(int InstanceID, Guid JobID, string Name, IReadOnlyList<(int StepID, string Name)> Steps);

/// <summary>A plan in Query Store on an instance, with what is logged about it</summary>
public sealed record StoredPlan(int InstanceID, string Database, long QueryID, long PlanID, string? ObjectName, string? QueryText, byte[]? QueryHash, byte[]? PlanHash);

/// <summary>What identifies the plan of a query that was running</summary>
public sealed record RunningQueryPlan(int InstanceID, DateTime SnapshotDateUtc, byte[] PlanHandle, byte[] PlanHash, int StatementStart, int StatementEnd);

/// <param name="Messages">What the procedure said about its results</param>
public sealed record ReportData(DataSet Results, IReadOnlyList<string> Messages);

/// <param name="CheckedUtc">When the snapshots were last found to be up to date</param>
public sealed record Definition(string? Text, DateTime CheckedUtc);

public sealed record Tag(int TagID, string Name, string Value);

public sealed record UserProfile(string UserName, int UserID, string? TimeZone, string? Theme, bool IsAdmin, IReadOnlySet<string> Roles);
