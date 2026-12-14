CREATE PROC dbo.IndexFindings_Get (
    @InstanceIDs dbo.IDs READONLY,
    @InstanceID INT = NULL,
    @DatabaseID INT = NULL,
    /* Unused and rarely used: tracked for at least this long - see dbo.UnusedIndexes_Get */
    @MinDaysTracked INT = 7,
    /*  Too small to matter: unused, rarely used, duplicate, covered and wide indexes smaller than @MinSizeMB are left out
        unless written at least @MinWritesPerDay times a day.  Writes are the IndexUsage collection's, so without it size
        alone decides. */
    @MinSizeMB INT = 100,
    @MinWritesPerDay INT = 1000,
    /* High priority only for an index this big, or written this many times a day - see Priority below */
    @HighSizeMB INT = 10240,
    @HighWritesPerDay INT = 100000,
    /* Missing: wanted at least this many times in the last 7 days, by queries it would make this much cheaper on average */
    @MissingMinUses BIGINT = 100,
    @MissingMinImpact FLOAT = 50,
    /* The most beneficial suggestions considered, before those thresholds - apart from @Top, so the counts don't depend on how many are listed */
    @MissingTop INT = 1000,
    /* Heaps this size or larger */
    @HeapMinMB INT = 100,
    /* Tables with more nonclustered indexes than this */
    @MaxNonclusteredIndexes INT = 10,
    /* Indexes with more key columns than this, or more key and included columns together */
    @MaxKeyColumns INT = 5,
    @MaxColumns INT = 15,
    /*  Clustered indexes whose key is wider than this many bytes - the key is copied into every nonclustered index.  The
        declared size: a variable-length column counts as its maximum.  32 bytes is two GUIDs.  Low priority however wide:
        there can be good reasons for a longer key, and changing it is a rebuild. */
    @MaxClusteredKeyBytes INT = 32,
    /* Indexes this size or larger with a fill factor below @LowFillFactor */
    @LowFillFactor INT = 80,
    @FillFactorMinMB INT = 100,
    /* Only this finding (as named in the Finding column), and only this priority - the summary's drill-down */
    @Finding VARCHAR(50) = NULL,
    @Priority TINYINT = NULL,
    @Top INT = 1000
)
AS
/*
    What is worth looking at in the indexes, in one list across the instances in scope, most important first - a native
    take on sp_BlitzIndex.  From the index collections, each optional: what one doesn't collect isn't found.

      From the other index reports, as they find them (each read with its first result only):
        Missing        - dbo.MissingIndexes_Get: suggestions still made, wanted often enough by queries they would help enough,
                         weighed against the table's indexes - one may serve it already, or with columns added
        Duplicates     - dbo.DuplicateIndexes_Get: exact duplicates, and indexes another covers
        Unused         - dbo.UnusedIndexes_Get: not read since tracked, and rarely used
      From the IndexDefinitions collection here:
        disabled and hypothetical indexes, large heaps, heaps with a nonclustered primary key, tables with many
        indexes, wide clustered keys, wide indexes, non-unique clustered indexes, low fill factors

    Priority: 1 High - a big or busy index (@HighSizeMB, @HighWritesPerDay) costing writes and space for nothing, or a
    table that can't be used.  2 Medium - worth acting on after a look.  3 Low - worth knowing.  Within a priority, the
    largest or most beneficial first.  An unused or duplicate index too small and too rarely written to matter
    (@MinSizeMB, @MinWritesPerDay) isn't listed.  The definitions are the same
    on every availability group replica, so what is found from them is shown once - from the primary where it is in
    scope - as Unused Indexes shows usage.  Missing indexes are each replica's own.

    Scripts only, to review and run - nothing here changes anything.  Two results: how many of each finding there are in
    all, then the findings themselves, the first @Top of them.
*/
SET NOCOUNT ON

/* The temp tables here are named apart from those of the procedures read with INSERT ... EXEC: a procedure called from
   here that makes a #Unused of its own would compile against this one's instead */
CREATE TABLE #FFinding (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NULL,
    Priority TINYINT NOT NULL,
    Finding VARCHAR(50) COLLATE DATABASE_DEFAULT NOT NULL,
    TableName NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    /* A missing index's lists its columns, each list up to 4,000 characters */
    Detail NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    SizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    Reads BIGINT NULL,
    Writes BIGINT NULL,
    WritesPerDay DECIMAL(19, 1) NULL,
    EstimatedBenefit FLOAT NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Script NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    /* The size or benefit the findings of a priority are ordered by */
    Rank FLOAT NOT NULL,
    /*  A missing index's suggestion, for the report's script link: it weighs it against the table's definition and the
        table's other suggestions, as the Missing Indexes report's does */
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    EqualityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    InequalityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    IncludedColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    AvgImpact FLOAT NULL
);

/* ---------------------------------------------------------------- Missing */
CREATE TABLE #FMissing (
    InstanceID INT NOT NULL,
    MissingIndexID INT NOT NULL,
    DatabaseID INT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    EqualityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    InequalityColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    IncludedColumns NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    EstimatedBenefit FLOAT NULL,
    Uses BIGINT NULL,
    UserSeeks BIGINT NULL,
    UserScans BIGINT NULL,
    AvgQueryCost FLOAT NULL,
    AvgImpact FLOAT NULL,
    SinceStartBenefit FLOAT NULL,
    SinceStartUses BIGINT NULL,
    SinceStartAvgQueryCost FLOAT NULL,
    SinceStartAvgImpact FLOAT NULL,
    LastUsed DATETIME2 NULL,
    Status VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    PlanStatements INT NULL,
    DMVQueries INT NULL,
    OtherSuggestionsOnTable INT NULL,
    CreateIndex NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    FirstSeen DATETIME2 NULL,
    FirstCollected DATETIME2 NULL,
    LastCollected DATETIME2 NULL,
    object_id INT NULL
);

INSERT INTO #FMissing
EXEC dbo.MissingIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @StillSuggested = 1,
                            @Top = @MissingTop, @FindingsOnly = 1;

/* The suggestions wanted often enough, with their table among the collected definitions, where it is */
SELECT M.InstanceID,
       M.MissingIndexID,
       M.DatabaseID,
       M.[Database],
       M.TableName,
       M.SchemaName,
       M.ObjectName,
       M.EqualityColumns,
       M.InequalityColumns,
       M.IncludedColumns,
       M.Uses,
       M.AvgImpact,
       M.EstimatedBenefit,
       M.OtherSuggestionsOnTable,
       M.CreateIndex,
       M.object_id
INTO #FMissingFound
FROM #FMissing M
WHERE M.DatabaseID IS NOT NULL
AND ISNULL(M.Uses, 0) >= @MissingMinUses
AND ISNULL(M.AvgImpact, 0) >= @MissingMinImpact;

/*  Each suggestion weighed against the indexes its table has, as the plan viewer weighs a plan's (TableIndexAdvisor) -
    without the plan, so from the columns alone.  So the reader sees "add two included columns to IX_X" rather than a new
    index that is nearly IX_X.  For the Detail, Advice and priority only: the scripts that change an existing index come
    from TableIndexAdvisor itself, through the report's script link, which has the table's full definition - where it
    is stored, its other suggestions, its columns' types.

    The columns of each suggestion's lists: the DMV gives them as "[a], [b]", with any ] in a name doubled.  Split on the
    "], [" between names once the doubled ] are set aside - binary, as a linguistic collation can ignore the control
    characters that stand in for them.  Each list in its order, for the columns the advice names.

    The names stay binary here and in #FMissingIxCol, to be compared exactly as TableIndexAdvisor does: on a case-sensitive
    database a and A are two columns, whatever the repository's collation.  Both come from that database's metadata, so
    they are in the same case where they are the same column. */
