CREATE PROC dbo.SecurityCheckExclusion_Add(
	@InstanceID INT, /* -1 for all instances */
	@CheckID INT,
	@ItemPattern NVARCHAR(400), /* Matched against the finding's Item with LIKE */
	@Reason NVARCHAR(1000) = NULL
)
AS
/*
	Excludes findings of a security check - an approved sysadmin, a database that needs TRUSTWORTHY...
	Updates the reason where the exclusion already exists.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

IF ISNULL(IS_ROLEMEMBER('ManageSecurityChecks'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'Changing the security health check needs the ManageSecurityChecks role', 1;
END

IF NULLIF(@ItemPattern, N'') IS NULL
BEGIN;
	THROW 50000, 'An item pattern is required', 1;
END

IF NOT EXISTS(SELECT 1 FROM SecurityCheck.Checks WHERE CheckID = @CheckID AND IsActive = 1 AND IsManual = 0)
BEGIN;
	THROW 50000, 'Security check not found, or it''s checked by hand so has no findings to exclude', 1;
END

IF @InstanceID <> -1 AND NOT EXISTS(SELECT 1 FROM dbo.Instances WHERE InstanceID = @InstanceID)
BEGIN;
	THROW 50000, 'Instance not found', 1;
END

BEGIN TRAN

UPDATE SecurityCheck.Exclusions WITH(UPDLOCK, HOLDLOCK)
SET Reason = @Reason
WHERE InstanceID = @InstanceID
AND CheckID = @CheckID
AND ItemPattern = @ItemPattern

IF @@ROWCOUNT = 0
BEGIN
	INSERT INTO SecurityCheck.Exclusions(InstanceID, CheckID, ItemPattern, Reason)
	VALUES(@InstanceID, @CheckID, @ItemPattern, @Reason)
END

COMMIT
