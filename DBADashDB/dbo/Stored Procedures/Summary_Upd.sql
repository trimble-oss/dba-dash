CREATE PROC dbo.Summary_Upd
AS
/* 
	Updates dbo.Summary table used by Summary_Get
*/
SET NOCOUNT ON
SET XACT_ABORT ON

DECLARE @ErrorsFrom DATETIME
DECLARE @MemoryDumpWarningThresholdHrs INT 
DECLARE @MemoryDumpCriticalThresholdHrs INT
DECLARE @MemoryDumpAckDate DATETIME

SELECT @ErrorsFrom=CONVERT(DATETIME,SettingValue)
FROM dbo.Settings 
WHERE SettingName = 'ErrorAckDate';

DECLARE @ErrorAckDate DATETIME2(2) = @ErrorsFrom

EXEC dbo.MemoryDumpThresholds_Get @MemoryDumpWarningThresholdHrs=@MemoryDumpWarningThresholdHrs OUT,
									@MemoryDumpCriticalThresholdHrs =@MemoryDumpCriticalThresholdHrs OUT,
									@MemoryDumpAckDate=@MemoryDumpAckDate OUT

SET @ErrorsFrom = CASE WHEN @ErrorsFrom > DATEADD(d,-1,GETUTCDATE()) THEN @ErrorsFrom ELSE DATEADD(d,-1,GETUTCDATE())  END;

/*
	Security health check - instances are evaluated as their data is imported (DBImporter).  This catches those that need it without an import
	(collections stopped, so the checks it reads are Unknown after 24hrs).  A small batch, longest ago first, as the refresh can be run by opening the
	Summary tab.  An error mustn't stop the rest of the summary refreshing, so it's shown in the security status instead.
*/
DECLARE @SecurityCheckError NVARCHAR(500)
BEGIN TRY
	EXEC SecurityCheck.Results_Upd @MaxInstances = 10
END TRY
BEGIN CATCH
	IF XACT_STATE() <> 0
		ROLLBACK;
	SET @SecurityCheckError = LEFT(N'Error evaluating the security checks: ' + ERROR_MESSAGE(), 500)
END CATCH

/*
	Counts by status for the summary cell & tooltip.  N/A is excluded, new or no thresholds.  Furthest behind is of the databases that are checked.
	NoRestoreCount is those checked without a log restore recorded: restoring with no restore history, or missing on the secondary.
	A conflict (online on the secondary) or a restore without backup details has no time behind either, but isn't counted as no restore.
	The missing/conflict rows are per primary, so they are collapsed to one row per secondary database first (worst status, ignoring N/A unless that's all there is)
*/
SELECT	InstanceID,
		MIN(NULLIF(Status,3)) AS LogShippingStatus,
		COUNT(CASE WHEN Status=1 THEN 1 END) AS LogShippingCriticalCount,
		COUNT(CASE WHEN Status=2 THEN 1 END) AS LogShippingWarningCount,
		COUNT(CASE WHEN Status=4 THEN 1 END) AS LogShippingOKCount,
		COUNT(CASE WHEN Status=3 THEN 1 END) AS LogShippingNACount,
		MAX(CASE WHEN Status<>3 THEN TotalTimeBehind END) AS LogShippingMaxTotalTimeBehind,
		COUNT(CASE WHEN Status<>3 AND NoRestore=1 THEN 1 END) AS LogShippingNoRestoreCount,
		COUNT(CASE WHEN Status=3 AND Initializing=1 THEN 1 END) AS LogShippingInitializingCount
INTO #LogShippingStatus
FROM (
	SELECT	L.InstanceID,
			L.name,
			ISNULL(MIN(NULLIF(L.Status,3)),3) AS Status,
			MAX(L.TotalTimeBehind) AS TotalTimeBehind,
			MAX(CASE WHEN L.IsMissing=1 OR (L.DatabaseID IS NOT NULL AND L.restore_date IS NULL) THEN 1 ELSE 0 END) AS NoRestore,
			MAX(CASE WHEN L.IsAwaitingRestore=1 OR L.IsCatchingUp=1 THEN 1 ELSE 0 END) AS Initializing /* New databases that are not OK yet */
	FROM dbo.LogShippingStatus L
	GROUP BY L.InstanceID,L.name
	) AS DB
GROUP BY InstanceID

SELECT InstanceID,
		MIN(NULLIF(FullBackupStatus,3)) AS FullBackupStatus,
		MIN(NULLIF(LogBackupStatus,3)) AS LogBackupStatus,
		MIN(NULLIF(DiffBackupStatus,3)) AS DiffBackupStatus
INTO #BackupStatus
FROM dbo.BackupStatus BS
GROUP BY InstanceID

SELECT	InstanceID, 
		MIN(Status) AS DriveStatus
INTO #DriveStatus 
FROM dbo.DriveStatus D
WHERE Status<>3
GROUP BY InstanceID

SELECT InstanceID,
	MIN(CASE WHEN data_space_id <> 0 THEN NULLIF(FreeSpaceStatus,3) ELSE NULL END) AS FileFreeSpaceStatus,
	MIN(CASE WHEN data_space_id = 0 THEN NULLIF(FreeSpaceStatus,3) ELSE NULL END) AS LogFreeSpaceStatus,
	MIN(NULLIF(PctMaxSizeStatus,3)) AS PctMaxSizeStatus
