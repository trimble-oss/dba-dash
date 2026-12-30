CREATE VIEW dbo.LogShippingStatus
AS
SELECT I.InstanceID,
	D.DatabaseID,
	I.Instance,
	I.InstanceDisplayName,
	D.name,
	LR.restore_date,
	utc.restore_date_utc,
	LR.backup_start_date,
	utc.backup_start_date_utc,
	l.TimeSinceLast,
	TimeSinceLastHD.HumanDuration AS TimeSinceLastDuration,
	l.LatencyOfLast,
	LatencyOfLastHD.HumanDuration as LatencyOfLastDuration,
	l.TotalTimeBehind,
	TotalTimeBehindHD.HumanDuration AS TotalTimeBehindDuration,
	l.SnapshotAge,
	SnapshotAgeHD.HumanDuration AS SnapshotAgeDuration,
	SSD.SnapshotDate,
	SSD.Status AS SnapshotAgeStatus,
	chk.Status,
	CASE WHEN excl.DatabaseName IS NOT NULL THEN 'N/A (Excluded)'
		ELSE CONCAT(CASE WHEN init.IsAwaitingRestore=1 THEN 'New Database (Awaiting First Log Restore)'
						WHEN init.IsCatchingUp=1 THEN 'New Database (Catching Up)'
						ELSE CONCAT(CASE chk.Status WHEN 1 THEN 'Critical' WHEN 2 THEN 'Warning' WHEN 4 THEN 'OK' ELSE 'N/A' END,
									CASE WHEN nd.IsNewDatabase=1 THEN ' (New Database)' ELSE '' END)
						END,
					CASE WHEN nop.IsNotOnPrimary=1 THEN ' (Not on Primary)' ELSE '' END)
		END AS StatusDescription,
	LR.last_file,
	D.state_desc,
	CASE WHEN cfg.InstanceID=D.InstanceID AND cfg.DatabaseID=D.DatabaseID THEN 'Database' WHEN cfg.InstanceID = D.InstanceID THEN 'Instance' ELSE 'Root' END AS ThresholdConfiguredLevel,
	I.ShowInSummary,
	CAST(0 AS BIT) AS IsMissing,
	pri.PrimaryInstanceID,
	pri.PrimaryInstanceDisplayName,
	CASE WHEN excl.DatabaseName IS NULL THEN CAST(0 AS BIT) ELSE CAST(1 AS BIT) END AS IsExcluded,
	CASE WHEN excl.DatabaseName IS NULL THEN NULL ELSE CONCAT(excl.DatabaseName,CASE WHEN excl.InstanceID = -1 THEN ' (Root)' ELSE ' (Instance)' END) END AS ExcludedBy,
	nd.IsNewDatabase,
	utc.create_date_utc AS create_date,
	nop.IsNotOnPrimary,
	init.IsAwaitingRestore,
	init.IsCatchingUp
FROM dbo.Instances I
JOIN dbo.Databases D ON I.InstanceID = D.InstanceID
JOIN dbo.CollectionDatesStatus SSD ON SSD.InstanceID = I.InstanceID AND SSD.Reference='LogRestores'
/*
	PK seek per database.  As a LEFT JOIN the optimizer can choose a many-to-many merge join on InstanceID alone
	(DatabaseID as a residual), which is very slow for instances with thousands of log shipped databases.
	Restore history is matched on name and can outlive the database.  Restores from before the database was created are for a
	previous database with the same name (e.g. dropped and re-initialized), so they are ignored.
*/
OUTER APPLY(SELECT TOP(1) R.restore_date,
					R.backup_start_date,
					R.last_file,
					R.backup_time_zone
			FROM dbo.LogRestores R
			WHERE R.InstanceID = D.InstanceID
			AND R.DatabaseID = D.DatabaseID
			AND R.restore_date >= D.create_date
			) LR
/*
	Most specific threshold: database, instance, root database, root.
	PK seeks for each candidate in priority order (stopping at the first match) rather than a scan + sort of all thresholds for each database.
*/
OUTER APPLY(SELECT TOP(1) T.*
			FROM (VALUES(1,D.InstanceID,D.DatabaseID),
						(2,D.InstanceID,-1),
						(3,-1,D.DatabaseID),
						(4,-1,-1)
				) K(Priority,InstanceID,DatabaseID)
			JOIN dbo.LogRestoreThresholds T ON T.InstanceID = K.InstanceID AND T.DatabaseID = K.DatabaseID
			ORDER BY K.Priority
			) cfg
