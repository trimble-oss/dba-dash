CREATE PROC dbo.SecurityCheckReport_Get(
	@InstanceIDs IDs READONLY,
	@IncludeCritical BIT = 1,
	@IncludeWarning BIT = 1,
	@IncludeNA BIT = 1, /* N/A, Unknown, Manual & disabled checks */
	@IncludeOK BIT = 1,
	@Framework NVARCHAR(50) = NULL /* Only the checks with a reference in this framework (SecurityCheck.Refs).  NULL or blank for all. */
)
AS
/*
	Security health check report.
	0  Instances - overall status and counts of checks by status
	1  Checks - each check's status across the instances (the worst), with what it checks and how to fix it, users' references and the root's notes
	2  Results - each check's result for each instance, with the notes on its configuration (the instance's, otherwise the root's)
	3  Findings - what failed each check (logins, databases, settings...), with exclusions.  A finding beyond the check's critical threshold is critical.
	4  References - users' references for the checks in Results, one row each (Framework blank for those without one).  ReferenceList in Checks & Results
	   is NULL: the app and scheduled reports fill it from these, in number order, with a column per framework (DBADash.Reports.SecurityReportReferences).

	Instances are evaluated first where they need it (SecurityCheck.Results_Upd).
	The status filter applies to the checks, results & findings.  A check is shown where a result for it is included, at the worst status included -
	the counts are of all its results.  Instances are always shown.  Not Azure SQL DB.
	Configure & Exclude are the text of the links to change the checks - NULL for those who can't (ManageSecurityChecks).
	@Framework limits everything to the checks mapped to a framework - the instances' status and counts too - and References to its references.
*/
SET NOCOUNT ON

