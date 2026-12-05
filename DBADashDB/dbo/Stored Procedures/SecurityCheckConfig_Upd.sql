CREATE PROC dbo.SecurityCheckConfig_Upd(
	@InstanceID INT, /* -1 for the root (all instances) */
	@CheckID INT,
	@IsEnabled BIT = NULL, /* NULL to inherit */
	@Severity TINYINT = NULL, /* 1 Critical, 2 Warning.  NULL to inherit */
	@Threshold INT = NULL, /* NULL to inherit */
	@Notes NVARCHAR(1000) = NULL,
	@CriticalThreshold INT = NULL /* Findings beyond it are critical.  NULL to inherit */
)
AS
/*
	Configures a security check at the root or for an instance, replacing what was configured.  All NULL removes the configuration, inheriting all of it.
	Thresholds are applied when the checks are evaluated, so changing one clears the evaluation of the instances it applies to.
	Returns who updated the configuration and when - no rows if it was removed.
*/
SET NOCOUNT ON
SET XACT_ABORT ON

IF ISNULL(IS_ROLEMEMBER('ManageSecurityChecks'), 0) = 0 AND ISNULL(IS_ROLEMEMBER('db_owner'), 0) = 0
BEGIN;
	THROW 50000, 'Changing the security health check needs the ManageSecurityChecks role', 1;
END

IF NOT EXISTS(SELECT 1 FROM SecurityCheck.Checks WHERE CheckID = @CheckID AND IsActive = 1)
BEGIN;
	THROW 50000, 'Security check not found', 1;
END

IF @InstanceID <> -1 AND NOT EXISTS(SELECT 1 FROM dbo.Instances WHERE InstanceID = @InstanceID)
BEGIN;
	THROW 50000, 'Instance not found', 1;
END

IF @Severity NOT IN(1, 2)
BEGIN;
	THROW 50000, 'Severity must be 1 (Critical) or 2 (Warning)', 1;
END

/* Ignored for a check without a threshold */
IF NOT EXISTS(SELECT 1 FROM SecurityCheck.Checks WHERE CheckID = @CheckID AND DefaultThreshold IS NOT NULL)
BEGIN
	SET @Threshold = NULL
	SET @CriticalThreshold = NULL
END

/* Check 38 subtracts its thresholds in days from today - a value beyond that range would stop the evaluation working */
IF @Threshold NOT BETWEEN 0 AND 36500 OR @CriticalThreshold NOT BETWEEN 0 AND 36500
BEGIN;
	THROW 50000, 'Thresholds must be from 0 to 36,500', 1;
END

SET @Notes = NULLIF(LTRIM(RTRIM(@Notes)), N'')

DECLARE @OldThreshold INT, @OldCriticalThreshold INT

BEGIN TRAN

SELECT @OldThreshold = Threshold,
	@OldCriticalThreshold = CriticalThreshold
FROM SecurityCheck.Config WITH(UPDLOCK, HOLDLOCK)
WHERE InstanceID = @InstanceID
AND CheckID = @CheckID

DELETE SecurityCheck.Config
WHERE InstanceID = @InstanceID
AND CheckID = @CheckID

IF @IsEnabled IS NOT NULL OR @Severity IS NOT NULL OR @Threshold IS NOT NULL OR @CriticalThreshold IS NOT NULL OR @Notes IS NOT NULL
BEGIN
	INSERT INTO SecurityCheck.Config(InstanceID, CheckID, IsEnabled, Severity, Threshold, CriticalThreshold, Notes)
	VALUES(@InstanceID, @CheckID, @IsEnabled, @Severity, @Threshold, @CriticalThreshold, @Notes)
END

IF EXISTS(SELECT @OldThreshold, @OldCriticalThreshold EXCEPT SELECT @Threshold, @CriticalThreshold)
BEGIN
	DELETE SecurityCheck.Evaluations
	WHERE InstanceID = @InstanceID
	OR @InstanceID = -1
END

COMMIT

SELECT UpdatedBy, UpdatedDate
FROM SecurityCheck.Config
WHERE InstanceID = @InstanceID
AND CheckID = @CheckID