SELECT M.InstanceID,
       M.MissingIndexID,
       L.Kind,
       Seq = L.KindOrder * 10000
             + ROW_NUMBER() OVER (PARTITION BY M.InstanceID, M.MissingIndexID, L.Kind
                                  ORDER BY CHARINDEX(NCHAR(30) + S.value + NCHAR(30), NCHAR(30) + P.List + NCHAR(30))),
       ColumnName = CONVERT(NVARCHAR(128), REPLACE(S.value, NCHAR(31), N']')) COLLATE Latin1_General_BIN2
INTO #FMissingCol
FROM #FMissingFound M
/* E: equality, R: range (inequality), N: included */
CROSS APPLY (VALUES ('E', 1, M.EqualityColumns), ('R', 2, M.InequalityColumns), ('N', 3, M.IncludedColumns)) L (Kind, KindOrder, Columns)
CROSS APPLY (SELECT List = REPLACE(REPLACE(SUBSTRING(CONVERT(NVARCHAR(MAX), L.Columns) COLLATE Latin1_General_BIN2, 2, LEN(L.Columns) - 2),
                                           N']]', NCHAR(31)), N'], [', NCHAR(30))) P
CROSS APPLY STRING_SPLIT(P.List, NCHAR(30)) S
WHERE M.object_id IS NOT NULL
AND L.Columns IS NOT NULL;

/* The columns of the indexes of their tables that can serve a seek: enabled or not, rowstore, not hypothetical */
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       I.index_id,
       I.type,
       C.key_ordinal,
       C.is_included_column,
       C.index_column_id,
       ColumnName = C.ColumnName COLLATE Latin1_General_BIN2,
       C.TypeName