INTO #FileGroupStatus
FROM dbo.FilegroupStatus F
GROUP BY InstanceID

SELECT InstanceID,
	MIN(JobStatus) AS JobStatus
INTO #JobStatus
FROM dbo.AgentJobStatus J
WHERE JobStatus<>3
AND enabled=1
GROUP BY InstanceID

/* Elastic jobs - the job status of an Azure DB that is the job database of an elastic job agent */
SELECT InstanceID,
	MIN(JobStatus) AS JobStatus
INTO #ElasticJobStatus
FROM dbo.ElasticJobStatus J
WHERE JobStatus<>3
AND enabled=1
GROUP BY InstanceID

SELECT D.InstanceID, 
	MIN(hadr.synchronization_health) AS synchronization_health
INTO #AGStatus
FROM dbo.DatabasesHADR hadr
JOIN dbo.Databases D ON D.DatabaseID = hadr.DatabaseID
GROUP BY D.InstanceID

SELECT I.InstanceID,
	MAX(DATEADD(mi,I.UTCOffset,c.UpdateDate)) AS DetectedCorruptionDateUtc,
	MIN(CASE WHEN c.CountOfRows>=1000 AND c.SourceTable=1 THEN 1 
			WHEN c.AckDate >=DATEADD(mi,I.UTCOffset,c.UpdateDate) THEN 5 ELSE 1 END) AS CorruptionStatus
INTO #CorruptionStatus
FROM dbo.Instances I
JOIN dbo.Databases D ON D.InstanceID = I.InstanceID
JOIN dbo.Corruption c ON D.DatabaseID = c.DatabaseID
WHERE I.IsActive=1
AND D.IsActive=1
GROUP BY I.InstanceID;

WITH err AS (
	SELECT InstanceID,
		ErrorSource,
		COUNT(*) cnt,
		MAX(ErrorDate) AS LastError
	FROM dbo.CollectionErrorLog E
	WHERE ErrorDate>=@ErrorsFrom
	AND ErrorContext NOT LIKE '%[[]Retry%]'
	AND NOT (ErrorSource='TableSize' AND ErrorMessage LIKE 'Warning%')
	GROUP BY InstanceID,ErrorSource
)
SELECT err.InstanceID, 
	SUM(err.cnt) CollectionErrorCount,
	MIN(x.SucceedAfterErrorCount) AS SucceedAfterErrorCount
INTO #CollectionErrorStatus
FROM err
CROSS APPLY(SELECT COUNT(*) SucceedAfterErrorCount
			FROM dbo.CollectionDates CD 
			WHERE CD.InstanceID = err.InstanceID 
			AND CD.Reference = err.ErrorSource
			AND CD.SnapshotDate>err.LastError
			) x
GROUP BY err.InstanceID

/*
	Collection health from the runs the service records - see dbo.CollectionHealthStatus.  Used instead of the errors above
	for instances whose service records runs, which is all of them from the version that added it.
	- Failures in a row count while there has been a failure since the errors were acknowledged.
	- The failure rate is over the same window as the errors - the last 24hrs, or since they were acknowledged - from the
	  hourly rollup, so from the start of the next hour.  Only read for collections that failed or partly failed in the window:
	  the rest are OK on the rate without reading anything.
	- Paused instances and collections whose schedule is disabled don't count.
*/
DECLARE @RateFrom DATETIME2(2)
SELECT @RateFrom = RateFrom
FROM dbo.CollectionHealthRateFrom()

SELECT	S.InstanceID,
		S.ReferenceID,
		R.Reference,
		CASE WHEN S.LastFailureDate >= @ErrorAckDate OR @ErrorAckDate IS NULL THEN S.ConsecutiveFailures ELSE 0 END AS ConsecutiveFailures,
		S.LastStatus,
		S.LastRunDate,
		S.LastSuccessDate,
		CASE	WHEN I.CollectionsPausedUntil > GETUTCDATE() THEN CAST(1 AS BIT)
				WHEN EXISTS(SELECT 1
							FROM dbo.ScheduleInfo SI
							WHERE SI.InstanceID = S.InstanceID
							AND SI.Reference = R.Reference
							AND SI.IsEnabled = 0
							) THEN CAST(1 AS BIT)
				ELSE CAST(0 AS BIT) END AS IsIgnored,
		CASE WHEN S.LastFailureDate >= @RateFrom OR S.LastPartialDate >= @RateFrom THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasRecentProblems
INTO #RunStatus
FROM dbo.CollectionRunStatus S
JOIN dbo.CollectionRunReferences R ON R.ReferenceID = S.ReferenceID
JOIN dbo.Instances I ON I.InstanceID = S.InstanceID
WHERE I.IsActive = 1

SELECT	RS.InstanceID,
		RS.ReferenceID,
		SUM(H.SucceededCount + H.WarningCount + H.RetriedCount + H.PartialCount + H.FailedCount + H.ImportFailedCount) AS KnownCount,
		SUM(H.FailedCount + H.ImportFailedCount) AS FailedCount,
		SUM(H.PartialCount) AS PartialCount
