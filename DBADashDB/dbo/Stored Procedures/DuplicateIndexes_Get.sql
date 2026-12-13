CREATE PROC dbo.DuplicateIndexes_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    @IncludeOverlapping BIT = 0,
    /* The first result only - for dbo.IndexFindings_Get, which reads it with INSERT ... EXEC */
    @FindingsOnly BIT = 0
)
AS
/*
    Indexes that duplicate others on the same table, from the IndexDefinitions collection - a native take on the duplicate
    checks of sp_BlitzIndex.  Rowstore indexes in use only: not disabled, not hypothetical.  Each row is an index (the one
    that could go) and the index that makes it redundant:

      Exact duplicate          - the same key columns in the same order and direction, the same filter, and each holds
                                 every column the other does - the same included columns, or differing only by a
                                 clustered key column one includes, which both hold anyway.  Of the two, the one that
                                 isn't a constraint, isn't unique, or was created later is the one shown to go.
      Covered by a wider index - its key columns lead the other's key, and every column it holds the other holds too, with
                                 the same filter: the other serves every seek it does.  Not when it is unique and the
                                 other doesn't enforce the same - that is "Covered, but unique".
      Same keys as clustered   - a nonclustered index keyed exactly as the clustered index.  Narrower, so it can be
                                 cheaper to scan - but rarely worth its upkeep.
      Same leading key column  - @IncludeOverlapping only: two nonclustered indexes on the same first key column, with
                                 the same filter, that are none of the above.  Often one index could serve both; a
                                 judgement, not a duplicate.

    Every kind needs the same filter - the same filter_definition, as SQL Server normalizes it, or neither filtered.  A
    filtered index holds a subset of the rows: one beside an unfiltered index on the same keys, or two filtered
    differently, are a deliberate choice, and no one index serves both without the smaller giving up its filter.

    A nonclustered index holds the clustered index's keys as well as its own columns, so they count as held.  The drop
    script is for an index that isn't a constraint, and that no query the Query Stats collection captured names in a
    hint - that query fails once it is gone (dbo.IndexPlanUse).  One it hasn't captured can, so check before running it.

    The second result is how the collection went for each database: one skipped or failing has no duplicates found.
*/
SET NOCOUNT ON

CREATE TABLE #Scope (InstanceID INT PRIMARY KEY);

INSERT INTO #Scope (InstanceID)
SELECT ID
FROM @InstanceIDs
WHERE @InstanceID IS NULL OR ID = @InstanceID;

/* Instance level views pass @InstanceID alone */
IF NOT EXISTS (SELECT 1 FROM #Scope) AND @InstanceID IS NOT NULL
BEGIN
    INSERT INTO #Scope (InstanceID) VALUES (@InstanceID);
END;

/* The rowstore indexes in use - clustered and nonclustered */
CREATE TABLE #Ix (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    type TINYINT NOT NULL,
    is_unique BIT NOT NULL,
    IsConstraint BIT NOT NULL,
    filter_definition NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    KeyColumns NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NOT NULL,
    IncludedColumns NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    KeyColumnCount SMALLINT NOT NULL,
    LeadingKeyColumn NVARCHAR(258) COLLATE DATABASE_DEFAULT NOT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, object_id, index_id)
);

INSERT INTO #Ix (InstanceID, DatabaseID, object_id, index_id, IndexName, type, is_unique, IsConstraint, filter_definition, KeyColumns,
                 IncludedColumns, KeyColumnCount, LeadingKeyColumn)
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       I.index_id,
       I.IndexName,
       I.type,
       I.is_unique,
       CASE WHEN I.is_primary_key = 1 OR I.is_unique_constraint = 1 THEN 1 ELSE 0 END,
       I.filter_definition,
       I.KeyColumns,
       I.IncludedColumns,
       I.KeyColumnCount,
       I.LeadingKeyColumn
FROM #Scope S
JOIN dbo.IndexDefinitions I WITH (FORCESEEK) ON I.InstanceID = S.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = I.DatabaseID
WHERE D.IsActive = 1
AND (@DatabaseID IS NULL OR I.DatabaseID = @DatabaseID)
AND I.type IN (1, 2)
AND I.is_disabled = 0
AND I.is_hypothetical = 0
AND I.KeyColumns IS NOT NULL
AND I.LeadingKeyColumn IS NOT NULL
OPTION (RECOMPILE);

/*  Pairs that could be related: the same table and the same first key column - every kind needs that.  A is the index that
    could go, B the one that makes it redundant, so each pair is here both ways round. */