OUTER APPLY(SELECT DATEADD(mi,ISNULL(NULLIF(-LR.backup_time_zone,127)*15,I.UTCOffset),LR.backup_start_date) AS backup_start_date_utc,
				DATEADD(mi,I.UTCOffset,LR.restore_date) AS restore_date_utc,
				DATEADD(mi,I.UTCOffset,D.create_date) AS create_date_utc
				) AS utc
OUTER APPLY(SELECT DATEDIFF_BIG(s,utc.restore_date_utc,GETUTCDATE())/60.0 AS TimeSinceLast,
					DATEDIFF_BIG(s,utc.backup_start_date_utc,restore_date_utc)/60.0 AS LatencyOfLast,
					DATEDIFF_BIG(s,utc.backup_start_date_utc,GETUTCDATE())/60.0 AS TotalTimeBehind,
					DATEDIFF_BIG(s,SSD.SnapshotDate,GETUTCDATE())/60.0 AS SnapshotAge) l
OUTER APPLY dbo.SecondsToHumanDuration(l.TimeSinceLast*60.0) AS TimeSinceLastHD
OUTER APPLY dbo.SecondsToHumanDuration(l.LatencyOfLast*60.0) AS LatencyOfLastHD
OUTER APPLY dbo.SecondsToHumanDuration(l.TotalTimeBehind*60.0) AS TotalTimeBehindHD
OUTER APPLY dbo.SecondsToHumanDuration(l.SnapshotAge*60.0) AS SnapshotAgeHD
/*
	Database exclusions at instance or root level.  Only % is treated as a wildcard. [ and _ are escaped as they are valid in database names.
	Instance level takes precedence.  PK seeks for each level rather than a scan + sort of all exclusions for each database.
*/
OUTER APPLY(SELECT TOP(1) X.InstanceID,
					X.DatabaseName
			FROM (VALUES(1,D.InstanceID),(2,-1)) K(Priority,InstanceID)
			JOIN dbo.LogShippingExclusions X ON X.InstanceID = K.InstanceID
			WHERE D.name LIKE REPLACE(REPLACE(X.DatabaseName,'[','[[]'),'_','[_]')
			ORDER BY K.Priority,X.DatabaseName
			) excl
/* Created within the new database exclude period.  Excluded databases take precedence */
OUTER APPLY(SELECT CASE WHEN excl.DatabaseName IS NULL AND utc.create_date_utc > DATEADD(mi,-cfg.NewDatabaseExcludePeriodMin,GETUTCDATE()) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsNewDatabase) nd
/*
	Primary instance for the database if the instance is configured as a secondary in dbo.LogShippingPairs.
	If more than one primary has the database, the lowest PrimaryInstanceID is used - index order, so no sort per database.
*/
OUTER APPLY(SELECT TOP(1) P.PrimaryInstanceID,
					PI.InstanceDisplayName AS PrimaryInstanceDisplayName
			FROM dbo.LogShippingPairs P
			JOIN dbo.Instances PI ON P.PrimaryInstanceID = PI.InstanceID
			JOIN dbo.Databases PD ON PD.InstanceID = P.PrimaryInstanceID AND PD.name = D.name
			WHERE P.SecondaryInstanceID = I.InstanceID
			AND PI.IsActive=1
			AND PD.IsActive=1
			ORDER BY P.PrimaryInstanceID
			) pri
/*
	Not on primary: the instance is configured as a secondary (dbo.LogShippingPairs with an active primary) but none of its
	primaries has a database with this name.  e.g. The database was dropped or renamed on the primary.
	Status is evaluated using the thresholds unless NotOnPrimaryStatus is configured to override it.
*/
OUTER APPLY(SELECT CASE WHEN pri.PrimaryInstanceID IS NULL
						AND EXISTS(SELECT 1
									FROM dbo.LogShippingPairs P
									JOIN dbo.Instances PI ON P.PrimaryInstanceID = PI.InstanceID
									WHERE P.SecondaryInstanceID = I.InstanceID
									AND PI.IsActive=1
									)
					THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsNotOnPrimary
			) nop
/* Status from the thresholds alone */
OUTER APPLY(SELECT CASE WHEN l.TimeSinceLast >cfg.TimeSinceLastCriticalThreshold THEN 1
	WHEN l.TimeSinceLast IS NULL AND cfg.TimeSinceLastCriticalThreshold IS NOT NULL THEN 1
	WHEN l.LatencyOfLast IS NULL AND cfg.LatencyCriticalThreshold IS NOT NULL THEN 1
	WHEN l.LatencyOfLast > cfg.LatencyCriticalThreshold THEN 1
	WHEN l.TimeSinceLast >cfg.TimeSinceLastWarningThreshold THEN 2
	WHEN l.LatencyOfLast > cfg.LatencyWarningThreshold THEN 2
	WHEN cfg.LatencyCriticalThreshold IS NULL AND cfg.TimeSinceLastCriticalThreshold IS NULL AND cfg.LatencyWarningThreshold IS NULL AND cfg.TimeSinceLastWarningThreshold IS NULL  THEN 3
	ELSE 4 END AS Status) thr
