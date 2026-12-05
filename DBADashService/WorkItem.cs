using AsyncKeyedLock;
using DBADash;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashService
{
    public enum WorkItemPriority
    {
        High = 0,
        Normal = 1,
        Low = 2
    }

    public class WorkItem : IWorkItem
    {
        private static ConcurrentDictionary<string, WorkItemState> WorkItemStates = new();
        public DBADashSource Source { get; set; }
        public virtual CollectionType[] Types { get; set; }
        public Dictionary<string, CustomCollection> CustomCollections { get; set; } = new();

        private WorkItemState _state;

        private WorkItemState State 
        { 
            get 
            {
                _state ??= GetState(Source.ConnectionString);
                return _state;
            }
        }

        public DateTime? PreviousFireTime { get; set; }
        public string Schedule { get; set; } // Track which schedule this work item belongs to

        private Stopwatch EnqueueSW = Stopwatch.StartNew();

        public WorkItemPriority Priority { get; set; } = WorkItemPriority.Normal;

        // Stable unique identifier for deduplication across queue runs
        public string DedupKey => $"{Source.ConnectionID ?? Source.ConnectionString}::{string.Join("|", Types)}{string.Join("|", CustomCollections.Keys.OrderBy(k => k))}";

        public IEnumerable<string> AllTypes => Types.Select(c => c.ToString()).Union(CustomCollections?.Keys.ToArray<string>() ?? []);

        public string Description => $"Collect {string.Join(',', AllTypes)} on schedule {Schedule} from {Source.ConnectionID}";

        private WorkItemState GetState(string connectionString)
        {
            return WorkItemStates.GetOrAdd(connectionString, _ => new WorkItemState());
        }

        public virtual async Task ExecuteAsync(CollectionConfig config, CancellationToken cancellationToken)
        {
            if (!(Types?.Length > 0 || CustomCollections?.Count > 0))
                return;

            // Registered before the check, so a removal either sees this collection running or is seen by it - see CollectionActivity
            using var activity = CollectionActivity.Begin(Source);
            if (!config.IsCollected(Source))
            {
                // Queued or scheduled before its connection was removed, or changed to a new connection string
                Log.Information("Skipping {Types} for {ConnectionID} - it's no longer collected with this configuration", AllTypes, Source.ConnectionID ?? Source.SourceConnection.ConnectionForPrint);
                return;
            }

            var dequeueLatencyMs = EnqueueSW.ElapsedMilliseconds;
            var collectJobs = Types.Contains(CollectionType.Jobs);
            var reportSchedule = Types.Contains(CollectionType.ScheduleInfo);
            var types = (collectJobs || reportSchedule)
                ? Types.Where(t => t != CollectionType.Jobs && t != CollectionType.ScheduleInfo).ToArray()
                : Types;

            if (reportSchedule)
            {
                // Reported independently of the rest of the collection below - schedule info comes entirely
                // from the service's own config and never needs to query the instance, so it must not be
                // blocked by the instance being offline (see ScheduleInfoReporter).
                try
                {
                    var effectiveSchedule = config.GetEffectiveSchedules(Source);
                    var effectiveCustomCollections = Source.CustomCollections.CombineCollections(config.CustomCollections);
                    await ScheduleInfoReporter.ReportAsync(Source, effectiveSchedule, effectiveCustomCollections, config);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error reporting schedule info for instance {Source}", Source.SourceConnection.ConnectionForPrint);
                }
            }

            // After schedule info, which also reports the pause to the repository
            if (CollectionPauseStore.Current.IsPaused(Source.ConnectionID, out var pausedUntil))
            {
                Log.Debug("Skipping {Types} for {ConnectionID} - collections are paused until {PausedUntil:u}", types, Source.ConnectionID, pausedUntil);
                return;
            }

            try
            {
                if (types.Length > 0 || CustomCollections?.Count > 0)
                {
                    var collector = await DBCollector.CreateAsync(Source, config.ServiceName, logInternalPerformanceCounters: config.LogInternalPerformanceCounters);
                    collector.Job_instance_id = State.JobInstanceId;
                    collector.ElasticJobsFromUtc = State.ElasticJobsFromUtc;
                    collector.ElasticJobsDefinitionsHash = State.ElasticJobsDefinitionsHash;
                    collector.ElasticJobsDefinitionsSentUtc = State.ElasticJobsDefinitionsSentUtc;
                    collector.IndexDefinitionsSent = State.IndexDefinitionsSent;
                    collector.IndexUsageSent = State.IndexUsageSent;
                    collector.IsExtendedEventsNotSupportedException = State.IsExtendedEventsNotSupportedException;
                    collector.FailedLoginsBackfillMinutes = config.FailedLoginsBackfillMinutes ??
                        CollectionConfig.DefaultFailedLoginsBackfillMinutes;
                    collector.DeadlockXERingBufferKB = config.GetDeadlockXERingBufferKB();
                    collector.DeadlockBackfillTimeLimitSeconds = config.GetDeadlockBackfillTimeLimitSeconds();
                    collector.ServiceBrokerMaxDatabases = config.GetServiceBrokerMaxDatabases();
                    collector.IndexDefinitionLimits = config.GetIndexDefinitionLimits();
                    collector.ScheduleDeadlockBackfill = true;
                    collector.QueryStatsScheduleInterval = config.GetMaxScheduleInterval(Source, CollectionType.QueryStats);

                    if (SchedulerServiceConfig.Config.IdentityCollectionThreshold.HasValue)
                    {
                        collector.IdentityCollectionThreshold = (int)SchedulerServiceConfig.Config.IdentityCollectionThreshold;
                    }

                    if (PreviousFireTime.HasValue)
                    {
                        collector.PerformanceCollectionPeriodMins =
                            (int)DateTime.UtcNow.Subtract(PreviousFireTime.Value).TotalMinutes + 5;
                    }
                    else
                    {
                        collector.PerformanceCollectionPeriodMins = 30;
                    }

                    // Tri-state: a non-null per-instance list wins (empty => disabled for this instance);
                    // null inherits the global list.  Empty overall => nothing collected (no auto-defaults).
                    collector.PerfmonCounters = Source.PerfmonCounters ?? config.PerfmonCounters ?? new List<PerfmonCounter>();

                    using (var op = SerilogTimings.Operation.Begin("Collect {Types} from instance {Source} on schedule {Schedule} with priority {Priority}. Dequeue latency {LatencyMs}ms.",
                               string.Join(", ", types.Select(s => s.ToString())),
                               Source.SourceConnection.ConnectionForPrint,
                               Schedule,
                               Priority,
                               dequeueLatencyMs))
                    {
                        await collector.CollectAsync(types);

                        if (!State.IsExtendedEventsNotSupportedException && collector.IsExtendedEventsNotSupportedException)
                        {
                            Log.Information(
                                "Disabling Extended events collection for {Source}. Instance type doesn't support extended events",
                                Source.SourceConnection.ConnectionForPrint);
                            State.IsExtendedEventsNotSupportedException = true;
                        }

                        op.Complete();
                    }

                    if (CustomCollections?.Count > 0)
                    {
                        using var op = SerilogTimings.Operation.Begin("Collect Custom Collections {Types} from instance {Source}",
                            string.Join(", ", CustomCollections.Select(s => s.Key)),
                            Source.SourceConnection.ConnectionForPrint);
                        await collector.CollectAsync(CustomCollections);
                        op.Complete();
                    }

                    var fileName = DBADashSource.GenerateFileName(Source.SourceConnection.ConnectionForFileName);
                    var written = false;
                    try
                    {
                        await DestinationHandling.WriteAllDestinationsAsync(collector.Data, Source, fileName, config);
                        collector.CacheCollectedText();
                        collector.CacheCollectedPlans();
                        collector.CommitReadPositions();
                        // Advanced here rather than straight after the collection: the next run asks msdb for
                        // history above this id, so moving it for a batch that never reached a destination
                        // would step over that history until the service restarts and the watermark resets.
                        // JobHistory_Upd derives its own watermark from the repository, so re-reading the same
                        // rows imports nothing twice.
                        State.JobInstanceId = collector.Job_instance_id;
                        // Same reasoning for elastic job executions, which ElasticJobs_Upd upserts.  Only when this
                        // work item collected them: the state is shared by the connection's work items, so another
                        // running at the same time would otherwise put back the values it started with.
                        if (collector.Data.Tables.Contains(ElasticJobsTables.ExecutionsTableName))
                        {
                            State.ElasticJobsFromUtc = collector.ElasticJobsFromUtc;
                            State.ElasticJobsDefinitionsHash = collector.ElasticJobsDefinitionsHash;
                            State.ElasticJobsDefinitionsSentUtc = collector.ElasticJobsDefinitionsSentUtc;
                        }
                        // Likewise the index definitions sent - only once they're written, so definitions that never
                        // reached the repository are sent again
                        if (collector.Data.Tables.Contains(IndexDefinitionTables.DatabasesTableName))
                        {
                            State.IndexDefinitionsSent = collector.IndexDefinitionsSent;
                        }
                        // And the index usage: rows not sent are the ones unchanged since the last collection written
                        if (collector.Data.Tables.Contains(IndexUsageTables.CollectionTableName))
                        {
                            State.IndexUsageSent = collector.IndexUsageSent;
                        }
                        written = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Error writing {FileName} to destination. File will be copied to {Folder}",
                            fileName, SchedulerServiceConfig.FailedMessageFolder);
                        await FailedMessageFolder.WriteAsync(collector.Data,
                            SchedulerServiceConfig.FailedMessageFolder, fileName, config);
                    }

                    // Outside the try above, so nothing the backfill does can be mistaken for this run's write failing.
                    // Only after a run that reached its destination: one that didn't is likely to find the backfill's
                    // destination unavailable too, and the backfill stays pending for the next run to schedule.
                    if (written && types.Contains(CollectionType.Deadlocks) && collector.IsDeadlockBackfillPending)
                    {
                        await DeadlockBackfillWorkItem.ScheduleAsync(Source, config, cancellationToken);
                    }
                }

                if (collectJobs)
                {
                    await CollectJobsAsync(Source, State, config, cancellationToken);
                }
            }
            catch (DatabaseConnectionException ex)
            {
                OfflineInstances.Add(Source, ex.InnerException.Message);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error collecting types {Types} from instance {Source}",
                    string.Join(", ", Types.Select(s => s.ToString())),
                    Source.SourceConnection.ConnectionForPrint);
            }
        }

        private static async Task CollectJobsAsync(DBADashSource cfg, WorkItemState state,
            CollectionConfig config, CancellationToken cancellationToken)
        {
            const int MAX_TIME_SINCE_LAST_JOB_COLLECTION = 1430;

            var minsSinceLastCollection = DateTime.Now.Subtract(state.JobCollectDate).TotalMinutes;
            var forcedCollectionDate = state.JobCollectDate.AddMinutes(MAX_TIME_SINCE_LAST_JOB_COLLECTION);

            var collector = await DBCollector.CreateAsync(cfg, config.ServiceName, config.LogInternalPerformanceCounters);

            if (state.JobCollectDate == DateTime.MinValue)
            {
                Log.Debug("Skipping setting JobLastModified (First collection on startup) on {Source}",
                    cfg.SourceConnection.ConnectionForPrint);
            }
            else if (DateTime.Now < forcedCollectionDate)
            {
                collector.JobLastModified = state.JobLastModified;
                Log.Debug("Setting JobLastModified to {JobLastModified}. Forced collection will run after {ForcedCollectionDate}. {MinsSinceLastCollection}mins since last collection ({LastCollected}) on {Source}",
                    state.JobLastModified, forcedCollectionDate, minsSinceLastCollection.ToString("N0"),
                    state.JobCollectDate, cfg.SourceConnection.ConnectionForPrint);
            }
            else
            {
                Log.Debug("Skipping setting JobLastModified to {JobLastModified} - forcing job collection to run. {MinsSinceLastCollection}mins since last collection ({LastCollected}) on {Source}.",
                    state.JobLastModified, minsSinceLastCollection.ToString("N0"),
                    state.JobCollectDate, cfg.SourceConnection.ConnectionForPrint);
            }

            await collector.CollectAsync(CollectionType.Jobs);
            bool containsJobs = collector.Data.Tables.Contains("Jobs");

            if (containsJobs)
            {
                var fileName = DBADashSource.GenerateFileName(cfg.SourceConnection.ConnectionForFileName);
                try
                {
                    await DestinationHandling.WriteAllDestinationsAsync(collector.Data, cfg, fileName, config);

                    // Only once the jobs have been written: this is what the next run compares against to
                    // decide nothing has changed, so advancing it for a batch that never arrived would leave
                    // the change unstored until the ~daily forced collection came round.
                    state.JobLastModified = collector.JobLastModified;
                    state.JobCollectDate = DateTime.Now;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error writing {FileName} to destination. File will be copied to {Folder}",
                        fileName, SchedulerServiceConfig.FailedMessageFolder);
                    await FailedMessageFolder.WriteAsync(collector.Data,
                        SchedulerServiceConfig.FailedMessageFolder, fileName, config);
                }
            }
            else if (collector.JobsSkippedNoChange)
            {
                // Collection ran but nothing changed since JobLastModified, so no data was written.  Emit a
                // heartbeat so CollectionDatesStatus knows Jobs is still being collected on schedule and
                // doesn't flag it as overdue.  JobCollectDate is deliberately left unchanged so the ~daily
                // forced collection still runs relative to the last *actual* collection.
                await CollectionHeartbeatReporter.ReportAsync(cfg, new[] { nameof(CollectionType.Jobs) }, config);
            }
        }
    }
}