CREATE TABLE #Pair (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    AIndexID INT NOT NULL,
    BIndexID INT NOT NULL,
    KeysEqual BIT NOT NULL,
    AKeyLeadsB BIT NOT NULL,
    SameFilter BIT NOT NULL,
    IsCovered BIT NULL,
    Kind TINYINT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, object_id, AIndexID, BIndexID)
);

INSERT INTO #Pair (InstanceID, DatabaseID, object_id, AIndexID, BIndexID, KeysEqual, AKeyLeadsB, SameFilter)
SELECT A.InstanceID,
       A.DatabaseID,
       A.object_id,
       A.index_id,
       B.index_id,
       KE.KeysEqual,
       /* "[a], [b]" leads "[a], [b], [c]" - followed by the separator, so "[a]" doesn't lead "[ab]" */
       CASE WHEN KE.KeysEqual = 1
                 OR (A.KeyColumnCount < B.KeyColumnCount AND LEFT(B.KeyColumns, DATALENGTH(A.KeyColumns) / 2 + 2) = A.KeyColumns + N', ')
            THEN 1 ELSE 0 END,
       CASE WHEN EXISTS (SELECT A.filter_definition INTERSECT SELECT B.filter_definition) THEN 1 ELSE 0 END
FROM #Ix A
JOIN #Ix B ON B.InstanceID = A.InstanceID
           AND B.DatabaseID = A.DatabaseID
           AND B.object_id = A.object_id
           AND B.index_id <> A.index_id
           AND B.LeadingKeyColumn = A.LeadingKeyColumn
CROSS APPLY (SELECT KeysEqual = CASE WHEN A.KeyColumns = B.KeyColumns THEN 1 ELSE 0 END) KE
/* Only a nonclustered index can be the one to go */
WHERE A.type = 2;

/*  The columns each B holds: its own, and for a nonclustered index the clustered index's keys, which every row of it
    carries.  Only for the indexes in a pair whose A's key leads its own. */
CREATE TABLE #Held (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    index_id INT NOT NULL,
    ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, object_id, index_id, ColumnName)
);

INSERT INTO #Held (InstanceID, DatabaseID, object_id, index_id, ColumnName)
SELECT DISTINCT B.InstanceID, B.DatabaseID, B.object_id, B.index_id, C.ColumnName
FROM (SELECT DISTINCT InstanceID, DatabaseID, object_id, BIndexID AS index_id
      FROM #Pair
      WHERE AKeyLeadsB = 1
      AND SameFilter = 1) B
JOIN #Ix BI ON BI.InstanceID = B.InstanceID AND BI.DatabaseID = B.DatabaseID AND BI.object_id = B.object_id AND BI.index_id = B.index_id
JOIN dbo.IndexDefinitionColumns C WITH (FORCESEEK)
    ON C.InstanceID = B.InstanceID
    AND C.DatabaseID = B.DatabaseID
    AND C.object_id = B.object_id
    AND (C.index_id = B.index_id
         OR (BI.type = 2 AND C.index_id = 1 AND C.key_ordinal > 0));

UPDATE P
    SET P.IsCovered = CASE WHEN NOT EXISTS (SELECT 1
                                            FROM dbo.IndexDefinitionColumns AC WITH (FORCESEEK)
                                            WHERE AC.InstanceID = P.InstanceID
                                            AND AC.DatabaseID = P.DatabaseID
                                            AND AC.object_id = P.object_id
                                            AND AC.index_id = P.AIndexID
                                            AND (AC.key_ordinal > 0 OR AC.is_included_column = 1)
                                            AND NOT EXISTS (SELECT 1
                                                            FROM #Held H
                                                            WHERE H.InstanceID = P.InstanceID
                                                            AND H.DatabaseID = P.DatabaseID
                                                            AND H.object_id = P.object_id
                                                            AND H.index_id = P.BIndexID
                                                            AND H.ColumnName = AC.ColumnName))
                           THEN 1 ELSE 0 END
FROM #Pair P
WHERE P.AKeyLeadsB = 1
AND P.SameFilter = 1;

/*  1 Exact duplicate, 2 Covered by a wider index, 3 Covered, but unique, 4 Same keys as clustered.  An exact duplicate -
    the same keys and filter, each covering the other - is shown once: the index to go is the one that isn't a constraint,
    isn't unique, or was created later.  Otherwise each would show as covered by the other, both with a drop script. */