INTO #FMissingIxCol
FROM (SELECT DISTINCT InstanceID, DatabaseID, object_id FROM #FMissingFound WHERE object_id IS NOT NULL) T
JOIN dbo.IndexDefinitions I ON I.InstanceID = T.InstanceID AND I.DatabaseID = T.DatabaseID AND I.object_id = T.object_id
JOIN dbo.IndexDefinitionColumns C ON C.InstanceID = I.InstanceID AND C.DatabaseID = I.DatabaseID AND C.object_id = I.object_id AND C.index_id = I.index_id
WHERE I.type IN (1, 2)
AND I.is_hypothetical = 0
AND I.is_memory_optimized = 0;

CREATE CLUSTERED INDEX IX_FMissingIxCol ON #FMissingIxCol (InstanceID, DatabaseID, object_id, index_id);

/*  Each suggestion and each index of its table: how far the index's key serves the suggestion's seek, and what it lacks.
    Equality columns are listed in the table's column order, not by selectivity - for the query that asked, any order of
    them seeks equally well - so a key whose leading columns are the same set, in any order, matches (EqualityMatched).
    Full: every equality column first, then one of the range columns - the whole seek.  A nonclustered index carries
    the clustering key, and the clustered index every column, so neither lacks what it has already. */
SELECT M.InstanceID,
       M.MissingIndexID,
       I.index_id,
       I.IndexName,
       I.type,
       I.is_unique,
       I.is_primary_key,
       IsConstraint = CAST(CASE WHEN I.is_primary_key = 1 OR I.is_unique_constraint = 1 THEN 1 ELSE 0 END AS BIT),
       I.is_disabled,
       I.has_filter,
       I.KeyColumns,
       I.KeyColumnCount,
       Described = CONCAT(CONVERT(NVARCHAR(MAX), I.IndexName), N' (', I.KeyColumns, N')', N' INCLUDE (' + I.IncludedColumns + N')'),
       N.EqCount,
       N.NeedCount,
       EqualityMatched = ISNULL(EM.FirstOther - 1, I.KeyColumnCount),
       IsFull = CAST(CASE WHEN ISNULL(EM.FirstOther - 1, I.KeyColumnCount) = N.EqCount
                           AND (N.RangeCount = 0
                                OR EXISTS (SELECT 1
                                           FROM #FMissingIxCol K
                                           JOIN #FMissingCol R ON R.ColumnName = K.ColumnName
                                           WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
                                           AND K.key_ordinal = N.EqCount + 1
                                           AND R.InstanceID = M.InstanceID AND R.MissingIndexID = M.MissingIndexID AND R.Kind = 'R'))
                          THEN 1 ELSE 0 END AS BIT),
       Lacking = CASE WHEN I.type = 1 THEN 0 ELSE LK.Lacking END,
       LackingList = CASE WHEN I.type = 1 THEN NULL ELSE LL.LackingList END,
       /* The key columns it seeks on now, the one after them, and whether those it shares with the suggestion are all bits */
       LL.LeadingList,
       LL.NextKey,
       LL.SharedAllBit,
       /* Re-created to serve both: its key, then the suggestion's key columns it hasn't */
       RK.ReplaceKeys
INTO #FMissingVsIx
FROM #FMissingFound M
JOIN dbo.IndexDefinitions I ON I.InstanceID = M.InstanceID AND I.DatabaseID = M.DatabaseID AND I.object_id = M.object_id
CROSS APPLY (SELECT EqCount = SUM(CASE WHEN C.Kind = 'E' THEN 1 ELSE 0 END),
                    RangeCount = SUM(CASE WHEN C.Kind = 'R' THEN 1 ELSE 0 END),
                    NeedCount = COUNT(*)
             FROM #FMissingCol C
             WHERE C.InstanceID = M.InstanceID AND C.MissingIndexID = M.MissingIndexID) N
/* The first key column that isn't an equality column */
OUTER APPLY (SELECT FirstOther = MIN(K.key_ordinal)
             FROM #FMissingIxCol K
             WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
             AND K.key_ordinal > 0
             AND NOT EXISTS (SELECT 1
                             FROM #FMissingCol E
                             WHERE E.InstanceID = M.InstanceID AND E.MissingIndexID = M.MissingIndexID AND E.Kind = 'E'
                             AND E.ColumnName = K.ColumnName)) EM
/* The suggestion's columns it doesn't hold: in its key, included, or - for a nonclustered index - the clustered key */
CROSS APPLY (SELECT Lacking = COUNT(*)
             FROM #FMissingCol C
             WHERE C.InstanceID = M.InstanceID AND C.MissingIndexID = M.MissingIndexID
             AND NOT EXISTS (SELECT 1
                             FROM #FMissingIxCol H
                             WHERE H.InstanceID = I.InstanceID AND H.DatabaseID = I.DatabaseID AND H.object_id = I.object_id
                             AND (H.index_id = I.index_id OR (H.type = 1 AND H.key_ordinal > 0))
                             AND H.ColumnName = C.ColumnName)) LK
CROSS APPLY (SELECT LackingList = STUFF((SELECT N', ' + QUOTENAME(C.ColumnName)
                                         FROM #FMissingCol C
                                         WHERE C.InstanceID = M.InstanceID AND C.MissingIndexID = M.MissingIndexID
                                         AND NOT EXISTS (SELECT 1
                                                         FROM #FMissingIxCol H
                                                         WHERE H.InstanceID = I.InstanceID AND H.DatabaseID = I.DatabaseID AND H.object_id = I.object_id
                                                         AND (H.index_id = I.index_id OR (H.type = 1 AND H.key_ordinal > 0))
                                                         AND H.ColumnName = C.ColumnName)
                                         ORDER BY C.Seq
                                         FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N''),
                    LeadingList = STUFF((SELECT N', ' + QUOTENAME(K.ColumnName)
                                         FROM #FMissingIxCol K
                                         WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
                                         AND K.key_ordinal BETWEEN 1 AND ISNULL(EM.FirstOther - 1, I.KeyColumnCount)
                                         ORDER BY K.key_ordinal
                                         FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N''),
                    NextKey = (SELECT QUOTENAME(K.ColumnName) COLLATE DATABASE_DEFAULT
                               FROM #FMissingIxCol K
                               WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
                               AND K.key_ordinal = ISNULL(EM.FirstOther - 1, I.KeyColumnCount) + 1),
                    SharedAllBit = CASE WHEN EXISTS (SELECT 1
                                                     FROM #FMissingIxCol K
                                                     WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
                                                     AND K.key_ordinal BETWEEN 1 AND ISNULL(EM.FirstOther - 1, I.KeyColumnCount)
                                                     AND ISNULL(K.TypeName, N'') <> N'bit')
                                        THEN 0 ELSE 1 END) LL
CROSS APPLY (SELECT ReplaceKeys = I.KeyColumns
                                  + ISNULL((SELECT N', ' + QUOTENAME(C.ColumnName)
                                            FROM #FMissingCol C
                                            WHERE C.InstanceID = M.InstanceID AND C.MissingIndexID = M.MissingIndexID AND C.Kind IN ('E', 'R')
                                            AND NOT EXISTS (SELECT 1
                                                            FROM #FMissingIxCol K
                                                            WHERE K.InstanceID = I.InstanceID AND K.DatabaseID = I.DatabaseID AND K.object_id = I.object_id AND K.index_id = I.index_id
                                                            AND K.key_ordinal > 0
                                                            AND K.ColumnName = C.ColumnName)
                                            ORDER BY C.Seq
                                            FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), N'')) RK
WHERE M.object_id IS NOT NULL
AND I.type IN (1, 2)
AND I.is_hypothetical = 0
AND I.is_memory_optimized = 0;

/*  What each index means for the suggestion, as TableIndexAdvisor finds it, by group:
      1  It covers it already - or would but is disabled
      2  It seeks on these columns and lacks only columns to include: widened, it serves both
      3  Its key is the start of the suggestion's: re-created with a wider key, it serves both
      4-6  As 1-3, but it can't be used or changed so - a filter, a constraint, a unique key
      7  It seeks on some of the equality columns and lacks a column or two: included, it is a compromise
      8  It shares the leading equality columns, and no more - unless only bits, and little else wanted
    Filtered indexes are taken as not serving the suggestion: the optimizer asked for an index without the filter. */
SELECT V.*,
       G.Grp,
       G.Tie,
       G.Summary,
       G.Text,
       Caveats = CASE WHEN V.is_disabled = 1 OR (V.is_unique = 1 AND V.IsConstraint = 0)
                      THEN N'  Note it is ' + CASE WHEN V.is_disabled = 1 AND V.is_unique = 1 AND V.IsConstraint = 0 THEN N'disabled and it is unique'
                                                   WHEN V.is_disabled = 1 THEN N'disabled' ELSE N'unique' END + N'.'
                      ELSE N'' END
INTO #FMissingNote
FROM #FMissingVsIx V
CROSS APPLY (SELECT Filtered = N'it is filtered, and the optimizer asked for an index without the filter: it serves only a query that always meets the filter, with literals - a parameter can''t be matched against a filtered index unless the statement is compiled for its value (OPTION (RECOMPILE)).',
                    Lacks = CASE WHEN V.Lacking <= 6 THEN N'only ' + V.LackingList
                                 ELSE CONCAT(V.Lacking, N' of the ', V.NeedCount, N' columns this suggestion wants') END) W
CROSS APPLY (
    SELECT CASE WHEN V.has_filter = 1 THEN 4 ELSE 1 END,
           0,
           CASE WHEN V.has_filter = 1 THEN V.IndexName + N' would cover it, but is filtered'
                WHEN V.is_disabled = 1 THEN V.IndexName + N' would cover it, but is disabled'
                ELSE N'already covered by ' + V.IndexName END,
           CASE WHEN V.type = 1 THEN N'The clustered index ' + V.IndexName + N' already seeks on these columns and holds every column'
                ELSE V.Described + N' already seeks on these columns and holds every column wanted' END
           + CASE WHEN V.has_filter = 1 THEN N', but ' + W.Filtered
                  WHEN V.is_disabled = 1 THEN N', but it is disabled: rebuilding it (ALTER INDEX ... REBUILD) enables it.'
                  ELSE N'.  Creating an index on a table clears its suggestions, so this one is probably older than the index - check it is still made, at the next missing index collection, before adding anything.' END
    WHERE V.IsFull = 1 AND V.Lacking = 0
    UNION ALL
    SELECT CASE WHEN V.IsConstraint = 0 AND V.has_filter = 0 THEN 2 ELSE 5 END,
           V.Lacking,
           CASE WHEN V.IsConstraint = 0 AND V.has_filter = 0 THEN N'or add ' + CASE WHEN V.Lacking <= 6 THEN V.LackingList ELSE CONCAT(V.Lacking, N' columns') END + N' to ' + V.IndexName
                WHEN V.has_filter = 1 THEN N'close to filtered ' + V.IndexName
                ELSE N'close to ' + V.IndexName END,
           V.Described + N' already seeks on these columns and lacks ' + W.Lacks
           + CASE WHEN V.has_filter = 1 THEN N', but ' + W.Filtered
                  WHEN V.IsConstraint = 1 THEN N'.  It is the index of the ' + CASE WHEN V.is_primary_key = 1 THEN N'primary key' ELSE N'unique constraint' END
                                               + N', which can''t be re-created with included columns while the constraint uses it - the suggestion as a separate index, or the constraint dropped and added again, are the choices.'
                  ELSE N': adding ' + CASE WHEN V.Lacking = 1 THEN N'it as an included column' ELSE N'them as included columns' END
                       + N' covers these queries without another index to maintain.  Every query that uses it reads a wider index afterwards.' END
    WHERE V.IsFull = 1 AND V.Lacking > 0
    UNION ALL
    SELECT CASE WHEN V.is_unique = 0 AND V.IsConstraint = 0 AND V.has_filter = 0 THEN 3 ELSE 6 END,
           -V.EqualityMatched,
           CASE WHEN V.is_unique = 0 AND V.IsConstraint = 0 AND V.has_filter = 0 THEN N'or re-create ' + V.IndexName + N' with a wider key'
                WHEN V.has_filter = 1 THEN N'close to filtered ' + V.IndexName
                ELSE N'close to unique ' + V.IndexName END,
           V.Described + N' is keyed on the start of this suggestion''s key'
           + CASE WHEN V.is_unique = 1 OR V.IsConstraint = 1 THEN N', but it is unique: more key columns would change what it enforces, so it can''t simply be widened.'
                  WHEN V.has_filter = 1 THEN N', but ' + W.Filtered
                  ELSE N': re-created as (' + V.ReplaceKeys + N') with the included columns of both, it still serves every query ' + V.IndexName
                       + N' serves now - its key is the new key''s leading columns - and this one too, one index to maintain instead of two.  The key is wider, so the index is bigger.' END
    WHERE V.IsFull = 0 AND V.EqualityMatched > 0 AND V.EqualityMatched = V.KeyColumnCount AND V.type = 2
    UNION ALL
    SELECT 7,
           V.Lacking * 1000 - V.EqualityMatched,
           N'or, as a compromise, add ' + V.LackingList + N' to ' + V.IndexName,
           V.Described + N' seeks on ' + V.LeadingList + N' and holds every other column this suggestion wants but ' + V.LackingList + N'.  With '
           + CASE WHEN V.Lacking = 1 THEN N'it added as an included column' ELSE N'them added as included columns' END
           + N', it answers these queries without lookups, but still seeks only on ' + V.LeadingList
           + N' and checks the rest row by row: worth it when few rows match that - check how many - and no new index to maintain.'
           + CASE WHEN V.NextKey IS NOT NULL
                  THEN N'  Seeking on the rest too needs a new index: putting them in this one''s key ahead of ' + V.NextKey
                       + N' would change it for every query that seeks on ' + V.NextKey + N' now.'
                  ELSE N'' END
    WHERE V.IsFull = 0 AND V.EqualityMatched > 0 AND NOT (V.EqualityMatched = V.KeyColumnCount AND V.type = 2)
    AND V.type = 2 AND V.IsConstraint = 0 AND V.is_disabled = 0 AND V.has_filter = 0
    AND V.Lacking BETWEEN 1 AND CASE WHEN V.NeedCount / 3 < 2 THEN V.NeedCount / 3 ELSE 2 END
    UNION ALL
    SELECT 8,
           -V.EqualityMatched,
           N'overlaps ' + V.IndexName,
           CONCAT(V.IndexName, N' (', V.KeyColumns, N') starts with ', V.EqualityMatched, N' of this suggestion''s ', V.EqCount,
                  CASE WHEN V.EqCount = 1 THEN N' equality column' ELSE N' equality columns' END, N': it can seek on ',
                  CASE WHEN V.EqualityMatched = 1 THEN N'that one' ELSE N'those' END,
                  N', leaving the rest as residual predicates.  Before adding another index, check whether one index could serve both.')
    WHERE V.IsFull = 0 AND V.EqualityMatched > 0 AND NOT (V.EqualityMatched = V.KeyColumnCount AND V.type = 2)
    AND NOT (V.type = 2 AND V.IsConstraint = 0 AND V.is_disabled = 0 AND V.has_filter = 0
             AND V.Lacking BETWEEN 1 AND CASE WHEN V.NeedCount / 3 < 2 THEN V.NeedCount / 3 ELSE 2 END)
    AND NOT (V.SharedAllBit = 1 AND V.Lacking * 2 > V.NeedCount)
) G (Grp, Tie, Summary, Text);

/*  What is said about each suggestion.  An index that serves it - as it is, or changed by a script - is said alone.
    Otherwise up to two: the one that looks right but can't be used or changed, the one a column or two short of
    covering, then those that share its leading columns.  An enabled index before a disabled one that serves it as well. */
WITH Ranked AS (
    SELECT N.*,
           InCategory = ROW_NUMBER() OVER (PARTITION BY N.InstanceID, N.MissingIndexID, CASE WHEN N.Grp <= 6 THEN 1 ELSE N.Grp END
                                           ORDER BY N.Grp, N.Tie, N.is_disabled, N.IndexName)
    FROM #FMissingNote N
),
Kept AS (
    SELECT R.*,
           Place = ROW_NUMBER() OVER (PARTITION BY R.InstanceID, R.MissingIndexID ORDER BY R.Grp, R.Tie, R.is_disabled, R.IndexName),
           Best = MIN(R.Grp) OVER (PARTITION BY R.InstanceID, R.MissingIndexID)
    FROM Ranked R
    WHERE R.InCategory <= CASE WHEN R.Grp = 8 THEN 2 ELSE 1 END
)
SELECT K.InstanceID,
       K.MissingIndexID,
       K.Place,
       K.Grp,
       K.IndexName,
       K.is_disabled,
       K.Summary,
       Text = K.Text + K.Caveats
INTO #FMissingSaid
FROM Kept K
WHERE K.Place <= CASE WHEN K.Best <= 3 THEN 1 ELSE 2 END;

INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, EstimatedBenefit, Advice, Script, Rank,
                       SchemaName, ObjectName, EqualityColumns, InequalityColumns, IncludedColumns, AvgImpact)
SELECT M.InstanceID,
       M.DatabaseID,
       M.object_id,
       /* Covered already: worth knowing, not acting on - unless the index is disabled */
       CASE WHEN N1.Grp = 1 AND N1.is_disabled = 0 THEN 3 ELSE 2 END,
       'Missing index',
       M.TableName,
       NULL,
       /* NVARCHAR(MAX) pieces: with only bounded inputs, + and CONCAT stop at 4,000 characters */
       CONCAT(CONVERT(NVARCHAR(MAX), N'On '),
              ISNULL(CONVERT(NVARCHAR(MAX), M.EqualityColumns) + CASE WHEN M.InequalityColumns IS NOT NULL THEN N', ' ELSE N'' END, N''), M.InequalityColumns,
              CONVERT(NVARCHAR(MAX), N' INCLUDE (') + M.IncludedColumns + N')',
              N': wanted ', FORMAT(M.Uses, 'N0'), N' times in 7 days, ', FORMAT(M.AvgImpact, 'N0'), N'% cheaper on average',
              N' - ' + N1.Summary),
       M.EstimatedBenefit,
       CASE WHEN M.object_id IS NULL
            THEN N'SQL Server''s suggestion, from the missing index DMVs.  Weigh it against the indexes the table has - one of them may need only a column added - and against its other suggestions'
            ELSE CONCAT(CONVERT(NVARCHAR(MAX), N'SQL Server''s suggestion, from the missing index DMVs, weighed against the table''s indexes as last collected.  '),
                        ISNULL(N1.Text + ISNULL(N'  ' + N2.Text, N''), N'None of them is close to it.'),
                        /* Where there is a script - not where an index covers it */
                        CASE WHEN ISNULL(N1.Grp, 0) <> 1
                              AND EXISTS (SELECT 1
                                          FROM dbo.IndexDefinitions I
                                          WHERE I.InstanceID = M.InstanceID AND I.DatabaseID = M.DatabaseID AND I.object_id = M.object_id
                                          AND I.IndexName = SN.SuggestedName)
                             THEN N'  The table already has an index named ' + SN.SuggestedName + N', the name the suggestion''s script gives this one: rename it before creating it.' END,
                        N'  Weigh it against the table''s other suggestions too') END
       + CASE WHEN M.OtherSuggestionsOnTable > 0 THEN N' (' + CAST(M.OtherSuggestionsOnTable AS NVARCHAR(10)) + N' more)' ELSE N'' END
       + N': one index can often serve several.  Every index added is maintained by every write to the table.',
       /* The suggestion's own - none where an index covers it already.  The report's link weighs it against the table. */
       CASE WHEN N1.Grp = 1 THEN NULL ELSE M.CreateIndex END,
       ISNULL(M.EstimatedBenefit, 0),
       M.SchemaName,
       M.ObjectName,
       M.EqualityColumns,
       M.InequalityColumns,
       M.IncludedColumns,
       M.AvgImpact
FROM #FMissingFound M
LEFT JOIN #FMissingSaid N1 ON N1.InstanceID = M.InstanceID AND N1.MissingIndexID = M.MissingIndexID AND N1.Place = 1
LEFT JOIN #FMissingSaid N2 ON N2.InstanceID = M.InstanceID AND N2.MissingIndexID = M.MissingIndexID AND N2.Place = 2
/* The name the suggestion's script gives the index - as dbo.MissingIndexes_Get names it */
CROSS APPLY (SELECT SuggestedName = LEFT(N'IX_' + M.ObjectName + N'_'
                                         + REPLACE(REPLACE(REPLACE(ISNULL(CONVERT(NVARCHAR(MAX), M.EqualityColumns), N'')
                                                                   + CASE WHEN M.EqualityColumns IS NOT NULL AND M.InequalityColumns IS NOT NULL THEN N', ' ELSE N'' END
                                                                   + ISNULL(M.InequalityColumns, N''), N'[', N''), N']', N''), N', ', N'_'), 128)) SN;

/* ---------------------------------------------------------------- Duplicates */
CREATE TABLE #FDuplicate (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Kind VARCHAR(50) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    IndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexUnique BIT NULL,
    IndexConstraint VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexSizeMB DECIMAL(19, 2) NULL,
    OtherIndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexType VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    OtherIndexSizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    PlanQueries INT NULL,
    HintedQueries INT NULL,
    LastHintedRun DATETIME2 NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    DropScript NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFirstSeen DATETIME2 NULL,
    Collected DATETIME2 NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
);

INSERT INTO #FDuplicate
EXEC dbo.DuplicateIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @IncludeOverlapping = 0,
                              @FindingsOnly = 1;

/* ---------------------------------------------------------------- Unused */
CREATE TABLE #FUnused (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    object_id INT NOT NULL,
    Instance NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Database] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    TableName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    Kind VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    IndexType VARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    IndexKeys NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexIncludes NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexFilter NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    IndexUnique BIT NULL,
    IndexSizeMB DECIMAL(19, 2) NULL,
    Rows BIGINT NULL,
    Reads BIGINT NULL,
    Seeks BIGINT NULL,
    Scans BIGINT NULL,
    Lookups BIGINT NULL,
    Writes BIGINT NULL,
    LastRead DATETIME2 NULL,
    LastWrite DATETIME2 NULL,
    TrackedSince DATETIME2 NULL,
    DaysTracked DECIMAL(9, 1) NULL,
    Replicas INT NULL,
    ReplicasCollected INT NULL,
    PlanQueries INT NULL,
    HintedQueries INT NULL,
    LastHintedRun DATETIME2 NULL,
    Advice NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    DropScript NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    UsageCollected DATETIME2 NULL,
    DefinitionsCollected DATETIME2 NULL,
    SchemaName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ObjectName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
);

