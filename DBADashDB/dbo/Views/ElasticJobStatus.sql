/*
	Status of each elastic job - the same rules and columns as dbo.AgentJobStatus, so the thresholds, exclusions and acknowledgement work
	the same way.  Thresholds are dbo.AgentJobThresholds: set for the job, for the instance (the agent's job database) or at root level,
	which also applies to SQL Agent jobs.  Exclusions are dbo.AgentJobExclusions - elastic jobs have no category, so an exclusion with a
	category filter doesn't apply to them.
	Job step fails are executions of the job's steps against their targets that failed.
*/
CREATE VIEW dbo.ElasticJobStatus
AS
SELECT	J.Instance, 
		J.InstanceDisplayName,
		J.InstanceID,
		J.job_id,
		J.name,
		J.schedule_interval_type,
		J.schedule_interval_count,
		J.schedule_start_time,
		J.schedule_end_time,
		J.description,
		F.LastFailed, 
		FS.TimeSinceLastFailedMin AS TimeSinceLastFailed,
		st.TimeSinceLastFailureStatus,
		J.LastSucceeded,
		J.TimeSinceLastSucceeded,
		st.TimeSinceLastSucceededStatus,
		F.FailCount24Hrs,
		st.FailCount24HrsStatus,
		J.SucceededCount24Hrs,
		F.FailCount7Days,
		st.FailCount7DaysStatus,
		J.SucceededCount7Days,
		F.JobStepFails7Days,
		st.JobStepFail7DaysStatus,
		F.JobStepFails24Hrs,
		st.JobStepFail24HrsStatus,
		J.enabled,
		J.MaxDurationSec,
		MaxD.HumanDuration AS MaxDuration,
		J.AvgDurationSec,
		AvgD.HumanDuration AS AvgDuration,
		st.LastFailStatus,
		FS.IsLastFail,
		cfg.TimeSinceLastFailureWarning,
		cfg.TimeSinceLastFailureCritical,
		cfg.TimeSinceLastSucceededWarning,
		cfg.TimeSinceLastSucceededCritical,
		cfg.FailCount24HrsWarning,
		cfg.FailCount24HrsCritical,
		cfg.FailCount7DaysCritical,
		cfg.FailCount7DaysWarning,
		cfg.JobStepFails24HrsWarning,
		cfg.JobStepFails24HrsCritical,
		cfg.JobStepFails7DaysWarning,
		cfg.JobStepFails7DaysCritical,
		cfg.LastFailIsCritical,
		cfg.LastFailIsWarning,
		CASE WHEN exc.IsExcluded=1 AND exc.ExcludedAtInstanceID=-1 THEN 'Excluded (Root)'
			WHEN exc.IsExcluded=1 THEN 'Excluded (Instance)'
			WHEN cfg.job_id='00000000-0000-0000-0000-000000000000' AND cfg.InstanceID =-1 THEN 'Root'
			WHEN cfg.job_id='00000000-0000-0000-0000-000000000000' THEN 'Instance'
			WHEN cfg.job_id IS NULL THEN 'N/A'
			ELSE 'Job' END AS ConfiguredLevel,
		exc.IsExcluded,
		CASE	WHEN exc.IsExcluded=1 THEN 3 /* N/A.  Job excluded by a name/category exclusion rule */
				WHEN J.enabled=0 THEN 3 /* N/A.  Not enabled */
				WHEN	(
						st.TimeSinceLastFailureStatus=1 
						OR st.TimeSinceLastSucceededStatus=1 
						OR st.FailCount24HrsStatus=1 
						OR st.FailCount7DaysStatus=1 
						OR st.JobStepFail7DaysStatus=1 
						OR st.JobStepFail24HrsStatus=1 
						OR st.LastFailStatus=1
						)			
					THEN 1 /* Critical if any status is critical */
				WHEN	(
						st.TimeSinceLastFailureStatus=2 
						OR st.TimeSinceLastSucceededStatus=2 
						OR st.FailCount24HrsStatus=2 
						OR st.FailCount7DaysStatus=2
						OR st.JobStepFail7DaysStatus=2 
						OR st.JobStepFail24HrsStatus=2 
						OR st.LastFailStatus=2 
						)
					THEN 2 /* Warning */
				WHEN	(
						st.TimeSinceLastFailureStatus=5 
						OR st.TimeSinceLastSucceededStatus=5
						OR st.FailCount24HrsStatus=5 
						OR st.FailCount7DaysStatus=5
						OR st.JobStepFail7DaysStatus=5 
						OR st.JobStepFail24HrsStatus=5 
						OR st.LastFailStatus=5 
						)
					THEN 5 /* Acknowledged */
				WHEN (st.TimeSinceLastFailureStatus=4 
					OR st.TimeSinceLastSucceededStatus=4 
					OR st.FailCount24HrsStatus=4
					OR st.FailCount7DaysStatus=4 
					OR st.JobStepFail7DaysStatus=4 
					OR st.JobStepFail24HrsStatus=4 
					OR st.LastFailStatus=4
					)
					THEN 4 /* Good */
				ELSE 3 /* N/A */
				END AS JobStatus, /* Overall status. */
	J.ShowInSummary,
	J.AckDate,
	CASE WHEN J.AckDate > F.LastFailed AND J.AckDate > J.LastSucceeded THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS AckStatus,
	F.StepLastFailed,
	J.SkippedCount7Days,
	J.RetryCount7Days,
	J.RetryCount24Hrs,
	ISNULL(cfg.IgnoreCancelled,CAST(0 AS BIT)) AS IgnoreCancelled,
	J.CancelledCount24Hrs,
	J.CancelledCount7Days
