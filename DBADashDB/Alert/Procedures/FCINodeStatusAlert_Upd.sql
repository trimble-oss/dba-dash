CREATE PROC Alert.FCINodeStatusAlert_Upd
AS
/*
	Failover cluster instances with a node that is down, paused or joining the cluster.
	The priority is the one from the rule where the status is critical - a node is down and there is no other to fail over to - and the
	next one down otherwise (41 is the lowest there is).  See dbo.FailoverClusterInfo.  A cluster with a single node is a warning there, but not something to alert on.
*/
SET NOCOUNT ON
DECLARE @Type VARCHAR(50)='FCINodeStatus';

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

INSERT INTO @AlertDetails(
	InstanceID,
	Priority,
	AlertKey,
	Message,
	RuleID,
	GroupID
)
SELECT	FC.InstanceID,
		CASE WHEN FC.Status = 1 OR R.Priority >= 41 THEN R.Priority ELSE R.Priority + 1 END,
		R.AlertKey,
		CONCAT(FC.StatusDescription,'.  Instance is running on ',FC.OwnerNode,'.'),
		R.RuleID,
		R.GroupID
FROM Alert.Rules R
CROSS APPLY Alert.ApplicableInstances_Get(R.RuleID,R.ApplyToTagID,R.ApplyToInstanceID,R.AlertKey,R.ApplyToHidden) AI
JOIN dbo.FailoverClusterInfo FC ON FC.InstanceID = AI.InstanceID
WHERE R.Type = @Type
AND R.IsActive = 1
AND FC.NotUpNodeCount > 0

EXEC Alert.ActiveAlerts_Upd @AlertDetails=@AlertDetails,@AlertType=@Type
