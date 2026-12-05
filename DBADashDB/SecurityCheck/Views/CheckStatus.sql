CREATE VIEW SecurityCheck.CheckStatus
AS
/*
	Security check results with their configuration applied - whether the check is enabled, its severity and exclusions.
	- IsEnabled, Severity, Threshold & CriticalThreshold: the instance's configuration, then the root's (InstanceID -1), then the check's default.  ConfiguredLevel says which - notes alone don't count.
	- Notes: the instance's notes on its configuration, otherwise the root's.
	- Status: 8 Disabled.  3 N/A for a result of N/A, Unknown or Manual.  A failed check is at its severity (1 Critical, 2 Warning) - critical if a finding is beyond
	  its critical threshold - unless every finding is excluded (4 OK).  Excluded findings don't count towards CriticalCount.
	Checks that are no longer used (IsActive 0) aren't included.  Order by CategorySortOrder, CheckName.
*/
SELECT R.InstanceID,
	C.CheckID,
	C.Category,
	C.CategorySortOrder,
	C.CheckName,
	C.Tier,
	CFG.IsEnabled,
	CFG.Severity,
	CFG.Threshold,
	CFG.CriticalThreshold,
	CFG.ConfiguredLevel,
	CFG.Notes,
	R.Result,
	R.ResultDetails,
	R.FindingCount,
	ISNULL(X.ExcludedCount, 0) AS ExcludedCount,
	ISNULL(X.CriticalCount, 0) AS CriticalCount,
	CASE WHEN CFG.IsEnabled = 0 THEN 8
		WHEN R.Result IN('N/A','Unknown','Manual') THEN 3
		WHEN R.Result = 'Fail' AND R.FindingCount > ISNULL(X.ExcludedCount, 0) THEN CASE WHEN X.CriticalCount > 0 THEN 1 ELSE CFG.Severity END
		ELSE 4 END AS Status
FROM SecurityCheck.Results R
JOIN SecurityCheck.ChecksInfo C ON C.CheckID = R.CheckID AND C.IsActive = 1
CROSS APPLY(SELECT CAST(COALESCE(IC.IsEnabled, RC.IsEnabled, C.IsEnabledByDefault) AS BIT) AS IsEnabled,
				CAST(COALESCE(IC.Severity, RC.Severity, C.DefaultSeverity) AS INT) AS Severity,
				CASE WHEN C.DefaultThreshold IS NOT NULL THEN COALESCE(IC.Threshold, RC.Threshold, C.DefaultThreshold) END AS Threshold,
				CASE WHEN C.DefaultThreshold IS NOT NULL THEN COALESCE(IC.CriticalThreshold, RC.CriticalThreshold, C.DefaultCriticalThreshold) END AS CriticalThreshold,
				CASE WHEN COALESCE(CAST(IC.IsEnabled AS INT), IC.Severity, IC.Threshold, IC.CriticalThreshold) IS NOT NULL THEN 'Instance'
					WHEN COALESCE(CAST(RC.IsEnabled AS INT), RC.Severity, RC.Threshold, RC.CriticalThreshold) IS NOT NULL THEN 'Root'
					ELSE 'Default' END AS ConfiguredLevel,
				COALESCE(IC.Notes, RC.Notes) AS Notes
			FROM (SELECT 1 AS One) AS One
			LEFT JOIN SecurityCheck.Config IC ON IC.InstanceID = R.InstanceID AND IC.CheckID = R.CheckID
			LEFT JOIN SecurityCheck.Config RC ON RC.InstanceID = -1 AND RC.CheckID = R.CheckID
			) CFG
OUTER APPLY(SELECT COUNT(CASE WHEN F.IsExcluded = 1 THEN 1 END) AS ExcludedCount,
				COUNT(CASE WHEN F.IsExcluded = 0 AND F.IsCritical = 1 THEN 1 END) AS CriticalCount
			FROM SecurityCheck.FindingsInfo F
			WHERE F.InstanceID = R.InstanceID
			AND F.CheckID = R.CheckID
			) X