FROM dbo.ElasticJob7Day J
CROSS APPLY dbo.SecondsToHumanDuration(J.MaxDurationSec) AS MaxD
CROSS APPLY dbo.SecondsToHumanDuration(J.AvgDurationSec) AS AvgD
OUTER APPLY(SELECT TOP(1) * 
			FROM dbo.AgentJobThresholds T 
			WHERE (T.InstanceID = J.InstanceID OR T.InstanceID =-1) 
			AND (T.job_id = J.job_id OR T.job_id ='00000000-0000-0000-0000-000000000000')
			ORDER BY T.InstanceID DESC,T.job_id DESC) cfg
/* Cancelled executions count as failures, unless the thresholds ignore them.  The failures returned are the ones the status is based on. */
CROSS APPLY(SELECT	CASE WHEN cfg.IgnoreCancelled=1 THEN J.LastFailedExCancelled ELSE J.LastFailed END AS LastFailed,
					CASE WHEN cfg.IgnoreCancelled=1 THEN J.StepLastFailedExCancelled ELSE J.StepLastFailed END AS StepLastFailed,
					J.FailCount24Hrs - CASE WHEN cfg.IgnoreCancelled=1 THEN J.CancelledCount24Hrs ELSE 0 END AS FailCount24Hrs,
					J.FailCount7Days - CASE WHEN cfg.IgnoreCancelled=1 THEN J.CancelledCount7Days ELSE 0 END AS FailCount7Days,
					J.JobStepFails24Hrs - CASE WHEN cfg.IgnoreCancelled=1 THEN J.JobStepCancelled24Hrs ELSE 0 END AS JobStepFails24Hrs,
					J.JobStepFails7Days - CASE WHEN cfg.IgnoreCancelled=1 THEN J.JobStepCancelled7Days ELSE 0 END AS JobStepFails7Days
			) F
CROSS APPLY(SELECT	CASE WHEN F.LastFailed > ISNULL(J.LastSucceeded,'19000101') THEN 1 ELSE 0 END AS IsLastFail,
					DATEDIFF(mi,F.LastFailed,GETUTCDATE()) AS TimeSinceLastFailedMin
			) FS
/* Job is excluded from monitoring if it matches a name/category/description exclusion defined at root (InstanceID=-1) or instance level.
   Filters use LIKE-or-equals matching (mirrors Alert.AgentJobAlert_Upd).  A NULL filter matches any value. */
OUTER APPLY(SELECT CAST(CASE WHEN COUNT(*)>0 THEN 1 ELSE 0 END AS BIT) AS IsExcluded,
					/* MAX prefers an instance-level match (InstanceID>=0) over a root match (-1) when both apply */
					MAX(ex.InstanceID) AS ExcludedAtInstanceID
				FROM dbo.AgentJobExclusions ex
				WHERE (ex.InstanceID = J.InstanceID OR ex.InstanceID = -1)
				AND (ex.JobNameFilter IS NULL OR J.name LIKE ex.JobNameFilter OR J.name = ex.JobNameFilter)
				AND ex.CategoryFilter IS NULL /* No category */
				AND (ex.DescriptionFilter IS NULL OR J.description LIKE ex.DescriptionFilter OR J.description = ex.DescriptionFilter)
				) exc
