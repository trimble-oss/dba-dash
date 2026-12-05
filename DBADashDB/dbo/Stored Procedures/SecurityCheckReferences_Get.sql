CREATE PROC dbo.SecurityCheckReferences_Get(
	@CheckID INT = NULL /* NULL for all */
)
AS
/*
	Users' references for the security checks - not those for checks that are no longer used.  The app sorts them in number order (DBADash.NaturalStringComparer).  Frameworks: the distinct frameworks in use, to choose from when adding more.
*/
SET NOCOUNT ON

IF ISNULL(IS_ROLEMEMBER('SecurityReports'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'The security health check is only available to members of the SecurityReports role', 1;
END

SELECT R.ReferenceID,
	R.CheckID,
	C.Category,
	C.CheckName,
	R.Framework,
	R.Reference,
	R.CreatedBy,
	R.CreatedDate
FROM SecurityCheck.Refs R
JOIN SecurityCheck.ChecksInfo C ON C.CheckID = R.CheckID AND C.IsActive = 1
WHERE (@CheckID IS NULL OR R.CheckID = @CheckID)
ORDER BY R.Framework, R.Reference, C.CategorySortOrder, C.CheckName

SELECT DISTINCT Framework
FROM SecurityCheck.Refs
WHERE Framework <> N''
ORDER BY Framework