UPDATE P
    SET P.Kind = CASE WHEN B.type = 2 AND P.KeysEqual = 1 AND P.SameFilter = 1 AND P.IsCovered = 1 AND R.IsCovered = 1
                      THEN CASE WHEN A.IsConstraint < B.IsConstraint
                                     OR (A.IsConstraint = B.IsConstraint AND A.is_unique < B.is_unique)
                                     OR (A.IsConstraint = B.IsConstraint AND A.is_unique = B.is_unique AND A.index_id > B.index_id)
                                THEN 1 END
                      WHEN B.type = 2 AND P.IsCovered = 1
                      /* Unique, it enforces something the other doesn't - unless the other is unique on the same key */
                      THEN CASE WHEN A.is_unique = 0 OR (B.is_unique = 1 AND P.KeysEqual = 1) THEN 2 ELSE 3 END
                      WHEN B.type = 1 AND P.KeysEqual = 1 AND P.SameFilter = 1
                      THEN CASE WHEN A.is_unique = 0 OR B.is_unique = 1 THEN 4 ELSE 3 END END
FROM #Pair P
JOIN #Ix A ON A.InstanceID = P.InstanceID AND A.DatabaseID = P.DatabaseID AND A.object_id = P.object_id AND A.index_id = P.AIndexID
JOIN #Ix B ON B.InstanceID = P.InstanceID AND B.DatabaseID = P.DatabaseID AND B.object_id = P.object_id AND B.index_id = P.BIndexID
LEFT JOIN #Pair R ON R.InstanceID = P.InstanceID AND R.DatabaseID = P.DatabaseID AND R.object_id = P.object_id AND R.AIndexID = P.BIndexID AND R.BIndexID = P.AIndexID;

/*  5 Same leading key column: two nonclustered indexes with the same filter, related no other way, either way round -
    once a pair */
IF @IncludeOverlapping = 1
BEGIN
    UPDATE P
        SET P.Kind = 5
    FROM #Pair P
    JOIN #Ix B ON B.InstanceID = P.InstanceID AND B.DatabaseID = P.DatabaseID AND B.object_id = P.object_id AND B.index_id = P.BIndexID
    WHERE P.Kind IS NULL
    AND B.type = 2
    AND P.AIndexID < P.BIndexID
    AND P.SameFilter = 1
    AND NOT EXISTS (SELECT 1
                    FROM #Pair R
                    WHERE R.InstanceID = P.InstanceID
                    AND R.DatabaseID = P.DatabaseID
                    AND R.object_id = P.object_id
                    AND R.AIndexID = P.BIndexID
                    AND R.BIndexID = P.AIndexID
                    /* An exact duplicate shown the other way round among them */
                    AND R.Kind IS NOT NULL);
END;

SELECT P.InstanceID,
       P.DatabaseID,
       P.object_id,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       TableName = A.SchemaName + N'.' + A.ObjectName,
       Kind = K.KindName,
       IndexName = A.IndexName,
       IndexKeys = A.KeyColumns,
       IndexIncludes = A.IncludedColumns,
       IndexFilter = A.filter_definition,
       IndexUnique = A.is_unique,
       IndexConstraint = CASE WHEN A.is_primary_key = 1 THEN 'Primary key' WHEN A.is_unique_constraint = 1 THEN 'Unique constraint' END,
       IndexSizeMB = A.used_pages / 128.0,
       OtherIndexName = B.IndexName,
       OtherIndexType = CASE WHEN B.type = 1 THEN 'Clustered' ELSE 'Nonclustered' END,
       OtherIndexKeys = B.KeyColumns,
       OtherIndexIncludes = B.IncludedColumns,
       OtherIndexFilter = B.filter_definition,
       OtherIndexSizeMB = B.used_pages / 128.0,
       Rows = A.row_count,
       PlanQueries = NULLIF(PU.ReplicaQueries, 0),
       HintedQueries = NULLIF(PU.HintedQueries, 0),
       PU.LastHintedRun,
       Advice = CASE WHEN A.is_primary_key = 1 OR A.is_unique_constraint = 1
                     THEN K.Advice + N'  It is a constraint: drop it with ALTER TABLE ... DROP CONSTRAINT only once nothing - a foreign key, say - relies on it.'
                     ELSE K.Advice END
                + CASE WHEN PU.HintedQueries > 0
                       THEN N'  ' + CAST(PU.HintedQueries AS NVARCHAR(10)) + N' captured ' + CASE WHEN PU.HintedQueries = 1 THEN N'query names' ELSE N'queries name' END
                            + N' it in a hint, so ' + CASE WHEN PU.HintedQueries = 1 THEN N'it fails' ELSE N'they fail' END + N' once it is gone: change ' + CASE WHEN PU.HintedQueries = 1 THEN N'it' ELSE N'them' END + N' to name the other index first.'
                       ELSE N'' END,
       DropScript = CASE WHEN P.Kind IN (1, 2, 4) AND A.is_primary_key = 0 AND A.is_unique_constraint = 0 AND ISNULL(PU.HintedQueries, 0) = 0
                         THEN CONCAT(N'USE ', QUOTENAME(D.name), N';', NCHAR(13), NCHAR(10),
                                     /* A memory-optimized table's index is part of the table: DROP INDEX doesn't apply */
                                     CASE WHEN A.is_memory_optimized = 1
                                          THEN CONCAT(N'ALTER TABLE ', QUOTENAME(A.SchemaName), N'.', QUOTENAME(A.ObjectName), N' DROP INDEX ', QUOTENAME(A.IndexName), N';')
                                          ELSE CONCAT(N'DROP INDEX ', QUOTENAME(A.IndexName), N' ON ', QUOTENAME(A.SchemaName), N'.', QUOTENAME(A.ObjectName), N';') END) END,
       IndexFirstSeen = A.FirstSeen,
       Collected = DS.CollectedDate,
       /* The table's name in parts, for its definition - TableName joins them */
       A.SchemaName,
       A.ObjectName