INSERT INTO #FUnused
EXEC dbo.UnusedIndexes_Get @InstanceIDs = @InstanceIDs, @InstanceID = @InstanceID, @DatabaseID = @DatabaseID, @MinDaysTracked = @MinDaysTracked,
                           @IncludeRarelyUsed = 1, @FindingsOnly = 1;

/* ---------------------------------------------------------------- From the definitions */

CREATE TABLE #FScope (InstanceID INT PRIMARY KEY);

INSERT INTO #FScope (InstanceID)
SELECT ID
FROM @InstanceIDs
WHERE @InstanceID IS NULL OR ID = @InstanceID;

/* Instance level views pass @InstanceID alone */
IF NOT EXISTS (SELECT 1 FROM #FScope) AND @InstanceID IS NOT NULL
BEGIN
    INSERT INTO #FScope (InstanceID) VALUES (@InstanceID);
END;

/* The databases with index definitions, each shown once: an availability group database from its primary if that is in
   scope, as dbo.UnusedIndexes_Get does */
CREATE TABLE #FDB (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    GroupDatabaseID UNIQUEIDENTIFIER NULL,
    IsPrimary BIT NOT NULL,
    IsShown BIT NOT NULL DEFAULT (0),
    PRIMARY KEY (InstanceID, DatabaseID)
);