INTO #RunRates
FROM #RunStatus RS
JOIN dbo.CollectionRuns_60MIN H ON H.InstanceID = RS.InstanceID AND H.ReferenceID = RS.ReferenceID
WHERE RS.HasRecentProblems = 1
AND H.SnapshotDate >= @RateFrom
GROUP BY RS.InstanceID, RS.ReferenceID

SELECT	RS.InstanceID,
		/* N/A when every collection is - a paused instance, say */
		ISNULL(MIN(NULLIF(CASE WHEN RS.IsIgnored = 1 THEN 3 ELSE HS.Status END,3)),3) AS CollectionHealthStatus,
		/* Collections at warning or critical - the number shown in the summary, so it goes with the status */
		COUNT(CASE WHEN RS.IsIgnored = 0 AND HS.Status IN(1,2) THEN 1 END) AS ProblemCollectionCount
INTO #CollectionHealth
FROM #RunStatus RS
LEFT JOIN #RunRates RR ON RR.InstanceID = RS.InstanceID AND RR.ReferenceID = RS.ReferenceID
CROSS APPLY dbo.CollectionHealthStatus(RS.InstanceID,RS.Reference,RS.ConsecutiveFailures,RS.LastStatus,RS.LastRunDate,RS.LastSuccessDate,
										ISNULL(RR.KnownCount,0),ISNULL(RR.FailedCount,0),ISNULL(RR.PartialCount,0)) HS
GROUP BY RS.InstanceID

SELECT InstanceID,
	MIN(Status) AS CollectionDatesStatus,
	MAX(SnapshotAge) AS SnapshotAgeMax,
	MIN(SnapshotAge) AS SnapshotAgeMin,
	MIN(SnapshotDate) AS OldestSnapshot
INTO #CollectionStatus
FROM dbo.CollectionDatesStatus C
WHERE Status NOT IN (3,8) /* Exclude NA and Disabled from the rollup */
GROUP BY InstanceID

SELECT InstanceID,
	MIN(CASE WHEN Status = 3 THEN NULL ELSE Status END) AS LastGoodCheckDBStatus,
	SUM(CASE WHEN Status=1 THEN 1 ELSE 0 END) AS LastGoodCheckDBCriticalCount,
	SUM(CASE WHEN Status=2 THEN 1 ELSE 0 END) AS LastGoodCheckDBWarningCount,
	SUM(CASE WHEN Status=4 THEN 1 ELSE 0 END) AS LastGoodCheckDBHealthyCount,
	SUM(CASE WHEN Status=3 OR Status IS NULL THEN 1 ELSE 0 END) AS LastGoodCheckDBNACount,
	MIN(CASE WHEN Status=3 THEN NULL ELSE LastGoodCheckDbTime END) AS OldestLastGoodCheckDBTime,
	DATEDIFF(d,NULLIF(MIN(CASE WHEN Status <> 3 THEN LastGoodCheckDbTime ELSE NULL END),'1900-01-01'),GETUTCDATE()) AS DaysSinceLastGoodCheckDB
INTO #DBCCStatus
FROM dbo.LastGoodCheckDB LG
GROUP BY InstanceID

SELECT InstanceID,
	MAX(last_occurrence_utc) AS LastAlert,
	SUM(occurrence_count) AS TotalAlerts,
	MAX(CASE WHEN IsCriticalAlert=1 THEN last_occurrence_utc ELSE NULL END) AS LastCritical,
	COUNT(*) ConfiguredAlertCount,
	ISNULL(MIN(NULLIF(AlertStatus,3)),3) AS AlertStatus
INTO #AlertStatus
FROM dbo.SysAlerts A
GROUP BY InstanceID

SELECT cc.InstanceID, 
	MIN(cc.Status) AS Status
INTO #CustomChecksStatus
FROM dbo.CustomChecks cc
WHERE Status <> 3
GROUP BY cc.InstanceID

SELECT	DM.InstanceID,
	MIN(CASE WHEN DM.mirroring_state IN(4,6) AND DM.mirroring_witness_state IN(0,1) THEN 4 WHEN DM.mirroring_state IN(2,4,6) THEN 2 ELSE 1 END) AS MirroringStatus
INTO #MirroringStatus
FROM dbo.DatabaseMirroring DM 
GROUP BY DM.InstanceID

SELECT D.InstanceID,
	MIN(CASE WHEN QS.actual_state=3 THEN 1 
			WHEN QS.readonly_reason NOT IN(0,1,8) THEN 2
			WHEN QS.actual_state=2 THEN 4
			ELSE NULL END) AS QueryStoreStatus
INTO #QueryStoreStatus
FROM dbo.DatabaseQueryStoreOptions QS
JOIN dbo.Databases D ON QS.DatabaseID = D.DatabaseID
GROUP BY D.InstanceID

/* Get max % used for each instance */
SELECT	InstanceID,
		/* Show OK if all the identity columns for the instance are excluded - consistent with no rows collected (below) */
		ISNULL(MIN(NULLIF(IdentityStatus,3)),CASE WHEN MIN(CAST(IsExcluded AS INT)) = 1 THEN 4 END) AS IdentityStatus,
		MAX(CASE WHEN IsExcluded = 0 THEN pct_used END) AS MaxIdentityPctUsed,
		MIN(CASE WHEN IsExcluded = 0 THEN estimated_days END) AS MinIdentityEstimatedDays
