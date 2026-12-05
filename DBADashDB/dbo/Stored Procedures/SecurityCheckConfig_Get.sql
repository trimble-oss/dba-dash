CREATE PROC dbo.SecurityCheckConfig_Get(
	@InstanceID INT = -1 /* -1 for the root (all instances) */
)
AS
/*
	Security check configuration at the root or for an instance - one row per check.
	Instance*: configured for the instance (NULL inherits).  Root*: configured at the root (NULL inherits the default).  Default*: the check's default.
	For the root, the Instance* columns are NULL.  Effective* is what applies.  UpdatedBy/UpdatedDate: when this level's configuration was last changed.
	Checks that are no longer used (IsActive 0) aren't included.
	A second result set has the checks' references (SecurityCheck.Refs), one row each - the app shows them in number order (DBADash.Reports.SecurityReportReferences).
*/
SET NOCOUNT ON

IF ISNULL(IS_ROLEMEMBER('SecurityReports'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'The security health check is only available to members of the SecurityReports role', 1;
END

SELECT C.CheckID,
	C.Category,
	C.CheckName,
	C.Tier,
	C.IsManual,
	C.Description,
	C.ThresholdDescription,
	C.ItemDescription,
	CAST(CASE WHEN C.DefaultThreshold IS NULL THEN 0 ELSE 1 END AS BIT) AS HasThreshold,
	IC.IsEnabled AS InstanceIsEnabled,
	IC.Severity AS InstanceSeverity,
	IC.Threshold AS InstanceThreshold,
	IC.CriticalThreshold AS InstanceCriticalThreshold,
	RC.IsEnabled AS RootIsEnabled,
	RC.Severity AS RootSeverity,
	RC.Threshold AS RootThreshold,
	RC.CriticalThreshold AS RootCriticalThreshold,
	C.IsEnabledByDefault AS DefaultIsEnabled,
	C.DefaultSeverity,
	C.DefaultThreshold,
	C.DefaultCriticalThreshold,
	CAST(COALESCE(IC.IsEnabled, RC.IsEnabled, C.IsEnabledByDefault) AS BIT) AS EffectiveIsEnabled,
	COALESCE(IC.Severity, RC.Severity, C.DefaultSeverity) AS EffectiveSeverity,
	CASE WHEN C.DefaultThreshold IS NOT NULL THEN COALESCE(IC.Threshold, RC.Threshold, C.DefaultThreshold) END AS EffectiveThreshold,
	CASE WHEN C.DefaultThreshold IS NOT NULL THEN COALESCE(IC.CriticalThreshold, RC.CriticalThreshold, C.DefaultCriticalThreshold) END AS EffectiveCriticalThreshold,
	IC.Notes AS InstanceNotes,
	RC.Notes AS RootNotes,
	CASE WHEN @InstanceID = -1 THEN RC.UpdatedBy ELSE IC.UpdatedBy END AS UpdatedBy,
	CASE WHEN @InstanceID = -1 THEN RC.UpdatedDate ELSE IC.UpdatedDate END AS UpdatedDate
FROM SecurityCheck.ChecksInfo C
LEFT JOIN SecurityCheck.Config IC ON IC.InstanceID = @InstanceID AND IC.CheckID = C.CheckID AND @InstanceID <> -1
LEFT JOIN SecurityCheck.Config RC ON RC.InstanceID = -1 AND RC.CheckID = C.CheckID
WHERE C.IsActive = 1
ORDER BY C.CategorySortOrder, C.CheckName

SELECT R.CheckID,
	R.Framework,
	R.Reference
FROM SecurityCheck.Refs R
JOIN SecurityCheck.Checks C ON C.CheckID = R.CheckID AND C.IsActive = 1
ORDER BY R.CheckID, R.Framework, R.Reference