/*
	The new database exclude period is a grace period: new databases are evaluated using the thresholds, but are N/A rather than
	warning/critical until it ends.  This gives visibility of progress when databases are (re-)initialized.
	Awaiting restore: No log restore since the database was created.  The full restore might still be running.
	Catching up: Logs have been restored, but the database is outside the thresholds.
*/
OUTER APPLY(SELECT CASE WHEN nd.IsNewDatabase=1 AND LR.restore_date IS NULL THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsAwaitingRestore,
				CASE WHEN nd.IsNewDatabase=1 AND LR.restore_date IS NOT NULL AND thr.Status IN(1,2) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsCatchingUp
			) init
OUTER APPLY(SELECT CASE WHEN nop.IsNotOnPrimary=1 AND cfg.NotOnPrimaryStatus IS NOT NULL THEN cfg.NotOnPrimaryStatus ELSE thr.Status END AS Status) base
OUTER APPLY(SELECT CASE WHEN excl.DatabaseName IS NOT NULL THEN 3
	WHEN init.IsAwaitingRestore=1 OR init.IsCatchingUp=1 THEN 3
	WHEN nd.IsNewDatabase=1 AND base.Status IN(1,2) THEN 3
	ELSE base.Status END AS Status) chk
/* RECOVERING (state 2) is reported only while it has a recent restore (within the critical threshold in minutes, if configured) */
WHERE (D.state = 1 OR D.is_in_standby=1 OR (D.state = 2 AND LR.restore_date IS NOT NULL AND (cfg.TimeSinceLastCriticalThreshold IS NULL OR utc.restore_date_utc > DATEADD(mi,-cfg.TimeSinceLastCriticalThreshold,GETUTCDATE()))))
AND D.IsActive=1
AND I.IsActive=1
AND D.recovery_model<>3
AND NOT EXISTS(SELECT 1 FROM dbo.DatabaseMirroring DM WHERE DM.DatabaseID = D.DatabaseID AND DM.InstanceID = D.InstanceID)
UNION ALL
/*
	Databases on the primary instance of a configured primary/secondary pair (dbo.LogShippingPairs) that are not in a
	restoring/standby state on the secondary.  Reported against the secondary instance.
	System databases, snapshots, databases not online on the primary and databases in SIMPLE recovery are ignored.
	Excluded databases (dbo.LogShippingExclusions) are reported with N/A status.
*/
SELECT SI.InstanceID,
	NULL AS DatabaseID,
	SI.Instance,
	SI.InstanceDisplayName,
	PD.name,
	NULL AS restore_date,
	NULL AS restore_date_utc,
	NULL AS backup_start_date,
	NULL AS backup_start_date_utc,
	NULL AS TimeSinceLast,
	NULL AS TimeSinceLastDuration,
	NULL AS LatencyOfLast,
	NULL AS LatencyOfLastDuration,
	NULL AS TotalTimeBehind,
	NULL AS TotalTimeBehindDuration,
	l.SnapshotAge,
	SnapshotAgeHD.HumanDuration AS SnapshotAgeDuration,
	SSD.SnapshotDate,
	SSD.Status AS SnapshotAgeStatus,
	chk.Status,
	CASE WHEN excl.DatabaseName IS NOT NULL THEN 'Missing (Excluded)' WHEN SD.name IS NOT NULL THEN 'Conflict' WHEN nd.IsNewDatabase=1 THEN 'Missing (New Database)' ELSE 'Missing' END AS StatusDescription,
	NULL AS last_file,
	SD.state_desc,
	CASE WHEN cfg.InstanceID = SI.InstanceID THEN 'Instance' ELSE 'Root' END AS ThresholdConfiguredLevel,
	SI.ShowInSummary,
	CAST(CASE WHEN SD.name IS NULL THEN 1 ELSE 0 END AS BIT) AS IsMissing,
	P.PrimaryInstanceID,
	PI.InstanceDisplayName AS PrimaryInstanceDisplayName,
	CASE WHEN excl.DatabaseName IS NULL THEN CAST(0 AS BIT) ELSE CAST(1 AS BIT) END AS IsExcluded,
	CASE WHEN excl.DatabaseName IS NULL THEN NULL ELSE CONCAT(excl.DatabaseName,CASE WHEN excl.InstanceID = -1 THEN ' (Root)' ELSE ' (Instance)' END) END AS ExcludedBy,
	nd.IsNewDatabase,
	utc.create_date_utc AS create_date,
	CAST(0 AS BIT) AS IsNotOnPrimary,
	CAST(0 AS BIT) AS IsAwaitingRestore,
	CAST(0 AS BIT) AS IsCatchingUp