INTO #IdentityStatus
FROM dbo.IdentityColumnsInfo I
GROUP BY InstanceID
UNION ALL
/* Show status 4 (OK) if we have collected data for a instance but we don't have rows in IdentityColumns table.  (No identity columns have hit the collection threshold) */
SELECT InstanceID,
		4 AS IdentityStatus,
		NULL AS MaxIdentityPctUsed,
		NULL AS MinIdentityEstimatedDays
FROM dbo.CollectionDatesStatus CD
WHERE Reference='IdentityColumns'
AND Status=4
AND NOT EXISTS(SELECT 1 
				FROM dbo.IdentityColumns IC
				WHERE IC.InstanceID=CD.InstanceID
				)

SELECT	InstanceID, 
		1 AS DatabaseStateStatus 
INTO #DatabaseStateStatus
FROM dbo.Databases D
WHERE IsActive = 1
AND state IN(3,4,5) /* Recovery Pending, Suspect, Emergency */
GROUP BY InstanceID

/* Service Broker collection is off by default.  Instances without it are N/A.  Issues counts the queues & databases with issues, then the instance's own. */
SELECT II.InstanceID,
		II.ServiceBrokerStatus,
		LEFT(II.Issues,500) AS ServiceBrokerStatusDescription
INTO #ServiceBrokerStatus
FROM dbo.ServiceBrokerInstanceInfo II

SELECT	EPS.InstanceID,
		MIN(NULLIF(EPS.ElasticPoolStorageStatus,3)) ElasticPoolStorageStatus
INTO #ElasticPoolStatus
FROM dbo.AzureDBElasticPoolStorageStatus EPS
GROUP BY EPS.InstanceID

