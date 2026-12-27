CREATE PROC dbo.InstanceRestarts_Get(
	@InstanceIDs IDs READONLY,
	@Days INT = 30 /* 0 for all */
)
AS
/*
	Restarts of SQL Server, latest first.  Dates are UTC.  See dbo.RestartReason for the cause.
	UptimeSeconds is how long SQL Server ran after the restart: until it was last seen before the next one, or to the latest collection if it's still running.
*/
SET NOCOUNT ON

SELECT	R.InstanceID,
		I.InstanceDisplayName,
		RR.Cause,
		RR.CauseStatus,
		RR.Reason,
		R.ChangedAfter,
		R.StartTimeUtc,
		R.ChangedBefore,
		CASE WHEN R.StartTimeUtc >= R.ChangedAfter THEN DATEDIFF(s,R.ChangedAfter,R.StartTimeUtc) END AS MaxDowntimeSeconds,
		U.UptimeSeconds,
		HD.HumanDuration AS Uptime,
		CAST(CASE WHEN R.NextChange IS NULL THEN 1 ELSE 0 END AS BIT) AS IsCurrent,
		R.PreviousStartTimeUtc
FROM (	SELECT	IR.InstanceID,
				IR.ChangedAfter,
				IR.ChangedBefore,
				IR.PreviousStartTimeUtc,
				IR.StartTimeUtc,
				LEAD(IR.ChangedAfter) OVER(PARTITION BY IR.InstanceID ORDER BY IR.ChangedBefore) AS NextChange /* The last time it was seen running */
		FROM dbo.InstanceRestarts IR
		JOIN @InstanceIDs T ON T.ID = IR.InstanceID
		) R
JOIN dbo.Instances I ON I.InstanceID = R.InstanceID
LEFT JOIN dbo.CollectionDates CD ON CD.InstanceID = R.InstanceID AND CD.Reference = 'OSInfo'
CROSS APPLY(SELECT DATEDIFF_BIG(s,R.StartTimeUtc,ISNULL(R.NextChange,CD.SnapshotDate)) AS UptimeSeconds) U
CROSS APPLY dbo.SecondsToHumanDuration(U.UptimeSeconds) HD
CROSS APPLY dbo.RestartReason(R.InstanceID,R.PreviousStartTimeUtc,R.StartTimeUtc,R.ChangedAfter,R.ChangedBefore) RR
WHERE (R.ChangedBefore >= DATEADD(d,-@Days,SYSUTCDATETIME()) OR ISNULL(@Days,0) <= 0)
ORDER BY R.ChangedBefore DESC,I.InstanceDisplayName