IF ISNULL(IS_ROLEMEMBER('SecurityReports'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'The security health check is only available to members of the SecurityReports role', 1;
END

SET @Framework = NULLIF(LTRIM(RTRIM(@Framework)), N'')

DECLARE @CanManage BIT = CASE WHEN IS_ROLEMEMBER('ManageSecurityChecks') = 1 OR IS_ROLEMEMBER('db_owner') = 1 THEN 1 ELSE 0 END

/* An empty list is all instances to SecurityCheck.Results_Upd, but none here */
IF EXISTS(SELECT 1 FROM @InstanceIDs)
BEGIN
	EXEC SecurityCheck.Results_Upd @InstanceIDs = @InstanceIDs
END

CREATE TABLE #Status(Status INT NOT NULL PRIMARY KEY)
INSERT INTO #Status(Status)
SELECT Status
FROM (VALUES(1, @IncludeCritical),
			(2, @IncludeWarning),
			(3, @IncludeNA),
			(8, @IncludeNA),
			(4, @IncludeOK)
	) T(Status, Include)
WHERE Include = 1

SELECT I.InstanceID,
	I.InstanceDisplayName
INTO #Instances
FROM dbo.Instances I
WHERE EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = I.InstanceID)
AND I.IsActive = 1
AND ISNULL(I.EngineEdition, 0) <> 5

SELECT S.InstanceID,
	I.InstanceDisplayName,
	S.CheckID,
	S.Category,
	S.CategorySortOrder,
	S.CheckName,
	S.Tier,
	S.Status,
	S.Result,
	S.ResultDetails,
	S.FindingCount,
	S.ExcludedCount,
	S.IsEnabled,
	S.Severity,
	S.Threshold,
	S.CriticalThreshold,
	S.ConfiguredLevel,
	S.Notes
INTO #Results
FROM SecurityCheck.CheckStatus S
JOIN #Instances I ON I.InstanceID = S.InstanceID
WHERE (	@Framework IS NULL
		OR EXISTS(SELECT 1 FROM SecurityCheck.Refs REF WHERE REF.CheckID = S.CheckID AND REF.Framework = @Framework)
	)

CREATE CLUSTERED INDEX IX_Results ON #Results(InstanceID, Status)

/*
	0 - Instances.  The status & counts of the checks included (all, or the framework's), as SecurityCheck.InstanceStatus has them for all:
	the worst status of the enabled checks that could be evaluated (N/A where none could), and the failed checks' names, worst first.
*/
SELECT I.InstanceID,
	I.InstanceDisplayName,
	ISNULL(T.SecurityStatus, 3) AS SecurityStatus,
	CASE WHEN E.InstanceID IS NULL THEN N'Not evaluated yet.'
		WHEN T.CheckCount IS NULL THEN N'No checks.'
		WHEN T.CriticalCount + T.WarningCount = 0 THEN CONCAT(T.PassedCount, N' checks passed.')
		ELSE LEFT(CONCAT(CASE WHEN T.CriticalCount > 0 THEN CONCAT(T.CriticalCount, N' critical') ELSE N'' END,
					CASE WHEN T.CriticalCount > 0 AND T.WarningCount > 0 THEN N', ' ELSE N'' END,
					CASE WHEN T.WarningCount > 0 THEN CONCAT(T.WarningCount, N' warning') ELSE N'' END,
					N': ',
					STUFF((	SELECT N'; ' + R.CheckName
							FROM #Results R
							WHERE R.InstanceID = I.InstanceID
							AND R.Status IN(1, 2)
							ORDER BY R.Status, R.CategorySortOrder, R.CheckName
							FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'')), 500) END AS Summary,
	T.CriticalCount,
	T.WarningCount,
	T.PassedCount,
	T.NotCheckedCount,
	T.DisabledCount,
	CD.SnapshotDate,
	E.EvaluatedDate
FROM #Instances I
OUTER APPLY(SELECT	ISNULL(MIN(CASE WHEN R.Status IN(1, 2, 4) THEN R.Status END), 3) AS SecurityStatus,
					COUNT(*) AS CheckCount,
					COUNT(CASE WHEN R.Status = 1 THEN 1 END) AS CriticalCount,
					COUNT(CASE WHEN R.Status = 2 THEN 1 END) AS WarningCount,
					COUNT(CASE WHEN R.Status = 4 THEN 1 END) AS PassedCount,
					COUNT(CASE WHEN R.Status = 3 THEN 1 END) AS NotCheckedCount,
					COUNT(CASE WHEN R.Status = 8 THEN 1 END) AS DisabledCount
			FROM #Results R
			WHERE R.InstanceID = I.InstanceID
			HAVING COUNT(*) > 0
			) T
LEFT JOIN SecurityCheck.Evaluations E ON E.InstanceID = I.InstanceID
LEFT JOIN dbo.CollectionDates CD ON CD.InstanceID = I.InstanceID AND CD.Reference = 'SecurityConfig'
ORDER BY ISNULL(T.SecurityStatus, 3), I.InstanceDisplayName

/* 1 - Checks */
SELECT C.CheckID,
	C.Category,
	C.CheckName,
	C.Tier,
	F.Status,
	T.FailedCount,
	T.PassedCount,
	T.NotCheckedCount,
	T.DisabledCount,
	T.FindingCount,
	CAST(NULL AS NVARCHAR(MAX)) AS ReferenceList, /* Filled from References (4) */
	RC.Notes,
	C.Description,
	C.Remediation,
	C.ThresholdDescription,
	C.ItemDescription,
	CAST(CASE WHEN @CanManage = 1 THEN 'Configure' END AS NVARCHAR(20)) AS Configure
FROM SecurityCheck.ChecksInfo C
LEFT JOIN SecurityCheck.Config RC ON RC.InstanceID = -1 AND RC.CheckID = C.CheckID
CROSS APPLY(SELECT	COUNT(CASE WHEN R.Status IN(1, 2) THEN 1 END) AS FailedCount,
					COUNT(CASE WHEN R.Status = 4 THEN 1 END) AS PassedCount,
					COUNT(CASE WHEN R.Status = 3 THEN 1 END) AS NotCheckedCount,
					COUNT(CASE WHEN R.Status = 8 THEN 1 END) AS DisabledCount,
					SUM(CASE WHEN R.Status IN(1, 2) THEN R.FindingCount - R.ExcludedCount ELSE 0 END) AS FindingCount
			FROM #Results R
			WHERE R.CheckID = C.CheckID
			HAVING COUNT(*) > 0
			) T
/* Worst of the results included: failed or passed, then N/A, then disabled */
CROSS APPLY(SELECT	CASE WHEN MIN(CASE WHEN R.Status IN(1, 2, 4) THEN R.Status END) IS NOT NULL THEN MIN(CASE WHEN R.Status IN(1, 2, 4) THEN R.Status END)
						WHEN MIN(R.Status) = 3 THEN 3
						ELSE 8 END AS Status
			FROM #Results R
			JOIN #Status S ON S.Status = R.Status
			WHERE R.CheckID = C.CheckID
			HAVING COUNT(*) > 0
			) F
ORDER BY F.Status, C.CategorySortOrder, C.CheckName

/* 2 - Results */
SELECT R.InstanceID,
	R.InstanceDisplayName,
	R.CheckID,
	R.Category,
	R.CheckName,
	R.Tier,
	R.Status,
	R.Result,
	R.ResultDetails,
	R.FindingCount,
	R.ExcludedCount,
	R.IsEnabled,
	CASE R.Severity WHEN 1 THEN 'Critical' WHEN 2 THEN 'Warning' END AS Severity,
	R.Threshold,
	R.CriticalThreshold,
	C.ThresholdDescription,
	R.ConfiguredLevel,
	CAST(NULL AS NVARCHAR(MAX)) AS ReferenceList, /* Filled from References (4) */
	R.Notes,
	C.Remediation,
	CAST(CASE WHEN @CanManage = 1 THEN 'Configure' END AS NVARCHAR(20)) AS Configure
FROM #Results R
JOIN SecurityCheck.Checks C ON C.CheckID = R.CheckID
WHERE R.Status IN(SELECT Status FROM #Status)
ORDER BY R.Status, R.InstanceDisplayName, R.CategorySortOrder, R.CheckName

/* 3 - Findings */
SELECT F.InstanceID,
	R.InstanceDisplayName,
	F.CheckID,
	R.CheckName,
	T.Status,
	F.Item,
	F.DatabaseName,
	F.Details,
	F.IsExcluded,
	F.ExclusionReason,
	F.ExclusionLevel,
	F.ExclusionPattern,
	F.ExclusionID,
	CAST(CASE WHEN @CanManage = 1 THEN CASE WHEN F.IsExcluded = 1 THEN 'Exclusions' ELSE 'Exclude' END END AS NVARCHAR(20)) AS Exclude
FROM SecurityCheck.FindingsInfo F
JOIN #Results R ON R.InstanceID = F.InstanceID AND R.CheckID = F.CheckID
CROSS APPLY(SELECT CASE WHEN R.IsEnabled = 0 THEN 8
					WHEN F.IsExcluded = 1 THEN 4
					WHEN F.IsCritical = 1 THEN 1
					ELSE R.Severity END AS Status
			) T
WHERE T.Status IN(SELECT Status FROM #Status)
ORDER BY T.Status, R.InstanceDisplayName, R.CategorySortOrder, R.CheckName, F.Item

/* 4 - References */
SELECT REF.CheckID,
	REF.Framework,
	REF.Reference
FROM SecurityCheck.Refs REF
WHERE (@Framework IS NULL OR REF.Framework = @Framework)
AND EXISTS(SELECT 1 FROM #Results R WHERE R.CheckID = REF.CheckID)
ORDER BY REF.CheckID, REF.Framework, REF.Reference
