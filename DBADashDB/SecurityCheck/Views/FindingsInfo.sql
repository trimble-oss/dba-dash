CREATE VIEW SecurityCheck.FindingsInfo
AS
/*
	Security check findings, with the exclusion that applies to each (an instance's own before one for all instances).
	Item is matched against the exclusion's ItemPattern with LIKE.
*/
SELECT F.InstanceID,
	F.CheckID,
	F.Item,
	F.DatabaseName,
	F.Details,
	F.IsCritical,
	CAST(CASE WHEN E.ExclusionID IS NULL THEN 0 ELSE 1 END AS BIT) AS IsExcluded,
	E.ExclusionID,
	E.ItemPattern AS ExclusionPattern,
	E.Reason AS ExclusionReason,
	CASE WHEN E.InstanceID = -1 THEN 'Root' WHEN E.InstanceID IS NOT NULL THEN 'Instance' END AS ExclusionLevel
FROM SecurityCheck.Findings F
OUTER APPLY(SELECT TOP(1) E.ExclusionID,
						E.InstanceID,
						E.ItemPattern,
						E.Reason
			FROM SecurityCheck.Exclusions E
			WHERE E.CheckID = F.CheckID
			AND E.InstanceID IN(F.InstanceID, -1)
			AND F.Item LIKE E.ItemPattern
			ORDER BY E.InstanceID DESC, E.ExclusionID
			) E
