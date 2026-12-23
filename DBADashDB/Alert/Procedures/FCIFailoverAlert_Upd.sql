CREATE PROC Alert.FCIFailoverAlert_Upd
AS
/*
	Failover cluster instances that have moved to a different node within the evaluation period of the rule.
	A restart on the same node is covered by the Restart alert type.
	While the cause is still being collected (see dbo.FailoverClusterReason), the alert is held for up to the rule's WaitForCauseMins (default 10), so that the
	notification says why.  0 alerts straight away, with the reason known so far.
*/
SET NOCOUNT ON
DECLARE @Type VARCHAR(50)='FCIFailover';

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

/*
	Every rule with a failover in its evaluation period.  Alert.ActiveAlerts_Upd takes the highest priority one for each instance and group -
	picking one here would miss a lower priority rule with a longer evaluation period.
*/
INSERT INTO @AlertDetails(
	InstanceID,
	Priority,
	AlertKey,
	Message,
	RuleID,
	GroupID
)
SELECT	AI.InstanceID,
		R.Priority,
		R.AlertKey,
		CONCAT(	'Failed over from ',F.PreviousNode,' to ',F.NewNode,'.',
				'  SQL Server started at ' + CONVERT(VARCHAR(19),F.sqlserver_start_time_utc,120) + ' UTC.',
				'  Reason: ' + RS.Reason + '.',
				CASE WHEN F.FailoverCount > 1 THEN CONCAT('  ',F.FailoverCount,' failovers in the last ',P.EvaluationPeriodMins,' mins.') END
				),
		R.RuleID,
		R.GroupID
FROM Alert.Rules R
CROSS APPLY Alert.ApplicableInstances_Get(R.RuleID,R.ApplyToTagID,R.ApplyToInstanceID,R.AlertKey,R.ApplyToHidden) AI
JOIN dbo.Instances I ON I.InstanceID = AI.InstanceID
CROSS APPLY(SELECT ISNULL(R.EvaluationPeriodMins,60) AS EvaluationPeriodMins,
					ISNULL(TRY_CAST(JSON_VALUE(R.Details,'$.WaitForCauseMins') AS INT),10) AS WaitForCauseMins
			) PR
/* The wait has to end within the evaluation period, or there'd be no alert */
CROSS APPLY(SELECT PR.EvaluationPeriodMins,
					CASE WHEN PR.WaitForCauseMins < PR.EvaluationPeriodMins THEN PR.WaitForCauseMins ELSE PR.EvaluationPeriodMins / 2 END AS WaitForCauseMins
			) P
CROSS APPLY(SELECT TOP(1)	H.PreviousNode,
							H.NewNode,
							H.sqlserver_start_time_utc,
							H.ChangedAfter,
							H.ChangedBefore,
							COUNT(*) OVER() AS FailoverCount
			FROM dbo.FailoverClusterHistory H
			WHERE H.InstanceID = AI.InstanceID
			AND H.PreviousNode <> H.NewNode
			AND H.ChangedBefore >= DATEADD(mi,-P.EvaluationPeriodMins,SYSUTCDATETIME())
			ORDER BY H.ChangedBefore DESC
			) F
CROSS APPLY dbo.FailoverClusterReason(AI.InstanceID,F.PreviousNode,F.NewNode,F.ChangedAfter,F.ChangedBefore,F.sqlserver_start_time_utc) RS
WHERE R.Type = @Type
AND NOT (RS.IsPending = 1 AND F.ChangedBefore > DATEADD(mi,-P.WaitForCauseMins,SYSUTCDATETIME()))
AND R.IsActive = 1
AND I.IsActive = 1

EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AlertDetails,@AlertType=@Type