SELECT I.InstanceID,
	I.Instance,
	I.InstanceGroupName,
	ISNULL(LS.LogShippingStatus,3) AS LogShippingStatus,
	ISNULL(B.FullBackupStatus,3) AS FullBackupStatus,
	ISNULL(B.LogBackupStatus,3) AS LogBackupStatus,
	ISNULL(B.DiffBackupStatus,3) AS DiffBackupStatus,
	ISNULL(D.DriveStatus,3) AS DriveStatus,
	ISNULL(F.FileFreeSpaceStatus,3) AS FileFreeSpaceStatus,
	ISNULL(F.LogFreeSpaceStatus,3) AS LogFreeSpaceStatus,
	ISNULL(J.JobStatus,3) AS JobStatus,
	CASE ag.synchronization_health WHEN 0 THEN 1 WHEN 1 THEN 2 WHEN 2 THEN 4 ELSE 3 END AS AGStatus,
	dc.DetectedCorruptionDateUtc,
	ISNULL(CorruptionStatus,4) AS CorruptionStatus,
	CASE WHEN CH.InstanceID IS NOT NULL THEN CH.CollectionHealthStatus WHEN errSummary.SucceedAfterErrorCount=0 THEN 1 WHEN errSummary.CollectionErrorCount>0 THEN 2 ELSE 4 END AS CollectionErrorStatus,
	CASE WHEN CH.InstanceID IS NOT NULL THEN CH.ProblemCollectionCount ELSE ISNULL(errSummary.CollectionErrorCount,0) END AS CollectionErrorCount, /* Collections at warning or critical where the status is collection health, otherwise errors */
	SSD.SnapshotAgeMin,
	SSD.SnapshotAgeMax,
	ISNULL(SSD.CollectionDatesStatus,3) AS SnapshotAgeStatus,
	DATEADD(mi,I.UTCOffset,I.sqlserver_start_time) AS sqlserver_start_time_utc,
	I.UTCOffset,
	DATEDIFF(mi,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time),OSInfoCD.SnapshotDate) AS sqlserver_uptime,
	CASE WHEN UTT.UptimeWarningThreshold IS NULL AND UTT.UptimeCriticalThreshold IS NULL THEN 3
		WHEN I.UptimeAckDate > DATEADD(mi,I.UTCOffset,I.sqlserver_start_time) AND I.UptimeAckDate > ISNULL(LastOffline.LastFail,'19000101') THEN 4
		WHEN DATEDIFF(mi,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time),OSInfoCD.SnapshotDate)<UTT.UptimeCriticalThreshold THEN 1
		WHEN DATEDIFF(mi,LastOffline.LastFail,GETUTCDATE()) < UTT.UptimeCriticalThreshold THEN 1
		WHEN DATEDIFF(mi,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time),OSInfoCD.SnapshotDate)<UTT.UptimeWarningThreshold THEN 2
		WHEN DATEDIFF(mi,LastOffline.LastFail,GETUTCDATE()) <UTT.UptimeWarningThreshold THEN 2		
		ELSE 4 END AS UptimeStatus,
	UTT.UptimeWarningThreshold,
	UTT.UptimeCriticalThreshold,
	UTT.UptimeConfiguredLevel,
	DATEDIFF(mi,OSInfoCD.SnapshotDate,GETUTCDATE()) AS AdditionalUptime,
	I.ms_ticks/60000 AS host_uptime,
	DATEADD(s,-I.ms_ticks/1000,OSInfoCD.SnapshotDate) AS host_start_time_utc,
	I.MemoryDumpCount,
	I.LastMemoryDump,
	I.LastMemoryDumpUTC,
	CASE WHEN I.MemoryDumpCount=0 THEN 4 
		WHEN I.MemoryDumpCount IS NULL THEN 3 
		WHEN I.LastMemoryDump < @MemoryDumpAckDate THEN 4
		WHEN DATEDIFF(hh,I.LastMemoryDump,GETUTCDATE()) < @MemoryDumpCriticalThresholdHrs THEN 1 
		WHEN DATEDIFF(hh,I.LastMemoryDump,GETUTCDATE()) < @MemoryDumpWarningThresholdHrs THEN 2
		ELSE 4 END AS MemoryDumpStatus,
    ISNULL(dbc.LastGoodCheckDBStatus,3) LastGoodCheckDBStatus,
    dbc.LastGoodCheckDBCriticalCount,
    dbc.LastGoodCheckDBWarningCount,
    dbc.LastGoodCheckDBHealthyCount,
    dbc.LastGoodCheckDBNACount,
	dbc.OldestLastGoodCheckDBTime,
	dbc.DaysSinceLastGoodCheckDB,
	a.LastAlert,
	a.LastCritical,
	a.TotalAlerts,
	a.AlertStatus,
	AlertCD.SnapshotDate AS AlertSnapshotDate,
	CASE WHEN I.EngineEdition = 4 THEN NULL ELSE I.IsAgentRunning END AS IsAgentRunning,
	CASE WHEN AJT.AgentIsRunningCheck=0 THEN 3 WHEN I.EngineEdition = 4 THEN 3 WHEN I.IsAgentRunning = 1 THEN 4 ELSE 1 END AS IsAgentRunningStatus,
	ISNULL(cus.Status,3) AS CustomCheckStatus,
	ISNULL(dbm.MirroringStatus,3) AS MirroringStatus,
	3 AS ElasticPoolStorageStatus,
	ISNULL(F.PctMaxSizeStatus,3) AS PctMaxSizeStatus,
	ISNULL(QS.QueryStoreStatus,3) AS QueryStoreStatus,
	CASE I.DBMailStatus WHEN 'STARTED' THEN 4 WHEN 'STOPPED' THEN 1 ELSE 3 END AS DBMailStatus,
	I.DBMailStatus as DBMailStatusDescription,
	ISNULL(Ident.IdentityStatus,3) AS IdentityStatus,
	Ident.MaxIdentityPctUsed,
	I.ShowInSummary,
	~I.ShowInSummary IsHidden,
	ISNULL(DBState.DatabaseStateStatus,4) AS DatabaseStateStatus,
	GETUTCDATE() AS RefreshDate,
	CAST(0 AS BIT) AS IsAzure,
	Ident.MinIdentityEstimatedDays,
	CASE WHEN LastOffline.Iscurrent=1 THEN LastOffline.FirstFail ELSE NULL END AS OfflineSince,
	LastOffline.LastFail,
	OSInfoCD.SnapshotDate AS OSInfoSnapshotDate,
	ISNULL(SB.ServiceBrokerStatus,3) AS ServiceBrokerStatus,
	SB.ServiceBrokerStatusDescription,
	LS.LogShippingCriticalCount,
	LS.LogShippingWarningCount,
	LS.LogShippingOKCount,
	LS.LogShippingNACount,
	LS.LogShippingMaxTotalTimeBehind,
	LS.LogShippingNoRestoreCount,
	LS.LogShippingInitializingCount,
	ISNULL(TLS.Status,3) AS TLSCertificateStatus,
	LEFT(TLS.StatusDescription,500) AS TLSCertificateStatusDescription,
	ISNULL(FC.Status,3) AS FailoverClusterStatus, /* N/A if it's not a failover cluster instance */
	CASE WHEN FC.InstanceID IS NOT NULL THEN LEFT(CONCAT(FC.StatusDescription,'.  Running on ',FC.OwnerNode,'.','  Last failover: ' + CONVERT(VARCHAR(16),FC.LastFailover,120) + ' UTC.'),500) END AS FailoverClusterStatusDescription,
	CASE WHEN @SecurityCheckError IS NOT NULL AND ISNULL(I.EngineEdition, 0) <> 5 AND ISNULL(SEC.SecurityStatus,3) <> 1 THEN 2 ELSE ISNULL(SEC.SecurityStatus,3) END AS SecurityStatus,
	CASE WHEN @SecurityCheckError IS NOT NULL AND ISNULL(I.EngineEdition, 0) <> 5 THEN @SecurityCheckError ELSE SEC.StatusDescription END AS SecurityStatusDescription