INSERT INTO #FDB (InstanceID, DatabaseID, GroupDatabaseID, IsPrimary)
SELECT DD.InstanceID,
       DD.DatabaseID,
       H.group_database_id,
       ISNULL(H.IsPrimary, 0)
FROM #FScope S
JOIN dbo.IndexDefinitionDatabases DD WITH (FORCESEEK) ON DD.InstanceID = S.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = DD.DatabaseID
OUTER APPLY (SELECT TOP (1) HA.group_database_id,
                    IsPrimary = CASE WHEN HA.is_local = 1 AND HA.is_primary_replica = 1 THEN 1 ELSE 0 END
             FROM dbo.DatabasesHADR HA
             WHERE HA.DatabaseID = DD.DatabaseID
             ORDER BY HA.is_local DESC) H
WHERE D.IsActive = 1
AND DD.CollectedDate IS NOT NULL
AND (@DatabaseID IS NULL OR DD.DatabaseID = @DatabaseID)
OPTION (RECOMPILE);

WITH Ranked AS (
    SELECT IsShown,
           rnum = ROW_NUMBER() OVER (PARTITION BY GroupDatabaseID,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN InstanceID END,
                                                  CASE WHEN GroupDatabaseID IS NULL THEN DatabaseID END
                                     ORDER BY IsPrimary DESC, InstanceID)
    FROM #FDB
)
UPDATE Ranked
    SET IsShown = 1
WHERE rnum = 1;

/*  How often each index is written - from the IndexUsage collection, on every availability group replica, as writes
    happen on whichever is primary.  The databases whose usage counts for each shown: itself and its other replicas, as
    dbo.UnusedIndexes_Get adds them up. */
CREATE TABLE #FMember (
    InstanceID INT NOT NULL,
    DatabaseID INT NOT NULL,
    MemberInstanceID INT NOT NULL,
    MemberDatabaseID INT NOT NULL,
    PRIMARY KEY (InstanceID, DatabaseID, MemberDatabaseID)
);

INSERT INTO #FMember (InstanceID, DatabaseID, MemberInstanceID, MemberDatabaseID)
SELECT DB.InstanceID, DB.DatabaseID, DB.InstanceID, DB.DatabaseID
FROM #FDB DB
WHERE DB.IsShown = 1
UNION
SELECT DB.InstanceID, DB.DatabaseID, MD.InstanceID, MD.DatabaseID
FROM #FDB DB
JOIN dbo.DatabasesHADR HA ON HA.group_database_id = DB.GroupDatabaseID
JOIN dbo.Databases MD ON MD.DatabaseID = HA.DatabaseID
WHERE DB.IsShown = 1
AND MD.IsActive = 1;

/* Days each database's usage is known for - the longest of its replicas.  None where usage isn't collected. */
SELECT M.InstanceID,
       M.DatabaseID,
       Days = MAX(DATEDIFF(mi, UD.TrackedSince, UD.SnapshotDate)) / 1440.0
INTO #FTracked
FROM #FMember M
JOIN dbo.IndexUsageDatabases UD WITH (FORCESEEK) ON UD.InstanceID = M.MemberInstanceID AND UD.DatabaseID = M.MemberDatabaseID
GROUP BY M.InstanceID, M.DatabaseID;

SELECT M.InstanceID,
       M.DatabaseID,
       U.object_id,
       U.index_id,
       Writes = SUM(U.TotalUpdates)
