using DBADash;
using Microsoft.Data.SqlClient;

namespace DBADashWeb.Test;

/// <summary>
/// Query plans and deadlocks for every instance, for what ReportData.sql has: the query of session 60 has a plan in the last snapshots, 61's wasn't kept
/// and 62 has none.  SQL3 is as if it doesn't collect query stats.  The files are those that the viewers' own tests use.
/// </summary>
internal static class PlanData
{
    public static string Plan(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", name + ".sqlplan"));

    public static string Graph(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Graphs", name + ".xdl"));

    public static void Add(string connectionString)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var command = new SqlCommand("""
            SET NOCOUNT ON;
            UPDATE dbo.RunningQueries
            SET plan_handle = CAST(0x0600 + CAST(InstanceID AS BINARY(4)) AS VARBINARY(64)), query_plan_hash = CAST(InstanceID * 10 + session_id - 60 AS BINARY(8)), statement_start_offset = 0, statement_end_offset = -1
            WHERE session_id IN(60, 61);
            INSERT INTO dbo.QueryPlans(plan_handle,statement_start_offset,statement_end_offset,dbid,query_plan_hash,query_plan_compresed,SnapshotDate)
            SELECT DISTINCT plan_handle, 0, -1, 5, query_plan_hash, @Batch, SYSUTCDATETIME() FROM dbo.RunningQueries WHERE session_id = 60 AND plan_handle IS NOT NULL;

            INSERT INTO dbo.QueryStatements(InstanceID,StatementKey,StatementType,DatabaseID,SchemaName,ObjectName,object_id,sql_handle,statement_start_offset,statement_end_offset,query_hash,FirstSeen,LastSeen,StatementLabel)
            SELECT D.InstanceID, CAST(V.n AS BINARY(20)), 1, D.DatabaseID, 'dbo', 'Order_Get', 1001, 0x0102, 0, V.n * 2, CAST(V.n AS BINARY(8)), SYSUTCDATETIME(), SYSUTCDATETIME(), CONCAT('SELECT ', V.n, ' on ', I.ConnectionID)
            FROM dbo.Databases D JOIN dbo.Instances I ON I.InstanceID = D.InstanceID CROSS JOIN (VALUES(1),(2),(3)) V(n) WHERE D.database_id = 5;
            INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) SELECT InstanceID, 'QueryStats', SYSUTCDATETIME() FROM dbo.Instances WHERE ConnectionID <> 'SQL3';
            INSERT INTO dbo.QueryStats_60MIN(InstanceID,SnapshotDate,StatementID,query_plan_hash,execution_count,total_worker_time,total_elapsed_time,total_logical_reads,total_logical_writes,total_physical_reads,total_clr_time,total_rows,MaxPlanCount,IsCompile,IsOtherPlans,FirstPeriodStart,LastSnapshotDate)
            SELECT S.InstanceID, DATEADD(hh, DATEDIFF(hh, 0, GETUTCDATE()) - V.h, 0), S.StatementID, CAST(77 AS BINARY(8)), 1000, 90000000, 120000000, 500000, 20, 9000, 0, 1000, 1, 0, 0, DATEADD(hh, -V.h - 1, SYSUTCDATETIME()), DATEADD(hh, -V.h, SYSUTCDATETIME())
            FROM dbo.QueryStatements S CROSS JOIN (VALUES(0),(1),(2),(3)) V(h);
            INSERT INTO dbo.QueryStats(InstanceID,SnapshotDate,StatementID,query_plan_hash,PeriodTime,execution_count,total_worker_time,total_elapsed_time,total_logical_reads,total_logical_writes,total_physical_reads,total_clr_time,total_rows,PlanCount,IsCompile,IsOtherPlans)
            SELECT S.InstanceID, DATEADD(mi, -V.m, SYSUTCDATETIME()), S.StatementID, CAST(77 AS BINARY(8)), 300000000, 100, 9000000, 12000000, 50000, 2, 900, 0, 100, 1, 0, 0
            FROM dbo.QueryStatements S CROSS JOIN (VALUES(5),(15),(25),(35)) V(m);
            INSERT INTO dbo.QueryStatsCollection(InstanceID,SnapshotDate,PeriodTime,DMVRowCount,RowsWithDelta,RowsUnattributed,UnattributedWorkerTime,UnattributedElapsedTime,UnattributedExecutions,FamilyCount,FamiliesKept,StatementsKept,RowsPersisted,BaselineCount,BaselineEvictions,ReadDurationMs,ProcessingDurationMs,IsFirstCollection,IsSkipped)
            SELECT DISTINCT InstanceID, SnapshotDate, PeriodTime, 10, 10, 0, 0, 0, 0, 3, 3, 3, 3, 10, 0, 10, 10, 0, 0 FROM dbo.QueryStats;
            INSERT INTO dbo.QueryStatsCollection_60MIN(InstanceID,SnapshotDate,CoveredTime,Collections,SkippedCollections,FirstCollections,UnattributedWorkerTime,UnattributedElapsedTime,UnattributedExecutions,BaselineEvictions,MaxReadDurationMs)
            SELECT DISTINCT InstanceID, SnapshotDate, 3600000000, 12, 0, 0, 0, 0, 0, 0, 10 FROM dbo.QueryStats_60MIN;
            INSERT INTO dbo.QueryStatsPlans(StatementID,query_plan_hash,query_plan_compressed,CaptureDate,AnalysisVersion,MissingIndexCount,MaxMissingIndexImpact)
            SELECT StatementID, CAST(77 AS BINARY(8)), CASE CAST(StatementKey AS INT) WHEN 1 THEN @MissingIndex ELSE @Parallel END, SYSUTCDATETIME(), 1, CASE CAST(StatementKey AS INT) WHEN 1 THEN 1 END, CASE CAST(StatementKey AS INT) WHEN 1 THEN 90 END
            FROM dbo.QueryStatements WHERE CAST(StatementKey AS INT) <> 3;

            INSERT INTO dbo.Deadlocks(InstanceID,EventTime,DeadlockHash,Signature,SignatureVersion,ProcessCount,VictimCount,ResourceCount,IsParallel)
            SELECT I.InstanceID, DATEADD(mi, -V.n * 7, SYSUTCDATETIME()), CAST(V.n AS BINARY(16)), CAST(V.n AS BINARY(8)), 1, 2, 1, 2, 0 FROM dbo.Instances I CROSS JOIN (VALUES(1),(2),(3)) V(n);
            INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) SELECT InstanceID, 'Deadlocks', SYSUTCDATETIME() FROM dbo.Instances;
            INSERT INTO dbo.DeadlockXml(InstanceID,EventTime,DeadlockHash,DeadlockXmlCompressed)
            SELECT InstanceID, EventTime, DeadlockHash, CASE CAST(DeadlockHash AS INT) WHEN 1 THEN @Deadlock ELSE @Deadlocks END FROM dbo.Deadlocks WHERE CAST(DeadlockHash AS INT) <> 3;
            """, cn);
        command.Parameters.AddWithValue("@Batch", SMOBaseClass.Zip(Plan("Batch")));
        command.Parameters.AddWithValue("@MissingIndex", SMOBaseClass.Zip(Plan("AccessHashJoin")));
        command.Parameters.AddWithValue("@Parallel", SMOBaseClass.Zip(Plan("ParallelSpill")));
        command.Parameters.AddWithValue("@Deadlock", SMOBaseClass.Zip(Graph("SharedLockDeadlock")));
        command.Parameters.AddWithValue("@Deadlocks", SMOBaseClass.Zip(Graph("MultipleDeadlocks")));
        command.ExecuteNonQuery();
    }
}
