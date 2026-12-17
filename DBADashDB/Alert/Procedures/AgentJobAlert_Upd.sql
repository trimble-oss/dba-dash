CREATE PROC Alert.AgentJobAlert_Upd
AS
/*
	Alerts for enabled SQL Agent jobs that failed within the last hour and haven't succeeded since.

	dbo.Jobs.LastFailed is the time the failed execution started.  The finish time is used to check if the failure is recent, otherwise jobs
	that run for over an hour before they fail wouldn't alert.

	Job history is collected for executions that started in the last 7 days, so a job that runs for longer than that before it fails doesn't alert.

	dbo.Jobs.LastFailed counts a cancelled execution as a failure.  A rule with the IgnoreCancelled option uses LastFailedExCancelled
	instead.  A cancelled execution doesn't resolve the alert for an earlier failure, or let a lower priority rule take it over.
*/
DECLARE @Type VARCHAR(50)= 'AgentJob'
DECLARE @AlertKeyPrefix NVARCHAR(256) = 'Job:'
DECLARE @FailedSince DATETIME2(2) = DATEADD(mi,-60,SYSUTCDATETIME())
/* Check if we have any rules to process */
IF NOT EXISTS(
	SELECT 1 
	FROM Alert.Rules
	WHERE Type = @Type
)
BEGIN
	PRINT CONCAT('No rules of type ',@Type,' to process')
	RETURN;
END
PRINT CONCAT('Processing alerts of type ',@Type)
EXEC Alert.ApplicableInstances_Ensure;

CREATE TABLE #RecentJobs(
	InstanceID INT NOT NULL,
	job_id UNIQUEIDENTIFIER NOT NULL,
	LastFailed DATETIME2 NULL,
	LastSucceeded DATETIME2 NULL,
	LastFailedExCancelled DATETIME2 NULL,
	IsRecentExCancelled BIT NOT NULL, /* The last failure that wasn't cancelled is recent too, and the job hasn't succeeded since */
	name NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	category NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	PRIMARY KEY(InstanceID,job_id)
)
/*	Get a list of recently failed jobs that haven't succeeded since.  LastFailed is never before LastFailedExCancelled, so this includes every
	job with a recent failure that wasn't cancelled. */
INSERT INTO #RecentJobs(
	InstanceID,
	job_id,
	LastFailed,
	LastSucceeded,
	LastFailedExCancelled,
	IsRecentExCancelled,
	name,
	category
)
SELECT InstanceID,
	J.job_id,
	J.LastFailed,
	J.LastSucceeded,
	J.LastFailedExCancelled,
	CASE WHEN J.LastSucceeded>=J.LastFailedExCancelled THEN 0
		WHEN J.LastFailedExCancelled=J.LastFailed OR J.LastFailedExCancelled>=@FailedSince THEN 1
		WHEN EXISTS(SELECT 1
				FROM dbo.JobHistory JH
				WHERE JH.InstanceID = J.InstanceID
				AND JH.job_id = J.job_id
				AND JH.step_id = 0 /* Job outcome */
				AND JH.RunDateTime = J.LastFailedExCancelled
				AND JH.FinishDateTime>=@FailedSince
				) THEN 1
		ELSE 0 END AS IsRecentExCancelled,
	J.name,
	J.category
FROM dbo.Jobs J
WHERE (J.LastFailed>=@FailedSince /* Started, so also finished, within the last hour */
	OR EXISTS(	SELECT 1 /* Started earlier, but finished within the last hour */
				FROM dbo.JobHistory JH
				WHERE JH.InstanceID = J.InstanceID
				AND JH.job_id = J.job_id
				AND JH.step_id = 0 /* Job outcome */
				AND JH.RunDateTime = J.LastFailed
				AND JH.FinishDateTime>=@FailedSince
				)
	)
AND (J.LastSucceeded<J.LastFailed OR J.LastSucceeded IS NULL) /* Last execution status is failed */
AND J.IsActive=1
AND J.enabled=1