INTO #Summary
FROM dbo.Instances I 
OUTER APPLY(
			SELECT ISNULL(
							(
							SELECT AJT.AgentIsRunningCheck
							FROM dbo.AgentJobThresholds AJT 
							WHERE AJT.InstanceID = I.InstanceID
							AND AJT.job_id = '00000000-0000-0000-0000-000000000000'
							),
							(
							SELECT AJT.AgentIsRunningCheck
							FROM dbo.AgentJobThresholds AJT 
							WHERE AJT.InstanceID = -1
							AND AJT.job_id = '00000000-0000-0000-0000-000000000000'
							)
						) AS AgentIsRunningCheck
			) AJT	
LEFT JOIN #LogShippingStatus LS ON I.InstanceID = LS.InstanceID
LEFT JOIN #BackupStatus B ON I.InstanceID = B.InstanceID
LEFT JOIN #DriveStatus D ON I.InstanceID = D.InstanceID
LEFT JOIN #FileGroupStatus F ON I.InstanceID = F.InstanceID
LEFT JOIN #JobStatus J ON I.InstanceID = J.InstanceID
LEFT JOIN #AGStatus ag ON I.InstanceID= ag.InstanceID
LEFT JOIN #CorruptionStatus dc ON I.InstanceID = dc.InstanceID
LEFT JOIN #CollectionErrorStatus errSummary ON I.InstanceID = errSummary.InstanceID
LEFT JOIN #CollectionHealth CH ON I.InstanceID = CH.InstanceID
LEFT JOIN #CollectionStatus SSD ON I.InstanceID = SSD.InstanceID
LEFT JOIN #DBCCStatus dbc ON I.InstanceID = dbc.InstanceID
LEFT JOIN #AlertStatus a ON I.InstanceID = a.InstanceID 
LEFT JOIN dbo.CollectionDates OSInfoCD ON OSInfoCD.InstanceID = I.InstanceID AND OSInfoCD.Reference='OSInfo'
LEFT JOIN dbo.CollectionDates AlertCD ON AlertCD.InstanceID = I.InstanceID AND AlertCD.Reference='Alerts'
OUTER APPLY(SELECT TOP(1) IUT.WarningThreshold AS UptimeWarningThreshold,
                          IUT.CriticalThreshold AS UptimeCriticalThreshold,
						  CASE WHEN IUT.InstanceID =-1 THEN 'Root' ELSE 'Instance' END AS UptimeConfiguredLevel
			FROM dbo.InstanceUptimeThresholds IUT
			WHERE (IUT.InstanceID = I.InstanceID OR IUT.InstanceID=-1) 
			ORDER BY IUT.InstanceID DESC) UTT		