INTO #FWrites
FROM #FMember M
JOIN dbo.IndexUsageStats U WITH (FORCESEEK) ON U.InstanceID = M.MemberInstanceID AND U.DatabaseID = M.MemberDatabaseID
WHERE U.TotalUpdates > 0
GROUP BY M.InstanceID, M.DatabaseID, U.object_id, U.index_id;

/* The indexes of the databases shown, with what the rules below need */
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       I.index_id,
       I.SchemaName,
       I.ObjectName,
       I.IndexName,
       I.type,
       I.is_disabled,
       I.is_hypothetical,
       I.is_unique,
       I.is_primary_key,
       I.is_unique_constraint,
       I.fill_factor,
       I.KeyColumnCount,
       IncludedColumnCount = CASE WHEN I.IncludedColumns IS NULL THEN 0
                                  ELSE (LEN(I.IncludedColumns) - LEN(REPLACE(I.IncludedColumns, N'], [', N''))) / 4 + 1 END,
       I.KeyColumns,
       I.IncludedColumns,
       I.row_count,
       SizeMB = CAST(I.used_pages / 128.0 AS DECIMAL(19, 2)),
       /* NULL where usage isn't collected for the database */
       WritesPerDay = CAST(ISNULL(W.Writes, 0) / NULLIF(T.Days, 0) AS DECIMAL(19, 1)),
       DatabaseName = D.name
INTO #FIx
FROM #FDB DB
JOIN dbo.IndexDefinitions I WITH (FORCESEEK) ON I.InstanceID = DB.InstanceID AND I.DatabaseID = DB.DatabaseID
JOIN dbo.Databases D ON D.DatabaseID = DB.DatabaseID
LEFT JOIN #FTracked T ON T.InstanceID = DB.InstanceID AND T.DatabaseID = DB.DatabaseID
LEFT JOIN #FWrites W ON W.InstanceID = I.InstanceID AND W.DatabaseID = I.DatabaseID AND W.object_id = I.object_id AND W.index_id = I.index_id
WHERE DB.IsShown = 1;

/*  Unused and rarely used, as dbo.UnusedIndexes_Get finds them, with their writes a day there - not unique indexes, which
    enforce something without being read.  Unused: high if big or busy, medium if written, low if not.  Rarely used:
    medium if big or busy. */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, Reads, Writes, WritesPerDay, Advice, Script, Rank)
SELECT U.InstanceID,
       U.DatabaseID,
       U.object_id,
       CASE WHEN U.Kind = 'Unused' AND C.IsBig = 1 THEN 1
            WHEN U.Kind = 'Unused' AND U.Writes > 0 THEN 2
            WHEN U.Kind = 'Unused' THEN 3
            WHEN C.IsBig = 1 THEN 2
            ELSE 3 END,
       CASE WHEN U.Kind = 'Unused' THEN 'Unused index' ELSE 'Rarely used index' END,
       U.TableName,
       U.IndexName,
       CASE WHEN U.Kind = 'Unused'
            THEN CONCAT(N'Not read in ', U.DaysTracked, N' days, written ', FORMAT(U.Writes, 'N0'), N' times')
            ELSE CONCAT(N'Read ', FORMAT(U.Reads, 'N0'), N' and written ', FORMAT(U.Writes, 'N0'), N' times in ', U.DaysTracked, N' days') END
       + CASE WHEN U.HintedQueries > 0 THEN N' - named in a hint' ELSE N'' END,
       U.IndexSizeMB,
       U.Rows,
       U.Reads,
       U.Writes,
       C.WritesPerDay,
       U.Advice,
       U.DropScript,
       /* What it costs: its writes, then its size */
       ISNULL(C.WritesPerDay, 0) * 1000000.0 + ISNULL(U.IndexSizeMB, 0)
FROM #FUnused U
CROSS APPLY (SELECT WritesPerDay = CAST(U.Writes / NULLIF(U.DaysTracked, 0) AS DECIMAL(19, 1))) W
CROSS APPLY (SELECT W.WritesPerDay,
                    IsSmall = CASE WHEN ISNULL(U.IndexSizeMB, 0) < @MinSizeMB AND ISNULL(W.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END,
                    IsBig = CASE WHEN U.IndexSizeMB >= @HighSizeMB OR W.WritesPerDay >= @HighWritesPerDay THEN 1 ELSE 0 END) C
WHERE C.IsSmall = 0;

/*  Duplicates, each database once as for the rest from the definitions.  An exact duplicate is high if big or busy, else
    medium; one covered by another index medium if big or busy, else low. */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, WritesPerDay, Advice, Script, Rank)
SELECT D.InstanceID,
       D.DatabaseID,
       D.object_id,
       CASE WHEN D.Kind = 'Covered, but unique' THEN 3
            WHEN D.Kind = 'Exact duplicate' THEN CASE WHEN C.IsBig = 1 THEN 1 ELSE 2 END
            WHEN C.IsBig = 1 THEN 2
            ELSE 3 END,
       CASE D.Kind WHEN 'Exact duplicate' THEN 'Duplicate index'
                   WHEN 'Covered by a wider index' THEN 'Covered index'
                   WHEN 'Same keys as clustered' THEN 'Same keys as clustered'
                   ELSE 'Covered unique index' END,
       D.TableName,
       D.IndexName,
       CONCAT(D.Kind, N': ', D.OtherIndexName, N' (', D.OtherIndexType, N')')
       + CASE WHEN D.HintedQueries > 0 THEN N' - named in a hint' ELSE N'' END,
       D.IndexSizeMB,
       D.Rows,
       C.WritesPerDay,
       D.Advice,
       D.DropScript,
       ISNULL(C.WritesPerDay, 0) * 1000000.0 + ISNULL(D.IndexSizeMB, 0)
FROM #FDuplicate D
JOIN #FDB DB ON DB.InstanceID = D.InstanceID AND DB.DatabaseID = D.DatabaseID AND DB.IsShown = 1
OUTER APPLY (SELECT TOP (1) I.WritesPerDay
             FROM #FIx I
             WHERE I.InstanceID = D.InstanceID AND I.DatabaseID = D.DatabaseID AND I.object_id = D.object_id AND I.IndexName = D.IndexName) I
CROSS APPLY (SELECT I.WritesPerDay,
                    IsSmall = CASE WHEN ISNULL(D.IndexSizeMB, 0) < @MinSizeMB AND ISNULL(I.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END,
                    IsBig = CASE WHEN D.IndexSizeMB >= @HighSizeMB OR I.WritesPerDay >= @HighWritesPerDay THEN 1 ELSE 0 END) C
WHERE C.IsSmall = 0;

/* Each table: whether it is a heap, and how many nonclustered indexes it has */
SELECT InstanceID,
       DatabaseID,
       object_id,
       IsHeap = MAX(CASE WHEN type = 0 THEN 1 ELSE 0 END),
       HeapMB = SUM(CASE WHEN type = 0 THEN SizeMB END),
       NonclusteredIndexes = SUM(CASE WHEN type IN (2, 6) AND is_hypothetical = 0 THEN 1 ELSE 0 END)
INTO #FTable
FROM #FIx
GROUP BY InstanceID, DatabaseID, object_id;

CREATE UNIQUE CLUSTERED INDEX IX_FTable ON #FTable (InstanceID, DatabaseID, object_id);

/* Script helpers: the database, then the index on its table */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, WritesPerDay, Advice, Script, Rank)
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       R.Priority,
       R.Finding,
       I.SchemaName + N'.' + I.ObjectName,
       I.IndexName,
       R.Detail,
       I.SizeMB,
       I.row_count,
       I.WritesPerDay,
       R.Advice,
       CASE WHEN R.Script IS NOT NULL THEN CONCAT(N'USE ', QUOTENAME(I.DatabaseName), N';', NCHAR(13), NCHAR(10), R.Script) END,
       I.SizeMB
