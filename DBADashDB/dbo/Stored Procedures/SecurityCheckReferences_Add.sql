CREATE PROC dbo.SecurityCheckReferences_Add(
	@References dbo.SecurityCheckReferenceList READONLY,
	@ReplaceFrameworks BIT = 0 /* Delete the existing references for the frameworks in @References first - to load a framework's mapping again */
)
AS
/*
	Adds users' references for the security checks.  References that already exist are skipped.  Nothing is added if a check isn't found or a
	reference is blank.  Returns the number added and deleted.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

IF ISNULL(IS_ROLEMEMBER('ManageSecurityChecks'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'Changing the security health check needs the ManageSecurityChecks role', 1;
END

DECLARE @Refs TABLE(CheckID INT NOT NULL, Framework NVARCHAR(50) NOT NULL, Reference NVARCHAR(100) NOT NULL, PRIMARY KEY(CheckID, Framework, Reference))
INSERT INTO @Refs(CheckID, Framework, Reference)
SELECT DISTINCT CheckID, LTRIM(RTRIM(Framework)), LTRIM(RTRIM(Reference))
FROM @References

IF EXISTS(SELECT 1 FROM @Refs WHERE Reference = N'')
BEGIN;
	THROW 50000, 'A reference is blank', 1;
END

DECLARE @Unknown NVARCHAR(400) = STUFF((	SELECT DISTINCT N', ' + CAST(R.CheckID AS NVARCHAR(20))
											FROM @Refs R
											WHERE NOT EXISTS(SELECT 1 FROM SecurityCheck.Checks C WHERE C.CheckID = R.CheckID AND C.IsActive = 1)
											FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(400)'), 1, 2, N'')
IF @Unknown IS NOT NULL
BEGIN
	DECLARE @Message NVARCHAR(500) = N'Security check not found: ' + @Unknown;
	THROW 50000, @Message, 1;
END

DECLARE @Deleted INT = 0

BEGIN TRAN

IF @ReplaceFrameworks = 1
BEGIN
	DELETE SR
	FROM SecurityCheck.Refs SR
	WHERE SR.Framework IN(SELECT Framework FROM @Refs)

	SET @Deleted = @@ROWCOUNT
END

INSERT INTO SecurityCheck.Refs(CheckID, Framework, Reference)
SELECT R.CheckID, R.Framework, R.Reference
FROM @Refs R
WHERE NOT EXISTS(	SELECT 1
					FROM SecurityCheck.Refs SR WITH(UPDLOCK, HOLDLOCK)
					WHERE SR.CheckID = R.CheckID
					AND SR.Framework = R.Framework
					AND SR.Reference = R.Reference
				)

DECLARE @Added INT = @@ROWCOUNT

COMMIT

SELECT @Added AS Added, @Deleted AS Deleted