LEFT JOIN #CustomChecksStatus cus ON cus.InstanceID = I.InstanceID
LEFT JOIN #MirroringStatus dbm ON dbm.InstanceID = I.InstanceID
LEFT JOIN #QueryStoreStatus QS ON QS.InstanceID = I.InstanceID
LEFT JOIN #IdentityStatus Ident ON Ident.InstanceID = I.InstanceID
LEFT JOIN #DatabaseStateStatus DBState ON I.InstanceID = DBState.InstanceID
LEFT JOIN #ServiceBrokerStatus SB ON I.InstanceID = SB.InstanceID
LEFT JOIN dbo.TLSCertificateInfo TLS ON I.InstanceID = TLS.InstanceID
LEFT JOIN dbo.FailoverClusterInfo FC ON I.InstanceID = FC.InstanceID
LEFT JOIN SecurityCheck.InstanceStatus SEC ON I.InstanceID = SEC.InstanceID
OUTER APPLY(
			SELECT TOP(1)	FirstFail,
							LastFail,
							IsCurrent
			FROM dbo.OfflineInstances OI
			WHERE OI.InstanceID = I.InstanceID
			ORDER BY OI.FirstFail DESC
) AS LastOffline
WHERE I.IsActive=1
AND I.EngineEdition<> 5 -- not azure
UNION ALL
SELECT I.InstanceID,
	I.Instance,
	I.InstanceGroupName,
	3 AS LogShippingStatus,
	3 AS FullBackupStatus,
	3 AS LogBackupStatus,
	3 AS DiffBackupStatus,
	3 AS DriveStatus,
	ISNULL(F.FileFreeSpaceStatus,3) AS FileFreeSpaceStatus,
	ISNULL(F.LogFreeSpaceStatus,3) AS LogFreeSpaceStatus,
	ISNULL(EJ.JobStatus,3) AS JobStatus, /* Elastic jobs, where the database is the job database of an elastic job agent */
	3 AS AGStatus,
	NULL AS DetectedCorruptionDateUtc,
	3 AS CorruptionStatus,
	CASE WHEN CH.InstanceID IS NOT NULL THEN CH.CollectionHealthStatus WHEN errSummary.SucceedAfterErrorCount=0 THEN 1 WHEN errSummary.CollectionErrorCount>0 THEN 2 ELSE 4 END AS CollectionErrorStatus,
	CASE WHEN CH.InstanceID IS NOT NULL THEN CH.ProblemCollectionCount ELSE ISNULL(errSummary.CollectionErrorCount,0) END AS CollectionErrorCount, /* Collections at warning or critical where the status is collection health, otherwise errors */
	SSD.SnapshotAgeMin AS SnapshotAgeMin,
	SSD.SnapshotAgeMax AS SnapshotAgeMax,
	ISNULL(SSD.CollectionDatesStatus,3) AS SnapshotAgeStatus,
	NULL AS sqlserver_start_time_utc,
	0 AS UTCOffset,
	NULL AS sqlserver_uptime,
	3 AS UptimeStatus,
	NULL AS UptimeWarningThreshold,
	NULL AS UptimeCriticalThreshold,
	NULL AS UptimeConfiguredLevel,
	NULL AS AdditionalUptime,
	NULL AS host_uptime,
	NULL AS	host_start_time_utc,
	NULL AS MemoryDumpCount,
	NULL AS LastMemoryDump,
	NULL AS LastMemoryDumpUTC,
	3 AS MemoryDumpStatus,
    3 AS  LastGoodCheckDBStatus,
    NULL AS LastGoodCheckDBCriticalCount,
    NULL AS LastGoodCheckDBWarningCount,
    NULL AS LastGoodCheckDBHealthyCount,
    NULL AS LastGoodCheckDBNACount,
	NULL AS OldestLastGoodCheckDBTime,
	NULL AS DaysSinceLastGoodCheckDB,
	NULL AS LastAlert,
	NULL AS LastCritical,
	NULL AS TotalAlerts,
	3 AlertStatus,
	NULL AS AlertSnapshotDate,
	NULL AS IsAgentRunning,
	3 AS IsAgentRunningStatus,
	ISNULL(cus.Status,3) AS CustomCheckStatus,
	3 AS MirroringStatus,
	ISNULL(EPS.ElasticPoolStorageStatus,3) AS ElasticPoolStorageStatus,
	ISNULL(F.PctMaxSizeStatus,3) AS PctMaxSizeStatus,
	ISNULL(QS.QueryStoreStatus,3) AS QueryStoreStatus,
	3 AS DBMailStatus,
	NULL AS DBMailStatusDescription,
	ISNULL(Ident.IdentityStatus,3) IdentityStatus,
	Ident.MaxIdentityPctUsed AS MaxIdentityPctUsed,
	I.ShowInSummary,
	~I.ShowInSummary AS IsHidden,
	ISNULL(DBState.DatabaseStateStatus,4) AS DatabaseStateStatus,
	GETUTCDATE() AS RefreshDate,
	CAST(1 AS BIT) AS IsAzure,
	Ident.MinIdentityEstimatedDays,
	CASE WHEN LastOffline.Iscurrent=1 THEN LastOffline.FirstFail ELSE NULL END AS OfflineSince,
	LastOffline.FirstFail,
	CAST(NULL AS DATETIME2) AS OSInfoSnapshotDate,
	3 AS ServiceBrokerStatus,
	NULL AS ServiceBrokerStatusDescription,
	NULL AS LogShippingCriticalCount,
	NULL AS LogShippingWarningCount,
	NULL AS LogShippingOKCount,
	NULL AS LogShippingNACount,
	NULL AS LogShippingMaxTotalTimeBehind,
	NULL AS LogShippingNoRestoreCount,
	NULL AS LogShippingInitializingCount,
	3 AS TLSCertificateStatus,
	NULL AS TLSCertificateStatusDescription,
	3 AS FailoverClusterStatus,
	NULL AS FailoverClusterStatusDescription,
	3 AS SecurityStatus,
	NULL AS SecurityStatusDescription
FROM dbo.Instances I
LEFT JOIN #CollectionErrorStatus errSummary  ON I.InstanceID = errSummary.InstanceID
LEFT JOIN #CollectionHealth CH ON I.InstanceID = CH.InstanceID
LEFT JOIN #FileGroupStatus F ON I.InstanceID = F.InstanceID
LEFT JOIN #CollectionStatus SSD ON I.InstanceID = SSD.InstanceID
LEFT JOIN #CustomChecksStatus cus ON cus.InstanceID = I.InstanceID
LEFT JOIN #ElasticPoolStatus EPS ON I.InstanceID = EPS.InstanceID
LEFT JOIN #QueryStoreStatus QS ON QS.InstanceID = I.InstanceID
LEFT JOIN #IdentityStatus Ident ON Ident.InstanceID = I.InstanceID
LEFT JOIN #DatabaseStateStatus DBState ON I.InstanceID = DBState.InstanceID
LEFT JOIN #ElasticJobStatus EJ ON I.InstanceID = EJ.InstanceID
OUTER APPLY(
			SELECT TOP(1)	FirstFail,
							LastFail,
							IsCurrent
			FROM dbo.OfflineInstances OI
			WHERE OI.InstanceID = I.InstanceID
			ORDER BY OI.FirstFail DESC
) AS LastOffline
WHERE I.EngineEdition=5 -- azure
AND I.IsActive=1

BEGIN TRAN

