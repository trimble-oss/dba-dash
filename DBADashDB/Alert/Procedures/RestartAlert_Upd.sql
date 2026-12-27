CREATE PROC Alert.RestartAlert_Upd
AS
/*
	Instances that restarted within the evaluation period of the rule, with the cause (see dbo.RestartReason).
	While the event logs that have the cause are still to be read, the alert is held until SQL Server has been running for the rule's WaitForCauseMins (default 5),
	so that the notification says why.  0 alerts straight away.
	An alert that's already active isn't held if SQL Server restarts again, as that would resolve it.
*/
SET NOCOUNT ON
DECLARE @Type VARCHAR(50)='RESTART';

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

DECLARE @AlertDetails Alert.AlertDetails;

CREATE TABLE #Instances(
	InstanceID INT NOT NULL,
	AlertKey NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL,
	Priority INT NOT NULL,
	EvaluationPeriodMins INT NOT NULL,
	WaitForCauseMins INT NOT NULL,
	RuleID INT NOT NULL,
	GroupID INT NOT NULL DEFAULT(0),
	PRIMARY KEY(InstanceID,GroupID)
);

/* Get the Offline rules that apply to each instance, ensuring we have a single rule per instance and group. */
WITH DeDupe AS (
	SELECT I.InstanceID,
			R.AlertKey,
			R.Priority,
			R.RuleID,
			ISNULL(R.EvaluationPeriodMins,10) aS EvaluationPeriodMins,
			ISNULL(TRY_CAST(JSON_VALUE(R.Details,'$.WaitForCauseMins') AS INT),5) AS WaitForCauseMins,
			R.GroupID,
			ROW_NUMBER() OVER(PARTITION BY I.InstanceID,R.GroupID ORDER BY R.Priority, R.RuleID) rnum
	FROM Alert.Rules R
	CROSS APPLY Alert.ApplicableInstances_Get(R.RuleID,R.ApplyToTagID,R.ApplyToInstanceID,R.AlertKey,R.ApplyToHidden) I
	WHERE R.Type = @Type
	AND R.IsActive=1
)
INSERT INTO #Instances(
	InstanceID,
	AlertKey,
	Priority,
	EvaluationPeriodMins,
	WaitForCauseMins,
	RuleID,
	GroupID
)
SELECT	InstanceID,
		AlertKey,
		Priority,
		EvaluationPeriodMins,
		/* The wait has to end within the evaluation period, or there'd be no alert */
		CASE WHEN WaitForCauseMins < EvaluationPeriodMins THEN WaitForCauseMins ELSE EvaluationPeriodMins / 2 END,
		RuleID,
		GroupID
FROM DeDupe
WHERE rnum=1

INSERT INTO @AlertDetails
(
	InstanceID,
	Priority,
	AlertKey,
	Message,
	RuleID,
	GroupID
)
SELECT	T.InstanceID,
		T.Priority,
		T.AlertKey,
		CONCAT('Instance restarted within the last ', T.EvaluationPeriodMins,'mins','.  Reason: ' + RS.Reason + '.'),
		T.RuleID,
		T.GroupID
FROM dbo.Instances I
JOIN #Instances T ON I.InstanceID = T.InstanceID
CROSS APPLY(SELECT ISNULL(I.sqlserver_start_time_utc,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time)) AS StartTimeUtc) S
/* The latest restart.  There isn't one if this is a new instance that had just started */
OUTER APPLY(SELECT TOP(1)	RR.Reason,
							RR.IsPending
			FROM dbo.InstanceRestarts IR
			CROSS APPLY dbo.RestartReason(IR.InstanceID,IR.PreviousStartTimeUtc,IR.StartTimeUtc,IR.ChangedAfter,IR.ChangedBefore) RR
			WHERE IR.InstanceID = I.InstanceID
			AND IR.StartTimeUtc >= DATEADD(s,-2,S.StartTimeUtc)
			ORDER BY IR.ChangedBefore DESC
			) RS
WHERE I.IsActive=1
AND S.StartTimeUtc >= DATEADD(mi,-T.EvaluationPeriodMins,GETUTCDATE())
AND NOT (	ISNULL(RS.IsPending,0) = 1
			AND S.StartTimeUtc > DATEADD(mi,-T.WaitForCauseMins,GETUTCDATE())
			AND NOT EXISTS(	SELECT 1
							FROM Alert.ActiveAlerts AA
							WHERE AA.InstanceID = T.InstanceID
							AND AA.AlertKey = T.AlertKey
							AND AA.GroupID = T.GroupID
							AND AA.AlertType = @Type
							AND AA.IsResolved = 0
							)
			)

EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AlertDetails,@AlertType=@Type