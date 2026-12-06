/*
    The query stats plans that read one index, from dbo.QueryStatsPlanIndexes: the index by name, as the
    IndexDefinitions collection gives it, in one database of one instance - and the same index on the database's
    other availability group replicas, each collected separately.  Always one row: none read it where the counts are 0.

      PlanIndexID     - the index on @InstanceID itself, for a link to the queries there (dbo.QueryStats_Get @PlanIndexID)
      Queries         - statements on @InstanceID with a plan that reads it
      ReplicaQueries  - the same on every replica, @InstanceID's own included
      HintedQueries   - statements on any replica whose plan forces it: an INDEX hint naming it, which fails once it is
                        gone, or FORCESEEK on it, which fails if no other index can be sought.  Not a lookup - see
                        dbo.QueryStatsPlanIndexes.
      LastHintedRun   - when the last of those was last seen to run

    Only the plans the Query Stats collection captured, and only those read by version 3 of the collector's reading
    on: the heaviest queries, while they still run.  None found doesn't mean nothing uses the index or hints it.
*/
CREATE FUNCTION dbo.IndexPlanUse (
    @InstanceID INT,
    @DatabaseID INT,
    @SchemaName NVARCHAR(128),
    @TableName NVARCHAR(128),
    @IndexName NVARCHAR(128)
)
RETURNS TABLE
AS
RETURN
SELECT PlanIndexID = MAX(CASE WHEN PI.InstanceID = @InstanceID THEN PI.PlanIndexID END),
       Queries = COUNT(DISTINCT CASE WHEN QPI.InstanceID = @InstanceID THEN QPI.StatementID END),
       ReplicaQueries = COUNT(DISTINCT QPI.StatementID),
       HintedQueries = COUNT(DISTINCT CASE WHEN QPI.ForcedIndex = 1 OR QPI.ForceSeek = 1 THEN QPI.StatementID END),
       LastHintedRun = MAX(CASE WHEN QPI.ForcedIndex = 1 OR QPI.ForceSeek = 1 THEN S.LastSeen END)
FROM (SELECT @InstanceID, @DatabaseID
      UNION
      SELECT D.InstanceID, D.DatabaseID
      FROM dbo.DatabasesHADR H
      JOIN dbo.DatabasesHADR R ON R.group_database_id = H.group_database_id
      JOIN dbo.Databases D ON D.DatabaseID = R.DatabaseID
      WHERE H.DatabaseID = @DatabaseID
      AND D.IsActive = 1) M (InstanceID, DatabaseID)
JOIN dbo.PlanIndexes PI WITH (FORCESEEK) ON PI.InstanceID = M.InstanceID
                                         AND PI.DatabaseID = M.DatabaseID
                                         AND PI.TableName = @TableName
                                         AND PI.SchemaName = @SchemaName
                                         AND PI.IndexName = @IndexName
JOIN dbo.QueryStatsPlanIndexes QPI WITH (FORCESEEK) ON QPI.InstanceID = PI.InstanceID
                                                   AND QPI.PlanIndexID = PI.PlanIndexID
LEFT JOIN dbo.QueryStatements S ON S.StatementID = QPI.StatementID;
