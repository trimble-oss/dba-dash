CREATE VIEW dbo.LogShippingStatusSummary 
AS
WITH Summary AS (
	SELECT LSS.InstanceID,
		   LSS.InstanceDisplayName,
		   ISNULL(MIN(NULLIF(LSS.Status,3)),3) AS Status,
		   /* Conflicts have no DatabaseID - they are not log shipped, so they are counted in CriticalCount only */
		   SUM(CASE WHEN LSS.IsMissing=0 AND LSS.DatabaseID IS NOT NULL AND LSS.Status<>3 THEN 1 ELSE 0 END) AS LogShippedDBCount,
		   SUM(CASE WHEN LSS.Status=2 THEN 1 ELSE 0 END) AS WarningCount,
		   SUM(CASE WHEN LSS.Status=1 THEN 1 ELSE 0 END) AS CriticalCount,
		   MAX(CASE WHEN LSS.Status<>3 THEN LSS.TotalTimeBehind END) MaxTotalTimeBehind,
		   MIN(CASE WHEN LSS.Status<>3 THEN LSS.TotalTimeBehind END) MinTotalTimeBehind,
		   AVG(CASE WHEN LSS.Status<>3 THEN LSS.TotalTimeBehind END) AvgTotalTimeBehind,
		   MAX(CASE WHEN LSS.Status<>3 THEN LSS.LatencyOfLast END) MaxLatencyOfLast,
		   MIN(CASE WHEN LSS.Status<>3 THEN LSS.LatencyOfLast END) MinLatencyOfLast,
		   AVG(CASE WHEN LSS.Status<>3 THEN LSS.LatencyOfLast END) AvgLatencyOfLast,
		   MAX(CASE WHEN LSS.Status<>3 THEN LSS.TimeSinceLast END) AS MaxTimeSinceLast,
		   MIN(CASE WHEN LSS.Status<>3 THEN LSS.TimeSinceLast END) AS MinTimeSinceLast,
		   AVG(CASE WHEN LSS.Status<>3 THEN LSS.TimeSinceLast END) AS AvgTimeSinceLast,
		   MAX(LSS.SnapshotAge) AS SnapshotAge,
		   ISNULL(MIN(NULLIF(LSS.SnapshotAgeStatus,3)),3) AS SnapshotAgeStatus,
		   MIN(CASE WHEN LSS.Status<>3 THEN LSS.backup_start_date_utc END) MinDateOfLastBackupRestored,
		   MAX(CASE WHEN LSS.Status<>3 THEN LSS.backup_start_date_utc END) MaxDateOfLastBackupRestored,
		   MIN(CASE WHEN LSS.Status<>3 THEN LSS.restore_date_utc END) MinLastRestoreCompleted,
		   MAX(CASE WHEN LSS.Status<>3 THEN LSS.restore_date_utc END) MaxLastRestoreCompleted,
		   CASE WHEN T.InstanceID IS NULL THEN CAST(0 AS BIT) ELSE CAST(1 AS BIT) END AS InstanceLevelThreshold,
		   SUM(CASE WHEN LSS.ThresholdConfiguredLevel='Database' AND LSS.Status<>3 THEN 1 ELSE 0 END) AS DatabaseLevelThresholds,
		   LSS.ShowInSummary,
		   SUM(CASE WHEN LSS.IsMissing=1 AND LSS.Status<>3 THEN 1 ELSE 0 END) AS MissingCount,
		   SUM(CASE WHEN LSS.IsNewDatabase=1 THEN 1 ELSE 0 END) AS NewDatabaseCount,
		   /* Counted whatever the status (unless excluded) to highlight databases that might no longer need to be log shipped */
		   SUM(CASE WHEN LSS.IsNotOnPrimary=1 AND LSS.IsExcluded=0 THEN 1 ELSE 0 END) AS NotOnPrimaryCount,
		   /* New databases that are not OK yet.  N/A status until the new database exclude period ends */
		   SUM(CASE WHEN LSS.IsAwaitingRestore=1 THEN 1 ELSE 0 END) AS AwaitingRestoreCount,
		   SUM(CASE WHEN LSS.IsCatchingUp=1 THEN 1 ELSE 0 END) AS CatchingUpCount,
		   SUM(CASE WHEN LSS.Status=4 THEN 1 ELSE 0 END) AS OKCount
	FROM dbo.LogShippingStatus LSS
	LEFT JOIN dbo.LogRestoreThresholds T ON LSS.InstanceID = T.InstanceID AND T.DatabaseID=-1
	/*
		N/A rows are included so that an instance whose log shipped databases are all N/A (e.g. excluded or misconfigured thresholds)
		still appears in the summary with N/A status.  N/A rows are ignored by the other aggregates.
		Missing databases that are N/A (excluded) are ignored, other than new databases which are counted in NewDatabaseCount.
	*/
	WHERE (LSS.Status<> 3 OR LSS.IsNewDatabase=1 OR LSS.IsMissing=0)
	GROUP BY LSS.InstanceID,
			 LSS.InstanceDisplayName,
			 T.InstanceID,
			 LSS.ShowInSummary
)
SELECT	InstanceID,
		InstanceDisplayName,
		Status,
		CONCAT(CASE Status WHEN 1 THEN 'Critical' WHEN 2 THEN 'Warning' WHEN 3 THEN 'N/A' WHEN 4 THEN 'OK' ELSE 'N/A' END,
				CASE WHEN AwaitingRestoreCount+CatchingUpCount>0 THEN CONCAT(' (',AwaitingRestoreCount+CatchingUpCount,' Initializing)') ELSE '' END) AS StatusDescription,
		LogShippedDBCount,
		WarningCount,
		CriticalCount,
		MaxTotalTimeBehind,
		MaxTotalTimeBehindHD.HumanDuration AS MaxTotalTimeBehindDuration,
		MinTotalTimeBehind,
		MinTotalTimeBehindHD.HumanDuration AS MinTotalTimeBehindDuration,
		AvgTotalTimeBehind,
		AvgTotalTimeBehindHD.HumanDuration AS AvgTotalTimeBehindDuration,
		MaxLatencyOfLast,
		MaxLatencyOfLastHD.HumanDuration AS MaxLatencyOfLastDuration,
		MinLatencyOfLast,
		MinLatencyOfLastHD.HumanDuration AS MinLatencyOfLastDuration,
		AvgLatencyOfLast,
		AvgLatencyOfLastHD.HumanDuration AS AvgLatencyOfLastDuration,
		MaxTimeSinceLast,
		MaxTimeSinceLastHD.HumanDuration AS MaxTimeSinceLastDuration,
		MinTimeSinceLast,
		MinTimeSinceLastHD.HumanDuration AS MinTimeSinceLastDuration,
		AvgTimeSinceLast,
		AvgTimeSinceLastHD.HumanDuration AS AvgTimeSinceLastDuration,
		SnapshotAge,
		SnapshotAgeHD.HumanDuration AS SnapshotAgeDuration,
		SnapshotAgeStatus,
		MinDateOfLastBackupRestored,
		MaxDateOfLastBackupRestored,
		MinLastRestoreCompleted,
		MaxLastRestoreCompleted,
		InstanceLevelThreshold,
		DatabaseLevelThresholds,
		ShowInSummary,
		MissingCount,
		NewDatabaseCount,
		NotOnPrimaryCount,
		AwaitingRestoreCount,
		CatchingUpCount,
		OKCount
