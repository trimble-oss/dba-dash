/*
    Whether a statement ran under one plan shape in a window, as dbo.QueryStats_Get reads the window: a row for each
    part of the window it ran in, none where it didn't.  For a count of captured plans - the ones that wanted a missing
    index, say - that agrees with the list its link opens, rather than counting plans that haven't run since.

    The window is the three ranges of dbo.RollupRanges, which the caller works out once: [@FromDate, @HourFrom) and
    [@HourTo, @ToExclusive) from the raw rows, [@HourFrom, @HourTo) from the hourly rollup.  Only seeks, for one plan
    rather than the window's rows:

      - The whole hours: IX_QueryStats_60MIN_StatementID, on the statement and the hours.  The plan hash and instance
        come with it, as the clustered key, so there is no lookup.
      - The part hours: the rollup's row for the hour, a seek on the whole of its key, says whether the plan ran in that
        hour and when it last did (LastSnapshotDate, the last raw snapshot in the hour).  Where that is inside the part
        hour, the raw row at that snapshot - another seek on the whole key - is the proof, and also that the raw rows
        haven't aged out, which would leave them out of dbo.QueryStats_Get too.  Only where it ran after the part hour
        ended - a window that ends in the past, part way through an hour - is the part hour's raw rows read, still for
        one instance and less than an hour.

    A part hour is at most two rollup hours: the first range of a window with no whole hour inside it can cross an hour
    boundary.  Each part hour row below is empty where its range is.
*/
CREATE FUNCTION dbo.QueryStatsPlanRan (
    @InstanceID INT,
    @StatementID BIGINT,
    @query_plan_hash BINARY(8),
    @FromDate DATETIME2(3),
    @HourFrom DATETIME2(3),
    @HourTo DATETIME2(3),
    @ToExclusive DATETIME2(3)
)
RETURNS TABLE
AS
RETURN
SELECT Ran = 1
FROM dbo.QueryStats_60MIN H WITH (FORCESEEK (IX_QueryStats_60MIN_StatementID (StatementID, SnapshotDate)))
WHERE H.StatementID = @StatementID
AND H.SnapshotDate >= @HourFrom
AND H.SnapshotDate < @HourTo
AND H.query_plan_hash = @query_plan_hash
AND H.InstanceID = @InstanceID
UNION ALL
SELECT Ran = 1
FROM dbo.DateGroupingMins(@FromDate, 60) F
CROSS APPLY (SELECT HourStart = CONVERT(DATETIME2(3), F.DateGroup),
                    NextHour = CONVERT(DATETIME2(3), DATEADD(HOUR, 1, F.DateGroup))) FH
/* The hour @FromDate is in, the next where the first range reaches into it, and the hour after the whole hours */
CROSS APPLY (VALUES (FH.HourStart, @FromDate, CASE WHEN FH.NextHour < @HourFrom THEN FH.NextHour ELSE @HourFrom END),
                    (FH.NextHour, FH.NextHour, @HourFrom),
                    (@HourTo, @HourTo, @ToExclusive)) P (HourStart, RangeFrom, RangeTo)
JOIN dbo.QueryStats_60MIN H WITH (FORCESEEK) ON H.InstanceID = @InstanceID
                                             AND H.SnapshotDate = P.HourStart
                                             AND H.StatementID = @StatementID
                                             AND H.query_plan_hash = @query_plan_hash
WHERE P.RangeFrom < P.RangeTo
AND H.LastSnapshotDate >= P.RangeFrom
AND (   (H.LastSnapshotDate < P.RangeTo
         AND EXISTS (SELECT 1
                     FROM dbo.QueryStats Q WITH (FORCESEEK)
                     WHERE Q.InstanceID = @InstanceID
                     AND Q.SnapshotDate = H.LastSnapshotDate
                     AND Q.StatementID = @StatementID
                     AND Q.query_plan_hash = @query_plan_hash))
     OR (H.LastSnapshotDate >= P.RangeTo
         AND EXISTS (SELECT 1
                     FROM dbo.QueryStats Q WITH (FORCESEEK)
                     WHERE Q.InstanceID = @InstanceID
                     AND Q.SnapshotDate >= P.RangeFrom
                     AND Q.SnapshotDate < P.RangeTo
                     AND Q.StatementID = @StatementID
                     AND Q.query_plan_hash = @query_plan_hash)));