FROM #Pair P
JOIN dbo.IndexDefinitions A ON A.InstanceID = P.InstanceID AND A.DatabaseID = P.DatabaseID AND A.object_id = P.object_id AND A.index_id = P.AIndexID
JOIN dbo.IndexDefinitions B ON B.InstanceID = P.InstanceID AND B.DatabaseID = P.DatabaseID AND B.object_id = P.object_id AND B.index_id = P.BIndexID
JOIN dbo.Instances Inst ON Inst.InstanceID = P.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = P.DatabaseID
LEFT JOIN dbo.IndexDefinitionDatabases DS ON DS.InstanceID = P.InstanceID AND DS.DatabaseID = P.DatabaseID
/* The queries whose captured plans read the index that could go, on any replica */
OUTER APPLY dbo.IndexPlanUse(P.InstanceID, P.DatabaseID, A.SchemaName, A.ObjectName, A.IndexName) PU
CROSS APPLY (SELECT KindName = CASE P.Kind WHEN 1 THEN 'Exact duplicate'
                                           WHEN 2 THEN 'Covered by a wider index'
                                           WHEN 3 THEN 'Covered, but unique'
                                           WHEN 4 THEN 'Same keys as clustered'
                                           WHEN 5 THEN 'Same leading key column' END,
                    Advice = CASE P.Kind WHEN 1 THEN N'The other index is the same index: every seek and scan it serves, the other does too, and each write maintains both.'
                                         WHEN 2 THEN N'The other index''s key starts with this one''s and it holds every column this one does, so it serves every seek this one does.  This one is smaller, so a scan of it is cheaper - rarely worth maintaining both.'
                                         WHEN 3 THEN N'The other index serves every seek this one does, but this one is unique and the other doesn''t enforce that.  Making the other unique isn''t the same: it is unique on more columns.  Keep it, unless the uniqueness is enforced some other way.'
                                         WHEN 4 THEN N'Keyed as the clustered index, which serves every seek it does.  Narrower, so it can be cheaper to scan - for COUNT(*), say - but it is rarely worth its upkeep.'
                                         WHEN 5 THEN N'Both lead with the same column.  A seek on that column alone can use either, so often one index - the key columns of one, then the other''s, with the columns either includes - could serve both.  Compare how each is used before changing them.' END) K
WHERE P.Kind IS NOT NULL
ORDER BY P.Kind, A.used_pages DESC, Inst.InstanceDisplayName, D.name, TableName, A.IndexName;

IF @FindingsOnly = 1
    RETURN;

/* How the collection went for each database in scope */
SELECT DS.InstanceID,
       DS.DatabaseID,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       Status = CASE DS.Status WHEN 0 THEN 'Collected' WHEN 1 THEN 'Unchanged' WHEN 2 THEN 'Skipped - too many indexes' WHEN 3 THEN 'Error' END,
       DS.StatusMessage,
       Indexes = DS.IndexCount,
       LastVisited = DS.SnapshotDate,
       Collected = DS.CollectedDate,
       LastChanged = DS.ChangedDate,
       DS.DurationMs
FROM #Scope S
JOIN dbo.IndexDefinitionDatabases DS WITH (FORCESEEK) ON DS.InstanceID = S.InstanceID
JOIN dbo.Instances Inst ON Inst.InstanceID = DS.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = DS.DatabaseID
WHERE D.IsActive = 1
AND (@DatabaseID IS NULL OR DS.DatabaseID = @DatabaseID)
ORDER BY CASE WHEN DS.Status IN (2, 3) THEN 0 ELSE 1 END, Inst.InstanceDisplayName, D.name
OPTION (RECOMPILE);