FROM Summary
OUTER APPLY dbo.SecondsToHumanDuration(MaxTimeSinceLast*60.0) AS MaxTimeSinceLastHD
OUTER APPLY dbo.SecondsToHumanDuration(MinTimeSinceLast*60.0) AS MinTimeSinceLastHD
OUTER APPLY dbo.SecondsToHumanDuration(AvgTimeSinceLast*60.0) AS AvgTimeSinceLastHD
OUTER APPLY dbo.SecondsToHumanDuration(MaxLatencyOfLast*60.0) AS MaxLatencyOfLastHD
OUTER APPLY dbo.SecondsToHumanDuration(MinLatencyOfLast*60.0) AS MinLatencyOfLastHD
OUTER APPLY dbo.SecondsToHumanDuration(AvgLatencyOfLast*60.0) AS AvgLatencyOfLastHD
OUTER APPLY dbo.SecondsToHumanDuration(MaxTotalTimeBehind*60.0) AS MaxTotalTimeBehindHD
OUTER APPLY dbo.SecondsToHumanDuration(MinTotalTimeBehind*60.0) AS MinTotalTimeBehindHD
OUTER APPLY dbo.SecondsToHumanDuration(AvgTotalTimeBehind*60.0) AS AvgTotalTimeBehindHD
OUTER APPLY dbo.SecondsToHumanDuration(SnapshotAge*60.0) AS SnapshotAgeHD