FROM #FIx I
CROSS APPLY (SELECT OnTable = QUOTENAME(I.IndexName) + N' ON ' + QUOTENAME(I.SchemaName) + N'.' + QUOTENAME(I.ObjectName)) N
JOIN #FTable T ON T.InstanceID = I.InstanceID AND T.DatabaseID = I.DatabaseID AND T.object_id = I.object_id
/* Too small to matter, as for unused and duplicate indexes - for a heap's primary key, the heap's size */
CROSS APPLY (SELECT IsSmall = CASE WHEN (CASE WHEN I.is_primary_key = 1 AND T.IsHeap = 1 THEN T.HeapMB ELSE I.SizeMB END) < @MinSizeMB
                                        AND ISNULL(I.WritesPerDay, 0) < @MinWritesPerDay THEN 1 ELSE 0 END) S
/* A clustered key's declared size in bytes, and whether it has a variable-length column, so is up to that size */
OUTER APPLY (SELECT KeyBytes = SUM(C.max_length),
                    IsVariable = MAX(CASE WHEN C.TypeName IN (N'varchar', N'nvarchar', N'varbinary', N'sysname', N'sql_variant') THEN 1 ELSE 0 END)
             FROM dbo.IndexDefinitionColumns C WITH (FORCESEEK)
             WHERE I.type = 1
             AND C.InstanceID = I.InstanceID
             AND C.DatabaseID = I.DatabaseID
             AND C.object_id = I.object_id
             AND C.index_id = I.index_id
             AND C.key_ordinal > 0) K
CROSS APPLY (
    /* A disabled clustered index leaves its table unreadable */
    SELECT 1, 'Disabled clustered index', N'Disabled: the table can''t be read or written until it is rebuilt',
           N'A disabled clustered index takes its table out of use: queries on it fail.  Rebuilding it brings the table back - and its nonclustered indexes, which were disabled with it, are rebuilt only when each is.',
           N'ALTER INDEX ' + N.OnTable + N' REBUILD;'
    WHERE I.is_disabled = 1 AND I.type IN (1, 5)
    UNION ALL
    SELECT 2, 'Disabled index', N'Disabled: kept as a definition, not maintained or used',
           N'A disabled index keeps its definition only.  Rebuild it to use it again, or drop it if it isn''t wanted - left disabled, it is a rebuild away from being maintained again, by anything that rebuilds every index.',
           N'-- Use it again:' + NCHAR(13) + NCHAR(10) + N'-- ALTER INDEX ' + N.OnTable + N' REBUILD;' + NCHAR(13) + NCHAR(10) + N'DROP INDEX ' + N.OnTable + N';'
    WHERE I.is_disabled = 1 AND I.type NOT IN (0, 1, 5) AND I.is_primary_key = 0 AND I.is_unique_constraint = 0
    UNION ALL
    /* A constraint's index can't be dropped with DROP INDEX: rebuilt, or the constraint dropped - a decision about the table */
    SELECT 2, 'Disabled index', CASE WHEN I.is_primary_key = 1 THEN N'Disabled primary key: not enforced, maintained or used' ELSE N'Disabled unique constraint: not enforced, maintained or used' END,
           N'A disabled constraint''s index keeps its definition only, and the constraint isn''t enforced while it is disabled: rows that break it can be added, and rebuilding it then fails.  Rebuild it to enforce the constraint again.  If the constraint isn''t wanted, drop it with ALTER TABLE ... DROP CONSTRAINT - once nothing, such as a foreign key, relies on it.',
           N'ALTER INDEX ' + N.OnTable + N' REBUILD;'
    WHERE I.is_disabled = 1 AND I.type NOT IN (0, 1, 5) AND (I.is_primary_key = 1 OR I.is_unique_constraint = 1)
    UNION ALL
    SELECT 2, 'Hypothetical index', N'Hypothetical: left behind by the Database Engine Tuning Advisor',
           N'A hypothetical index has statistics and no data: the tuning advisor creates them to test ideas and should remove them.  Nothing uses it; its statistics are kept up to date all the same.',
           N'DROP INDEX ' + N.OnTable + N';'
    WHERE I.is_hypothetical = 1
    UNION ALL
    SELECT 3, 'Large heap', CONCAT(N'Heap of ', FORMAT(I.SizeMB, 'N0'), N' MB, ', FORMAT(I.row_count, 'N0'), N' rows', N', ' + CAST(NULLIF(T.NonclusteredIndexes, 0) AS NVARCHAR(10)) + N' nonclustered indexes'),
           N'A table without a clustered index.  Rows updated to be longer move and leave forwarding pointers, which every scan follows, and space freed by deletes is only reused in some cases.  Nonclustered indexes find rows by their physical location.  Most large tables are better with a clustered index - often on what they are most often looked up or ranged by.',
           NULL
    WHERE I.type = 0 AND I.SizeMB >= @HeapMinMB
    UNION ALL
    /* The primary key of a heap, made nonclustered: often by accident, as the clustered index is the usual home for it */
    SELECT 3, 'Heap with nonclustered primary key', CONCAT(N'Heap of ', FORMAT(T.HeapMB, 'N0'), N' MB with its primary key nonclustered, on ', I.KeyColumns),
           N'The table is a heap, though it has a primary key - created nonclustered.  Lookups by the key read the index and then the heap, and the heap has the heap''s problems: forwarded rows and space deletes leave behind.  A clustered primary key is often the better choice; making it so means dropping and recreating the constraint, and any foreign keys that reference it, in a maintenance window.  Keep it a heap where it is written and read in bulk.',
           NULL
    WHERE I.type = 2 AND I.is_primary_key = 1 AND T.IsHeap = 1 AND I.is_disabled = 0 AND S.IsSmall = 0
    UNION ALL
    /* SQL Server makes a non-unique clustered key unique with a hidden uniquifier */
    SELECT 3, 'Non-unique clustered index', CONCAT(N'Clustered on ', I.KeyColumns, N', not unique'),
           N'SQL Server adds a hidden 4-byte uniquifier to each row whose clustered key repeats, and every nonclustered index carries it too.  If the key is unique in practice, declaring it unique saves that and tells the optimizer.  If it isn''t, adding a column that makes it unique - or clustering on something that is - often costs less.  Rebuilding as unique fails where rows repeat.',
           NULL
    WHERE I.type = 1 AND I.is_unique = 0 AND I.is_hypothetical = 0 AND I.is_disabled = 0 AND S.IsSmall = 0
    UNION ALL
    /* The clustered key is in every nonclustered index row */
    SELECT 3, 'Wide clustered key', CONCAT(CASE WHEN K.IsVariable = 1 THEN N'Up to ' END, K.KeyBytes, N' bytes in ', I.KeyColumnCount, CASE WHEN I.KeyColumnCount = 1 THEN N' key column (' ELSE N' key columns (' END, I.KeyColumns, N'), copied into ', T.NonclusteredIndexes, CASE WHEN T.NonclusteredIndexes = 1 THEN N' nonclustered index' ELSE N' nonclustered indexes' END),
           N'Every nonclustered index row holds the clustered key, so a wide key makes each of them larger - more to read, cache and maintain.  A narrow, ever-increasing key (a surrogate such as an identity) keeps them small; the wide one can stay as a unique nonclustered index.  Often it isn''t worth changing: a longer key can be the right one - a link table clustered on both its keys, or a key that range queries read in order - and changing the clustered key rebuilds the table and every index on it.  Worth weighing where the table is big, has many nonclustered indexes and the key is much wider than it needs to be.',
           NULL
    WHERE I.type = 1 AND I.is_hypothetical = 0 AND I.is_disabled = 0 AND K.KeyBytes > @MaxClusteredKeyBytes AND T.NonclusteredIndexes > 0 AND S.IsSmall = 0
    UNION ALL
    SELECT 3, 'Wide index', CONCAT(I.KeyColumnCount, N' key columns', N', ' + CAST(NULLIF(I.IncludedColumnCount, 0) AS NVARCHAR(10)) + N' included'),
           N'A wide index is large to store and to maintain, and often one built for a single query.  Check what uses it - fewer columns, or two narrower indexes, may serve as well.',
           NULL
    WHERE I.type = 2 AND I.is_hypothetical = 0 AND I.is_disabled = 0
    AND (I.KeyColumnCount > @MaxKeyColumns OR I.KeyColumnCount + I.IncludedColumnCount > @MaxColumns)
    AND S.IsSmall = 0
    UNION ALL
    SELECT 3, 'Low fill factor', CONCAT(N'Fill factor ', I.fill_factor, N'%: ', FORMAT(I.SizeMB * (100 - I.fill_factor) / 100.0, 'N0'), N' MB left empty when rebuilt'),
           N'Pages are left partly empty when the index is rebuilt, to make room for inserts in key order.  The space is read by every scan and held in memory.  Unless page splits from inserts in the middle of the key are a problem, 100 (or 0) is usually best.',
           NULL
    WHERE I.type IN (1, 2) AND I.is_hypothetical = 0 AND I.is_disabled = 0
    AND I.fill_factor BETWEEN 1 AND @LowFillFactor - 1 AND I.SizeMB >= @FillFactorMinMB
) R (Priority, Finding, Detail, Advice, Script);