CREATE TABLE #AgentJobApplicable(
	InstanceID INT NOT NULL,
	Priority TINYINT NOT NULL,
	Category NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
	JobName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
	ExcludeCategory NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
	ExcludeJobName NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
	RuleID INT NOT NULL,
	GroupID INT NOT NULL DEFAULT(0),
	IgnoreCancelled BIT NOT NULL
)
/* Get a list of rules and instances they apply to */
INSERT INTO #AgentJobApplicable(
	InstanceID,
	Priority,
	Category,
	JobName,
	ExcludeCategory,
	ExcludeJobName,
	RuleID,
	GroupID,
	IgnoreCancelled
)
SELECT I.InstanceID,
		R.Priority,
		/* Normalize line breaks to CHAR(10) so we can split on that later. This allows users to enter values with line breaks from the UI */
		NULLIF(LTRIM(REPLACE(REPLACE(D.Category,CHAR(13)+CHAR(10),CHAR(10)),CHAR(13),CHAR(10))),'') AS Category,
		NULLIF(LTRIM(REPLACE(REPLACE(D.JobName,CHAR(13)+CHAR(10),CHAR(10)),CHAR(13),CHAR(10))),'') AS JobName,
		NULLIF(REPLACE(REPLACE(D.ExcludeCategory,CHAR(13)+CHAR(10),CHAR(10)),CHAR(13),CHAR(10)),'') AS ExcludeCategory,
		NULLIF(REPLACE(REPLACE(D.ExcludeJobName,CHAR(13)+CHAR(10),CHAR(10)),CHAR(13),CHAR(10)),'') AS ExcludeJobName,
		R.RuleID,
		R.GroupID,
		ISNULL(TRY_CAST(D.IgnoreCancelled AS BIT),0) AS IgnoreCancelled
FROM Alert.Rules R
OUTER APPLY OPENJSON(CASE WHEN ISJSON(R.Details)=1 THEN R.Details ELSE N'{}' END)
WITH (
	Category NVARCHAR(MAX) '$.Category',
	JobName NVARCHAR(MAX) '$.JobName',
	ExcludeCategory NVARCHAR(MAX) '$.ExcludeCategory',
	ExcludeJobName NVARCHAR(MAX) '$.ExcludeJobName',
	IgnoreCancelled NVARCHAR(10) '$.IgnoreCancelled'
) D
CROSS APPLY Alert.ApplicableInstances_Get(R.RuleID,R.ApplyToTagID,R.ApplyToInstanceID,R.AlertKey,R.ApplyToHidden) I
WHERE R.Type = @Type
AND R.IsActive=1

DECLARE @AlertDetails Alert.AlertDetails

INSERT INTO @AlertDetails(
	InstanceID,
	Priority,
	Message,
	AlertKey,
	RuleID,
	GroupID
)
SELECT J.InstanceID,
		AJA.Priority, 
		J.name + ' job failed',
		CONCAT(@AlertKeyPrefix, J.name) AS AlertKey,
		AJA.RuleID,
		AJA.GroupID
FROM #RecentJobs J
JOIN #AgentJobApplicable AJA ON J.InstanceID = AJA.InstanceID 
LEFT JOIN Alert.AgentJobSnapshot AJS ON AJS.InstanceID = J.InstanceID AND AJS.job_id = J.job_id /* previous snapshot of recently failed jobs */
CROSS APPLY(SELECT CASE WHEN AJA.IgnoreCancelled = 1 THEN J.LastFailedExCancelled ELSE J.LastFailed END AS LastFailed) F
WHERE (F.LastFailed > AJS.LastFailed OR AJS.LastFailed IS NULL) /* Job has failed since the last time this proc was run */
AND (AJA.IgnoreCancelled = 0 OR J.IsRecentExCancelled = 1)
/* Job name matches one of the supplied values or no values supplied */
AND	(
	AJA.JobName IS NULL 
	OR EXISTS(	SELECT 1 
				FROM STRING_SPLIT(AJA.JobName,CHAR(10)) SS 
				OUTER APPLY (SELECT LTRIM(RTRIM(SS.value)) AS value) T
				WHERE T.value <> '' 
				AND (
					J.name LIKE T.value
					OR J.name = T.value
					)					
			)
	)
/* Category matches one of the supplied values or no values supplied. LIKE or = match */
AND (AJA.Category IS NULL
	OR EXISTS(	SELECT 1 
				FROM STRING_SPLIT(AJA.Category,CHAR(10)) SS 
				OUTER APPLY (SELECT LTRIM(RTRIM(SS.value)) AS value) T
				WHERE T.value <> '' 
				AND (
					J.category LIKE T.value
					OR J.category = T.value
					)
				)
	)
