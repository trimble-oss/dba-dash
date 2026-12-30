using DBADash.Reports;
using DBADash.Timeline;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Data;

/// <param name="JobName">Part of the name</param>
/// <param name="ProblemsOnly">Those that failed, were retried or were cancelled</param>
public sealed record JobRunFilters(string? Category, string? JobName, int MinDurationSec, bool ProblemsOnly);

/// <summary>One execution of a job</summary>
/// <param name="HistoryID">SQL Server Agent's ID of any of its history, or null for one that was running</param>
/// <param name="RunningAtUtc">A time during one that was running</param>
public sealed record JobExecutionKey(int InstanceID, Guid JobID, string JobName, int? HistoryID, DateTime? RunningAtUtc);

/// <summary>What the timelines show.  The dates of the runs are in the time zone.</summary>
public sealed class TimelineQueries(Repository repository)
{
    /// <summary>A limit on what is read before runs are merged: see <see cref="TimelineData.MaxBars"/></summary>
    private const int MaxRows = 500_000;

    public async Task<DataTable> JobsAsync(int instanceID, DateTime fromUtc, DateTime toUtc, JobRunFilters filters, bool steps, bool outcome, int groupMinutes, int gap, TimeZoneInfo zone, CancellationToken token) =>
        (await RunAsync("dbo.JobTimeline_Get", [new SqlParameter("@InstanceID", instanceID), .. Dates(fromUtc, toUtc), new SqlParameter("@IncludeSteps", steps), new SqlParameter("@IncludeOutcome", outcome),
            Text("@category", filters.Category), new SqlParameter("@MinDurationSec", filters.MinDurationSec), new SqlParameter("@ProblemsOnly", filters.ProblemsOnly),
            new SqlParameter("@DateGroupingMin", groupMinutes), new SqlParameter("@MergeGapSec", gap)], zone, token)).Tables[0];

    /// <summary>The instances, when jobs were running on them, and how many runs there were of each status</summary>
    public Task<DataSet> SummaryAsync(IEnumerable<int> instanceIDs, DateTime fromUtc, DateTime toUtc, JobRunFilters filters, int gap, TimeZoneInfo zone, CancellationToken token) =>
        RunAsync("dbo.JobTimelineSummary_Get", [Repository.IDs("@InstanceIDs", instanceIDs), .. Dates(fromUtc, toUtc), .. Filters(filters), new SqlParameter("@MergeGapSec", gap)], zone, token);

    /// <summary>The most jobs running at once in each slice of the period</summary>
    public async Task<int[]> ConcurrencyAsync(IEnumerable<int> instanceIDs, DateTime fromUtc, DateTime toUtc, JobRunFilters filters, int sliceSec, CancellationToken token) =>
        TimelineData.Peaks(await QueryAsync("dbo.JobTimelineConcurrency_Get", [Repository.IDs("@InstanceIDs", instanceIDs), .. Dates(fromUtc, toUtc), .. Filters(filters), new SqlParameter("@BucketSec", sliceSec)], token), fromUtc, toUtc, sliceSec);

    public async Task<List<TimelineView.CpuSample>> CpuAsync(int instanceID, DateTime fromUtc, DateTime toUtc, int groupMinutes, TimeZoneInfo zone, CancellationToken token) =>
        TimelineData.Cpu(await QueryAsync("dbo.CPU_Get", [new SqlParameter("@InstanceID", instanceID), .. Dates(fromUtc, toUtc), new SqlParameter("@DateGroupingMin", groupMinutes)], token), groupMinutes, d => Local(d, zone));

    public async Task<List<(DateTime Start, DateTime End)>> BusyHoursAsync(int instanceID, DateTime fromUtc, DateTime toUtc, TimeZoneInfo zone, CancellationToken token) =>
        [.. (await QueryAsync("dbo.BusyPeriods_Get", [new SqlParameter("@InstanceID", instanceID), .. Dates(fromUtc, toUtc)], token)).AsEnumerable()
            .Select(r => (Local(r.Field<DateTime>("StartUtc"), zone), Local(r.Field<DateTime>("EndUtc"), zone)))];

    public async Task<List<string>> CategoriesAsync(IEnumerable<int> instanceIDs, CancellationToken token) =>
        [.. (await QueryAsync("dbo.JobCategories_Get", [Repository.IDs("@InstanceIDs", instanceIDs)], token)).AsEnumerable().Select(r => (string)r["category"])];

    /// <summary>The steps and outcome of an execution, and the ones before and after it</summary>
    public Task<DataSet> ExecutionAsync(JobExecutionKey execution, TimeZoneInfo zone, CancellationToken token) =>
        RunAsync("dbo.JobExecution_Get", [new SqlParameter("@InstanceID", execution.InstanceID), new SqlParameter("@job_id", execution.JobID), new SqlParameter("@instance_id", (object?)execution.HistoryID ?? DBNull.Value),
            Date("@RunDateTime", execution.RunningAtUtc)], zone, token);

    /// <param name="gap">Executions closer together than this are merged, if there are more than <see cref="ElasticJobTimelineModel.MergeAboveRows"/></param>
    public async Task<DataTable> ElasticJobsAsync(int instanceID, DateTime fromUtc, DateTime toUtc, bool steps, bool problemsOnly, int gap, TimeZoneInfo zone, CancellationToken token) =>
        (await RunAsync("dbo.ElasticJobTimeline_Get", [new SqlParameter("@InstanceID", instanceID), .. Dates(fromUtc, toUtc), new SqlParameter("@IncludeSteps", steps), new SqlParameter("@ProblemsOnly", problemsOnly),
            new SqlParameter("@MergeGapSec", gap), new SqlParameter("@MaxRows", ElasticJobTimelineModel.MergeAboveRows)], zone, token)).Tables[0];

    private async Task<DataSet> RunAsync(string procedure, IReadOnlyList<SqlParameter> parameters, TimeZoneInfo zone, CancellationToken token)
    {
        var results = (await repository.RunReportAsync(procedure, parameters, MaxRows, token)).Results;
        // How long a run took across a change of the clocks is worked out from this
        var layout = new ReportResultLayout { Columns = { ["RunDateTimeUtc"] = new ReportColumnLayout { ConvertToLocalTimeZone = false } } };
        await Task.Run(() =>
        {
            foreach (DataTable table in results.Tables) ReportResult.ConvertDates(table, layout, zone);
        }, token);
        return results;
    }

    private async Task<DataTable> QueryAsync(string procedure, IReadOnlyList<SqlParameter> parameters, CancellationToken token)
    {
        try
        {
            return await repository.QueryAsync(procedure, parameters, token);
        }
        catch (SqlException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static DateTime Local(DateTime utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    private static SqlParameter[] Dates(DateTime fromUtc, DateTime toUtc) => [Date("@FromDate", fromUtc), Date("@ToDate", toUtc)];

    private static SqlParameter[] Filters(JobRunFilters filters) =>
        [Text("@category", filters.Category), Text("@JobName", filters.JobName), new SqlParameter("@MinDurationSec", filters.MinDurationSec), new SqlParameter("@ProblemsOnly", filters.ProblemsOnly)];

    private static SqlParameter Date(string name, DateTime? value) => new(name, SqlDbType.DateTime2) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter Text(string name, string? value) => new(name, SqlDbType.NVarChar, 128) { Value = string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim() };
}