/*
	TABLOCKX serializes concurrent refreshes.  Without it, two refreshes against an empty table (e.g. first load on a new repository)
	both delete nothing, then both insert the same InstanceIDs and the second fails with a PK_Summary violation.
	The lock is held until COMMIT so the second refresh deletes the first one's rows before inserting its own.
*/
DELETE dbo.Summary WITH (TABLOCKX)
INSERT INTO dbo.Summary(
	InstanceID,
	Instance,
	InstanceGroupName,
	LogShippingStatus,
	FullBackupStatus,
	LogBackupStatus,
	DiffBackupStatus,
	DriveStatus,
	FileFreeSpaceStatus,
	LogFreeSpaceStatus,
	JobStatus,
	AGStatus,
	DetectedCorruptionDateUtc,
	CorruptionStatus,
	CollectionErrorStatus,
	CollectionErrorCount,
	SnapshotAgeMin,
	SnapshotAgeMax,
	SnapshotAgeStatus,
	sqlserver_start_time_utc,
	UTCOffset,
	sqlserver_uptime,
	UptimeStatus,
	UptimeWarningThreshold,
	UptimeCriticalThreshold,
	UptimeConfiguredLevel,
	AdditionalUptime,
	host_uptime,
	host_start_time_utc,
	MemoryDumpCount,
	LastMemoryDump,
	LastMemoryDumpUTC,
	MemoryDumpStatus,
	LastGoodCheckDBStatus,
	LastGoodCheckDBCriticalCount,
	LastGoodCheckDBWarningCount,
	LastGoodCheckDBHealthyCount,
	LastGoodCheckDBNACount,
	OldestLastGoodCheckDBTime,
	DaysSinceLastGoodCheckDB,
	LastAlert,
	LastCritical,
	TotalAlerts,
	AlertStatus,
	AlertSnapshotDate,
	IsAgentRunning,
	IsAgentRunningStatus,
	CustomCheckStatus,
	MirroringStatus,
	ElasticPoolStorageStatus,
	PctMaxSizeStatus,
	QueryStoreStatus,
	DBMailStatus,
	DBMailStatusDescription,
	IdentityStatus,
	MaxIdentityPctUsed,
	ShowInSummary,
	IsHidden,
	DatabaseStateStatus,
	RefreshDate,
	IsAzure,
	MinIdentityEstimatedDays,
	OfflineSince,
	LastFail,
	OSInfoSnapshotDate,
	ServiceBrokerStatus,
	ServiceBrokerStatusDescription,
	LogShippingCriticalCount,
	LogShippingWarningCount,
	LogShippingOKCount,
	LogShippingNACount,
	LogShippingMaxTotalTimeBehind,
	LogShippingNoRestoreCount,
	LogShippingInitializingCount,
	TLSCertificateStatus,
	TLSCertificateStatusDescription,
	FailoverClusterStatus,
	FailoverClusterStatusDescription
)
SELECT InstanceID,
	Instance,
	InstanceGroupName,
	LogShippingStatus,
	FullBackupStatus,
	LogBackupStatus,
	DiffBackupStatus,
	DriveStatus,
	FileFreeSpaceStatus,
	LogFreeSpaceStatus,
	JobStatus,
	AGStatus,
	DetectedCorruptionDateUtc,
	CorruptionStatus,
	CollectionErrorStatus,
	CollectionErrorCount,
	SnapshotAgeMin,
	SnapshotAgeMax,
	SnapshotAgeStatus,
	sqlserver_start_time_utc,
	UTCOffset,
	sqlserver_uptime,
	UptimeStatus,
	UptimeWarningThreshold,
	UptimeCriticalThreshold,
	UptimeConfiguredLevel,
	AdditionalUptime,
	host_uptime,
	host_start_time_utc,
	MemoryDumpCount,
	LastMemoryDump,
	LastMemoryDumpUTC,
	MemoryDumpStatus,
	LastGoodCheckDBStatus,
	LastGoodCheckDBCriticalCount,
	LastGoodCheckDBWarningCount,
	LastGoodCheckDBHealthyCount,
	LastGoodCheckDBNACount,
	OldestLastGoodCheckDBTime,
	DaysSinceLastGoodCheckDB,
	LastAlert,
	LastCritical,
	TotalAlerts,
	AlertStatus,
	AlertSnapshotDate,
	IsAgentRunning,
	IsAgentRunningStatus,
	CustomCheckStatus,
	MirroringStatus,
	ElasticPoolStorageStatus,
	PctMaxSizeStatus,
	QueryStoreStatus,
	DBMailStatus,
	DBMailStatusDescription,
	IdentityStatus,
	MaxIdentityPctUsed,
	ShowInSummary,
	IsHidden,
	DatabaseStateStatus,
	RefreshDate,
	IsAzure,
	MinIdentityEstimatedDays,
	OfflineSince,
	LastFail,
	OSInfoSnapshotDate,
	ServiceBrokerStatus,
	ServiceBrokerStatusDescription,
	LogShippingCriticalCount,
	LogShippingWarningCount,
	LogShippingOKCount,
	LogShippingNACount,
	LogShippingMaxTotalTimeBehind,
	LogShippingNoRestoreCount,
	LogShippingInitializingCount,
	TLSCertificateStatus,
	TLSCertificateStatusDescription,
	FailoverClusterStatus,
	FailoverClusterStatusDescription
FROM #Summary

/* Kept apart from dbo.Summary, which every app user can read */
DELETE SecurityCheck.Summary
INSERT INTO SecurityCheck.Summary(InstanceID, SecurityStatus, SecurityStatusDescription)
SELECT InstanceID, SecurityStatus, SecurityStatusDescription
FROM #Summary

COMMIT