FROM dbo.LogShippingPairs P
JOIN dbo.Instances PI ON P.PrimaryInstanceID = PI.InstanceID
JOIN dbo.Instances SI ON P.SecondaryInstanceID = SI.InstanceID
JOIN dbo.Databases PD ON PD.InstanceID = P.PrimaryInstanceID
LEFT JOIN dbo.CollectionDatesStatus SSD ON SSD.InstanceID = SI.InstanceID AND SSD.Reference='LogRestores'
/* Database with the same name on the secondary (name is unique per instance) */
LEFT JOIN dbo.Databases SD ON SD.InstanceID = SI.InstanceID AND SD.name = PD.name AND SD.IsActive=1
OUTER APPLY(SELECT TOP(1) T.*
			FROM dbo.LogRestoreThresholds T
			WHERE (T.InstanceID = SI.InstanceID OR T.InstanceID = -1)
			AND T.DatabaseID = -1
			ORDER BY T.InstanceID DESC
			) cfg
OUTER APPLY(SELECT TOP(1) DATEADD(mi,SI.UTCOffset,R.restore_date) AS restore_date_utc
				FROM dbo.LogRestores R
				WHERE R.InstanceID = SD.InstanceID
				AND R.DatabaseID = SD.DatabaseID
				AND R.restore_date >= SD.create_date /* Ignore restores of a previous database with the same name - see above */
				) SLR
/* Same most specific threshold lookup as the first SELECT (database, instance, root database, root) for the secondary's copy */
OUTER APPLY(SELECT TOP(1) T.TimeSinceLastCriticalThreshold
			FROM (VALUES(1,SI.InstanceID,SD.DatabaseID),
						(2,SI.InstanceID,-1),
						(3,-1,SD.DatabaseID),
						(4,-1,-1)
				) K(Priority,InstanceID,DatabaseID)
			JOIN dbo.LogRestoreThresholds T ON T.InstanceID = K.InstanceID AND T.DatabaseID = K.DatabaseID
			ORDER BY K.Priority
			) scfg
OUTER APPLY(SELECT DATEADD(mi,PI.UTCOffset,PD.create_date) AS create_date_utc) AS utc
OUTER APPLY(SELECT DATEDIFF_BIG(s,SSD.SnapshotDate,GETUTCDATE())/60.0 AS SnapshotAge) l
OUTER APPLY dbo.SecondsToHumanDuration(l.SnapshotAge*60.0) AS SnapshotAgeHD
/* Database exclusions at instance or root level - see above */
OUTER APPLY(SELECT TOP(1) X.InstanceID,
					X.DatabaseName
			FROM (VALUES(1,SI.InstanceID),(2,-1)) K(Priority,InstanceID)
			JOIN dbo.LogShippingExclusions X ON X.InstanceID = K.InstanceID
			WHERE PD.name LIKE REPLACE(REPLACE(X.DatabaseName,'[','[[]'),'_','[_]')
			ORDER BY K.Priority,X.DatabaseName
			) excl
/* Created within the new database exclude period.  Excluded databases take precedence */
OUTER APPLY(SELECT CASE WHEN excl.DatabaseName IS NULL AND utc.create_date_utc > DATEADD(mi,-cfg.NewDatabaseExcludePeriodMin,GETUTCDATE()) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsNewDatabase) nd
OUTER APPLY(SELECT CASE WHEN excl.DatabaseName IS NOT NULL THEN 3
					WHEN SD.name IS NOT NULL THEN 1
					WHEN nd.IsNewDatabase=1 THEN 3
					ELSE 1 END AS Status) chk
WHERE PI.IsActive=1
AND SI.IsActive=1
AND PD.IsActive=1
AND PD.database_id > 4
AND PD.source_database_id IS NULL
AND PD.state = 0
AND ISNULL(PD.is_in_standby,0) = 0
AND PD.recovery_model<>3
/* Missing from the secondary, or not restoring/in standby there (e.g. ONLINE).  RECOVERING only counts while it has a recent restore - see above */
AND NOT (ISNULL(SD.state,0) = 1 OR ISNULL(SD.is_in_standby,0) = 1 OR (SD.state = 2 AND SLR.restore_date_utc IS NOT NULL AND (scfg.TimeSinceLastCriticalThreshold IS NULL OR SLR.restore_date_utc > DATEADD(mi,-scfg.TimeSinceLastCriticalThreshold,GETUTCDATE()))))