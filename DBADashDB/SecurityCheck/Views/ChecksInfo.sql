CREATE VIEW SecurityCheck.ChecksInfo
AS
/*
	Security checks with their category.  Includes checks that are no longer used (IsActive 0).  Show them ordered by CategorySortOrder, CheckName.
*/
SELECT C.CheckID,
	C.CategoryID,
	Cat.Category,
	Cat.SortOrder AS CategorySortOrder,
	C.CheckName,
	C.Description,
	C.Remediation,
	C.DefaultSeverity,
	C.IsEnabledByDefault,
	C.IsManual,
	C.Tier,
	C.DefaultThreshold,
	C.DefaultCriticalThreshold,
	C.ThresholdDescription,
	C.Collections,
	C.ItemDescription,
	C.IsActive
FROM SecurityCheck.Checks C
JOIN SecurityCheck.Categories Cat ON Cat.CategoryID = C.CategoryID
