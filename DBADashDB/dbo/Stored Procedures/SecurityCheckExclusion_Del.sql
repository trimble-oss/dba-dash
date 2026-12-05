CREATE PROC dbo.SecurityCheckExclusion_Del(
	@ExclusionID INT
)
AS
SET NOCOUNT ON

IF ISNULL(IS_ROLEMEMBER('ManageSecurityChecks'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'Changing the security health check needs the ManageSecurityChecks role', 1;
END

DELETE SecurityCheck.Exclusions
WHERE ExclusionID = @ExclusionID