OUTER APPLY(SELECT	CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (FS.TimeSinceLastFailedMin <= cfg.TimeSinceLastFailureCritical OR FS.TimeSinceLastFailedMin <= cfg.TimeSinceLastFailureWarning) 
							AND J.AckDate > ISNULL(F.LastFailed,'19000101') THEN 5 /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN FS.TimeSinceLastFailedMin <= cfg.TimeSinceLastFailureCritical THEN 1 /* Critical. */
						WHEN FS.TimeSinceLastFailedMin <= cfg.TimeSinceLastFailureWarning THEN 2 /* Warning. */
						WHEN cfg.TimeSinceLastFailureWarning IS NULL AND cfg.TimeSinceLastFailureCritical IS NULL THEN 3 /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS TimeSinceLastFailureStatus, 

					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (J.TimeSinceLastSucceededMin  >= cfg.TimeSinceLastSucceededCritical OR  J.TimeSinceLastSucceededMin >= cfg.TimeSinceLastSucceededWarning)
							AND J.AckDate > ISNULL(F.LastFailed,'19000101') 
							AND J.AckDate > ISNULL(J.LastSucceeded,'19000101') 
							AND J.AckDate > DATEADD(d,-1,GETUTCDATE()) 
							THEN 5 /* Acknowledged.  Warning or Critical threshold met.  Acknowledged within the last 24hrs and no success/failure since Acknowledged  */
						WHEN J.TimeSinceLastSucceededMin >= cfg.TimeSinceLastSucceededCritical THEN 1 /* Critical. */
						WHEN J.TimeSinceLastSucceededMin >= cfg.TimeSinceLastSucceededWarning THEN 2 /* Warning. */
						WHEN cfg.TimeSinceLastSucceededWarning IS NULL AND cfg.TimeSinceLastSucceededCritical IS NULL THEN 3 /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS TimeSinceLastSucceededStatus, 

					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (F.FailCount24Hrs >= cfg.FailCount24HrsCritical OR  F.FailCount24Hrs >= cfg.FailCount24HrsWarning) 
							AND J.AckDate > ISNULL(F.LastFailed,'19000101') 
							THEN 5  /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN F.FailCount24Hrs >= cfg.FailCount24HrsCritical THEN 1 /* Critical. */
						WHEN F.FailCount24Hrs >= cfg.FailCount24HrsWarning THEN 2 /* Warning. */
						WHEN cfg.FailCount24HrsWarning IS NULL AND cfg.FailCount24HrsCritical IS NULL THEN 3  /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS FailCount24HrsStatus, 

					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (F.FailCount7Days >= cfg.FailCount7DaysCritical OR F.FailCount7Days >= cfg.FailCount7DaysWarning) 
							AND J.AckDate > ISNULL(F.LastFailed,'19000101') THEN 5  /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN F.FailCount7Days >= cfg.FailCount7DaysCritical THEN 1 /* Critical. */
						WHEN F.FailCount7Days >= cfg.FailCount7DaysWarning THEN 2 /* Warning. */
						WHEN cfg.FailCount7DaysWarning IS NULL AND cfg.FailCount7DaysCritical IS NULL THEN 3  /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS FailCount7DaysStatus, 
						
					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (F.JobStepFails7Days >= cfg.JobStepFails7DaysCritical OR F.JobStepFails7Days >= cfg.JobStepFails7DaysWarning) 
							AND  J.AckDate > ISNULL(F.StepLastFailed,'19000101') 
							THEN 5  /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN F.JobStepFails7Days >= cfg.JobStepFails7DaysCritical THEN 1 /* Critical. */
						WHEN F.JobStepFails7Days >= cfg.JobStepFails7DaysWarning THEN 2 /* Warning. */
						WHEN cfg.JobStepFails7DaysWarning IS NULL AND cfg.JobStepFails7DaysCritical IS NULL THEN 3  /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS JobStepFail7DaysStatus,

					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN (F.JobStepFails24Hrs >= cfg.JobStepFails24HrsCritical OR F.JobStepFails24Hrs >= cfg.JobStepFails24HrsWarning) 
							AND J.AckDate > ISNULL(F.StepLastFailed,'19000101') 
							THEN 5  /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN F.JobStepFails24Hrs >= cfg.JobStepFails24HrsCritical THEN 1 /* Critical. */
						WHEN F.JobStepFails24Hrs >= cfg.JobStepFails24HrsWarning THEN 2 /* Warning. */
						WHEN cfg.JobStepFails24HrsWarning IS NULL AND cfg.JobStepFails24HrsCritical IS NULL THEN 3 /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS JobStepFail24HrsStatus,

					CASE WHEN exc.IsExcluded=1 THEN 3 /* N/A. Job excluded by a name/category/description exclusion rule */
						WHEN J.enabled=0 THEN 3 /* N/A. Job not enabled */
						WHEN J.AckDate > ISNULL(F.LastFailed,'19000101') 
							AND FS.IsLastFail=1 
							AND (cfg.LastFailIsCritical=1 OR cfg.LastFailIsWarning=1) 
							THEN 5 /* Acknowledged.  Warning or Critical threshold met but acknowledged date greater than last failed */
						WHEN FS.IsLastFail=1 AND cfg.LastFailIsCritical=1 THEN 1 /* Critical. */
						WHEN FS.IsLastFail=1 AND cfg.LastFailIsWarning=1 THEN 2 /* Warning. */
						WHEN cfg.LastFailIsCritical =0 AND cfg.LastFailIsWarning =0 THEN 3 /* N/A.  Threshold not set */
						ELSE 4 END /* Good. */
						AS LastFailStatus 
				) St