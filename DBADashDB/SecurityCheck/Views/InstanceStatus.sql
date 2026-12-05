CREATE VIEW SecurityCheck.InstanceStatus
AS
/*
	Security health check status for each instance evaluated (SecurityCheck.Results_Upd) - used for the Summary.
	- SecurityStatus: the worst status of the enabled checks that could be evaluated.  N/A (3) where none could.
	- StatusDescription: counts of failed checks and their names, worst first.
*/
SELECT T.InstanceID,
	T.SecurityStatus,
	T.CriticalCount,
	T.WarningCount,
	T.PassedCount,
	T.NotCheckedCount,
	T.DisabledCount,
	E.EvaluatedDate,
	E.DataDate,
	LEFT(CASE WHEN T.CriticalCount + T.WarningCount = 0 THEN CONCAT(T.PassedCount, N' checks passed.')
		ELSE CONCAT(CASE WHEN T.CriticalCount > 0 THEN CONCAT(T.CriticalCount, N' critical') ELSE N'' END,
					CASE WHEN T.CriticalCount > 0 AND T.WarningCount > 0 THEN N', ' ELSE N'' END,
					CASE WHEN T.WarningCount > 0 THEN CONCAT(T.WarningCount, N' warning') ELSE N'' END,
					N': ',
					STUFF((	SELECT N'; ' + S.CheckName
							FROM SecurityCheck.CheckStatus S
							WHERE S.InstanceID = T.InstanceID
							AND S.Status IN(1, 2)
							ORDER BY S.Status, S.CategorySortOrder, S.CheckName
							FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'')) END, 500) AS StatusDescription
FROM (	SELECT S.InstanceID,
			ISNULL(MIN(CASE WHEN S.Status IN(1, 2, 4) THEN S.Status END), 3) AS SecurityStatus,
			COUNT(CASE WHEN S.Status = 1 THEN 1 END) AS CriticalCount,
			COUNT(CASE WHEN S.Status = 2 THEN 1 END) AS WarningCount,
			COUNT(CASE WHEN S.Status = 4 THEN 1 END) AS PassedCount,
			COUNT(CASE WHEN S.Status = 3 THEN 1 END) AS NotCheckedCount,
			COUNT(CASE WHEN S.Status = 8 THEN 1 END) AS DisabledCount
		FROM SecurityCheck.CheckStatus S
		GROUP BY S.InstanceID
	) T
LEFT JOIN SecurityCheck.Evaluations E ON E.InstanceID = T.InstanceID
