/*
	Elastic jobs with their status (dbo.ElasticJobStatus) - the Elastic Jobs tab.  The same parameters as dbo.AgentJobsReport_Get.
	Also returns the job's schedule and its most recent execution (whether it's running now, and its message), and when the job database was
	last collected (dbo.CollectionDatesStatus), so it's clear how up to date the rest is.
*/
CREATE PROC dbo.ElasticJobsReport_Get(
	@InstanceIDs IDs READONLY,
	@enabled BIT=NULL,
	@IncludeCritical BIT=1,
	@IncludeWarning BIT=1,
	@IncludeNA BIT=0,
	@IncludeOK BIT=0,
	@IncludeACK BIT=1,
	@JobName NVARCHAR(128)=NULL,
	@JobID UNIQUEIDENTIFIER=NULL,
	@ShowHidden BIT=1
)
AS
DECLARE @SQL NVARCHAR(MAX)
DECLARE @StatusesString NVARCHAR(MAX) = '0' + CASE WHEN @IncludeCritical=1 THEN ',1' ELSE '' END +
											CASE WHEN @IncludeWarning=1 THEN ',2' ELSE '' END +
											CASE WHEN @IncludeNA=1 THEN ',3' ELSE '' END +
											CASE WHEN @IncludeOK=1 THEN ',4' ELSE '' END +
											CASE WHEN @IncludeACK=1 THEN ',5' ELSE '' END

SET @SQL = N'
SELECT	J.Instance,
		J.InstanceDisplayName,
		J.InstanceID,
		J.job_id,
		J.name,
		J.description,
		CASE WHEN J.schedule_interval_type IS NULL THEN NULL
			WHEN J.schedule_interval_type = ''Once'' THEN ''Once''
			ELSE CONCAT(''Every '',J.schedule_interval_count,'' '',J.schedule_interval_type) END AS Schedule,
		J.schedule_start_time,
		J.schedule_end_time,
		LastExec.lifecycle AS LastLifecycle,
		LastExec.LastExecutionStart,
		CAST(CASE WHEN LastExec.is_active = 1 THEN 1 ELSE 0 END AS BIT) AS IsRunning,
		LastExec.last_message AS LastMessage,
		J.LastFailed,
		J.TimeSinceLastFailed,
		J.TimeSinceLastFailureStatus,
		J.LastSucceeded,
		J.TimeSinceLastSucceeded,
		J.TimeSinceLastSucceededStatus,
		J.FailCount24Hrs,
		J.FailCount24HrsStatus,
		J.SucceededCount24Hrs,
		J.FailCount7Days,
		J.FailCount7DaysStatus,
		J.SucceededCount7Days,
		J.JobStepFails7Days,
		J.JobStepFail7DaysStatus,
		J.JobStepFails24Hrs,
		J.JobStepFail24HrsStatus,
		J.SkippedCount7Days,
		J.RetryCount7Days,
		J.enabled,
		J.MaxDurationSec,
		J.MaxDuration,
		J.AvgDurationSec,
		J.AvgDuration,
		J.LastFailStatus,
		J.IsLastFail,
		J.TimeSinceLastFailureWarning,
		J.TimeSinceLastFailureCritical,
		J.TimeSinceLastSucceededWarning,
		J.TimeSinceLastSucceededCritical,
		J.FailCount24HrsWarning,
		J.FailCount24HrsCritical,
		J.FailCount7DaysCritical,
		J.FailCount7DaysWarning,
		J.JobStepFails24HrsWarning,
		J.JobStepFails24HrsCritical,
		J.JobStepFails7DaysWarning,
		J.JobStepFails7DaysCritical,
		J.LastFailIsCritical,
		J.LastFailIsWarning,
		J.ConfiguredLevel,
		J.IsExcluded,
		J.JobStatus,
		J.AckDate,
		J.AckStatus,
		J.StepLastFailed,
		J.IgnoreCancelled,
		J.CancelledCount24Hrs,
		J.CancelledCount7Days,
		CD.SnapshotDate,
		CD.HumanSnapshotAge AS SnapshotAge,
		CD.Status AS SnapshotStatus
FROM dbo.ElasticJobStatus J
LEFT JOIN dbo.CollectionDatesStatus CD ON CD.InstanceID = J.InstanceID AND CD.Reference = ''ElasticJobs''
OUTER APPLY(SELECT TOP(1)	E.lifecycle,
							E.is_active,
							ISNULL(E.start_time,E.create_time) AS LastExecutionStart,
							E.last_message
			FROM dbo.ElasticJobExecutions E
			WHERE E.InstanceID = J.InstanceID
			AND E.job_id = J.job_id
			AND E.step_id = 0
			ORDER BY E.create_time DESC) LastExec
WHERE J.JobStatus IN(' + @StatusesString + ')
' + CASE WHEN @enabled IS NULL THEN '' ELSE 'AND J.enabled=@enabled' END + '
' + CASE WHEN EXISTS(SELECT 1 FROM @InstanceIDs) THEN 'AND EXISTS(SELECT 1 FROM @InstanceIDs I WHERE I.ID = J.InstanceID)' ELSE '' END + '
' + CASE WHEN @JobName IS NULL THEN '' ELSE 'AND J.name LIKE @JobName' END + '
' + CASE WHEN @JobID IS NULL THEN '' ELSE 'AND J.job_id = @JobID' END + '
' + CASE WHEN @ShowHidden=1 THEN '' ELSE 'AND J.ShowInSummary=1' END + '
ORDER BY J.IsLastFail DESC,J.LastFailed DESC,J.name'

EXEC sp_executesql @SQL,N'@InstanceIDs IDs READONLY,@JobName NVARCHAR(128),@JobID UNIQUEIDENTIFIER,@enabled BIT',@InstanceIDs,@JobName,@JobID,@enabled
GO
GRANT EXECUTE
	ON OBJECT::[dbo].[ElasticJobsReport_Get] TO [Reports]
	AS [dbo];
