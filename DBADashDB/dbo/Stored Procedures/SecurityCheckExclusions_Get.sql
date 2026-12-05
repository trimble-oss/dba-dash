CREATE PROC dbo.SecurityCheckExclusions_Get(
	@InstanceID INT = NULL, /* The instance's exclusions and those for all instances.  -1 for only those for all instances.  NULL for all. */
	@CheckID INT = NULL
)
AS
/*
	Security check exclusions, with the number of current findings each one excludes.  Not those for checks that are no longer used.  ExclusionLevel: Root (all instances) or Instance.
	For a finding matched by both, the instance's exclusion is the one that excludes it.
*/
SET NOCOUNT ON

IF ISNULL(IS_ROLEMEMBER('SecurityReports'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'The security health check is only available to members of the SecurityReports role', 1;
END

SELECT E.ExclusionID,
	E.InstanceID,
	CASE WHEN E.InstanceID = -1 THEN N'{All Instances}' ELSE I.InstanceDisplayName END AS InstanceDisplayName,
	CASE WHEN E.InstanceID = -1 THEN 'Root' ELSE 'Instance' END AS ExclusionLevel,
	E.CheckID,
	C.CheckName,
	C.ItemDescription,
	E.ItemPattern,
	E.Reason,
	E.CreatedBy,
	E.CreatedDate,
	(	SELECT COUNT(*)
		FROM SecurityCheck.FindingsInfo F
		WHERE F.CheckID = E.CheckID
		AND (E.InstanceID = -1 OR F.InstanceID = E.InstanceID)
		AND F.ExclusionID = E.ExclusionID
	) AS ExcludedFindingCount
FROM SecurityCheck.Exclusions E
JOIN SecurityCheck.ChecksInfo C ON C.CheckID = E.CheckID AND C.IsActive = 1
LEFT JOIN dbo.Instances I ON I.InstanceID = E.InstanceID
WHERE (@InstanceID IS NULL OR E.InstanceID IN(@InstanceID, -1))
AND (@CheckID IS NULL OR E.CheckID = @CheckID)
ORDER BY C.CategorySortOrder, C.CheckName, E.InstanceID, E.ItemPattern
