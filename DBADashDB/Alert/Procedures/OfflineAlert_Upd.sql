CREATE PROC Alert.OfflineAlert_Upd
AS
/*
	Instances that have been offline for the evaluation period of the rule.
	When the DBA Dash service restarts, or another agent takes over, an incident is closed and a new one starts at the same time (see dbo.OfflineInstances_Add).
	It's still the same outage, so it's counted from when it first went offline.  Otherwise the alert would be resolved, then raised again.
*/
SET NOCOUNT ON
DECLARE @Type VARCHAR(50)='OFFLINE';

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
			ISNULL(R.EvaluationPeriodMins,0) AS EvaluationPeriodMins,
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
	RuleID,
	GroupID
)
SELECT	InstanceID,
		AlertKey,
		Priority,
		EvaluationPeriodMins,
		RuleID,
		GroupID
FROM DeDupe
WHERE rnum=1

CREATE TABLE #Offline(
	InstanceID INT NOT NULL PRIMARY KEY,
	OfflineSince DATETIME2 NOT NULL
);

WITH Incidents AS (
	SELECT	OI.InstanceID,
			OI.FirstFail
	FROM dbo.OfflineInstances OI
	WHERE OI.IsCurrent=1
	AND EXISTS(SELECT 1 FROM #Instances I WHERE I.InstanceID = OI.InstanceID)
	UNION ALL
	/* The incident it continued from.  Not if there was a long gap, as it could have been online in between */
	SELECT	P.InstanceID,
			P.FirstFail
	FROM Incidents C
	JOIN dbo.OfflineInstances P ON P.InstanceID = C.InstanceID
								AND P.ClosedDate = C.FirstFail
								AND P.FirstFail < C.FirstFail
								AND P.LastFail >= DATEADD(mi,-15,C.FirstFail)
)
INSERT INTO #Offline(
	InstanceID,
	OfflineSince
)
SELECT	InstanceID,
		MIN(FirstFail)
FROM Incidents
GROUP BY InstanceID
OPTION(MAXRECURSION 0) /* FirstFail is earlier each time, so it ends */

INSERT INTO @AlertDetails
(
	InstanceID,
	Priority,
	AlertKey,
	Message,
	RuleID,
	GroupID
)
SELECT	OI.InstanceID,
		I.Priority,
		I.AlertKey,
		IIF(I.EvaluationPeriodMins>0,CONCAT('Instance has been offline for more than ',I.EvaluationPeriodMins,'mins'),'Instance is offline'),
		I.RuleID,
		I.GroupID
FROM #Offline OI
JOIN #Instances I ON OI.InstanceID = I.InstanceID
/* Optionally wait for the instance to be offline for a period of time before alerting to avoid alerts for short blips */
WHERE OI.OfflineSince <= DATEADD(mi,-I.EvaluationPeriodMins,SYSUTCDATETIME())

EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AlertDetails,@AlertType=@Type