/* Job name does not match any of the supplied exclude values. LIKE or = match */
AND NOT EXISTS(	SELECT 1 
				FROM STRING_SPLIT(AJA.ExcludeJobName,CHAR(10)) SS 
				OUTER APPLY (SELECT LTRIM(RTRIM(SS.value)) AS value) T
				WHERE T.value <> '' 
				AND (
					J.name LIKE T.value
					OR J.name = T.value
					)
				)
/* Category does not match any of the supplied exclude values. LIKE or = match */
AND NOT EXISTS(	SELECT 1 
				FROM STRING_SPLIT(AJA.ExcludeCategory,CHAR(10)) SS 
				OUTER APPLY (SELECT LTRIM(RTRIM(SS.value)) AS value) T
				WHERE T.value <> '' 
				AND (
					J.category LIKE T.value
					OR J.category = T.value
					)
				)
/*
	Rules in the same group share an alert for the job, which takes the priority of the rule that reports it.  A cancelled execution is only
	reported by the rules that don't ignore them.  Leave the alert as it is if it's for a failure that's still unresolved, from a rule that
	ignores cancelled executions and comes before this one (the order used by Alert.ActiveAlerts_Upd).
*/
AND NOT EXISTS(	SELECT 1
				FROM Alert.ActiveAlerts AA
				JOIN #AgentJobApplicable R ON R.InstanceID = AA.InstanceID AND R.RuleID = AA.RuleID
				WHERE AA.InstanceID = J.InstanceID
				AND AA.AlertType = @Type
				AND AA.AlertKey = CONCAT(@AlertKeyPrefix, J.name)
				AND AA.GroupID = AJA.GroupID
				AND AA.IsResolved = 0
				AND R.IgnoreCancelled = 1
				AND AJA.IgnoreCancelled = 0
				AND (R.Priority < AJA.Priority OR (R.Priority = AJA.Priority AND R.RuleID < AJA.RuleID))
				AND J.LastFailed > J.LastFailedExCancelled /* The last failure is a cancelled execution */
				AND (J.LastSucceeded <= J.LastFailedExCancelled OR J.LastSucceeded IS NULL) /* Hasn't succeeded since the one before it */
				)


EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AlertDetails,@AlertType=@Type,@ResolveAlertsOfType=0

/*	Resolve AgentJob alerts unless the job is still failing: an enabled job of that name that hasn't succeeded since it last failed.
	Succeeded since, disabled, deleted or renamed resolves it, once that has been the case for the rule's resolve delay.
	If the alert's rule ignores cancelled executions, so does this: an alert left with only cancelled executions is resolved. */
DECLARE @Cleared dbo.BigIDs
INSERT INTO @Cleared(ID)
SELECT AA.AlertID
FROM Alert.ActiveAlerts AA
LEFT JOIN Alert.Rules R ON R.RuleID = AA.RuleID
OUTER APPLY OPENJSON(CASE WHEN ISJSON(R.Details)=1 THEN R.Details ELSE N'{}' END)
WITH (
	IgnoreCancelled NVARCHAR(10) '$.IgnoreCancelled'
) D
WHERE AA.AlertType = @Type
AND NOT EXISTS(SELECT 1
			FROM dbo.Jobs J
			CROSS APPLY(SELECT CASE WHEN TRY_CAST(D.IgnoreCancelled AS BIT) = 1 THEN J.LastFailedExCancelled ELSE J.LastFailed END AS LastFailed) F
			WHERE J.InstanceID = AA.InstanceID
			AND J.name = STUFF(AA.AlertKey,1,LEN(@AlertKeyPrefix),'')
			AND J.IsActive = 1
			AND J.enabled = 1
			AND F.LastFailed IS NOT NULL
			AND (J.LastSucceeded <= F.LastFailed OR J.LastSucceeded IS NULL)
			)
AND AA.IsResolved=0

/* Every alert of the type was checked - one that hasn't cleared still has a failing job, even if the failure isn't new */
EXEC Alert.ActiveAlerts_Resolve @AlertIDs=@Cleared, @AlertType=@Type, @UnclearedAreActive=1

/* Update the snapshot or recently failed jobs */
TRUNCATE TABLE Alert.AgentJobSnapshot
INSERT INTO Alert.AgentJobSnapshot(
	InstanceID,
	job_id,
	LastFailed,
	LastSucceeded
)
SELECT InstanceID,
	job_id,
	LastFailed,
	LastSucceeded
FROM #RecentJobs