/* Tables with many nonclustered indexes - one finding for the table */
INSERT INTO #FFinding (InstanceID, DatabaseID, object_id, Priority, Finding, TableName, IndexName, Detail, SizeMB, Rows, Advice, Script, Rank)
SELECT I.InstanceID,
       I.DatabaseID,
       I.object_id,
       3,
       'Many indexes',
       MAX(I.SchemaName + N'.' + I.ObjectName),
       NULL,
       CONCAT(COUNT(*), N' nonclustered indexes, ', FORMAT(SUM(I.SizeMB), 'N0'), N' MB'),
       SUM(I.SizeMB),
       NULL,
       N'Every write to the table maintains every index on it.  Many indexes on one table often overlap - look for ones another covers or that aren''t read, in Duplicate Indexes and Unused Indexes, or ones that could be merged.',
       NULL,
       COUNT(*) * 1000000.0 + SUM(I.SizeMB)
FROM #FIx I
WHERE I.type IN (2, 6)
AND I.is_hypothetical = 0
GROUP BY I.InstanceID, I.DatabaseID, I.object_id
HAVING COUNT(*) > @MaxNonclusteredIndexes;

/* What each finding is, for the summary */
CREATE TABLE #FKind (
    Finding VARCHAR(50) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
    SortOrder INT NOT NULL,
    Description NVARCHAR(400) COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #FKind (Finding, SortOrder, Description)
VALUES ('Disabled clustered index', 1, N'A disabled clustered index: the table can''t be used until it is rebuilt.'),
       ('Unused index', 2, N'Not read since its usage has been tracked.  High where it is big or busy - maintained for nothing; medium where it is written, low where it isn''t.'),
       ('Duplicate index', 3, N'The same keys, filter and columns as another index on the table.  High where it is big or busy.'),
       ('Missing index', 4, N'An index SQL Server said queries wanted, often enough and with enough benefit - weighed against the table''s indexes, one of which may serve it with a column or two added.'),
       ('Covered index', 5, N'Another index on the table serves every seek it does.'),
       ('Same keys as clustered', 6, N'A nonclustered index keyed as the clustered index.'),
       ('Rarely used index', 7, N'Read fewer times than the days tracked, and written more often than read.'),
       ('Disabled index', 8, N'A disabled nonclustered index: a definition only.'),
       ('Hypothetical index', 9, N'Left behind by the Database Engine Tuning Advisor.'),
       ('Covered unique index', 10, N'Covered by another index, but unique - it enforces something the other doesn''t.'),
       ('Large heap', 11, N'A large table without a clustered index.'),
       ('Heap with nonclustered primary key', 12, N'A heap whose primary key is a nonclustered index.'),
       ('Many indexes', 13, N'A table with many nonclustered indexes.'),
       ('Wide clustered key', 14, N'A clustered index with a wide key, in declared bytes, copied into every nonclustered index.'),
       ('Wide index', 15, N'A nonclustered index with many key or included columns.'),
       ('Non-unique clustered index', 16, N'A clustered index that isn''t unique: repeated keys get a hidden uniquifier.'),
       ('Low fill factor', 17, N'A large index rebuilt with pages left partly empty.');

SELECT F.Priority,
       PriorityName = CASE F.Priority WHEN 1 THEN 'High' WHEN 2 THEN 'Medium' ELSE 'Low' END,
       F.Finding,
       Findings = COUNT(*),
       Instances = COUNT(DISTINCT F.InstanceID),
       Databases = COUNT(DISTINCT F.DatabaseID),
       SizeMB = SUM(F.SizeMB),
       K.Description
FROM #FFinding F
JOIN #FKind K ON K.Finding = F.Finding
WHERE (F.Finding = @Finding OR @Finding IS NULL)
AND (F.Priority = @Priority OR @Priority IS NULL)
GROUP BY F.Priority, F.Finding, K.Description, K.SortOrder
ORDER BY F.Priority, K.SortOrder;

SELECT TOP (@Top)
       F.InstanceID,
       F.DatabaseID,
       F.object_id,
       Inst.InstanceDisplayName AS Instance,
       D.name AS [Database],
       F.Priority,
       PriorityName = CASE F.Priority WHEN 1 THEN 'High' WHEN 2 THEN 'Medium' ELSE 'Low' END,
       F.Finding,
       F.TableName,
       F.IndexName,
       F.Detail,
       F.SizeMB,
       F.Rows,
       F.Reads,
       F.Writes,
       F.WritesPerDay,
       F.EstimatedBenefit,
       F.Advice,
       F.Script,
       F.SchemaName,
       F.ObjectName,
       F.EqualityColumns,
       F.InequalityColumns,
       F.IncludedColumns,
       F.AvgImpact
FROM #FFinding F
JOIN dbo.Instances Inst ON Inst.InstanceID = F.InstanceID
JOIN dbo.Databases D ON D.DatabaseID = F.DatabaseID
JOIN #FKind K ON K.Finding = F.Finding
WHERE (F.Finding = @Finding OR @Finding IS NULL)
AND (F.Priority = @Priority OR @Priority IS NULL)
ORDER BY F.Priority, K.SortOrder, F.Rank DESC, Inst.InstanceDisplayName, D.name, F.TableName, F.IndexName;
