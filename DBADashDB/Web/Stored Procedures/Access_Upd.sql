CREATE PROC Web.Access_Upd(
	@Profiles NVARCHAR(MAX), /* JSON: all of the profiles, in order */
	@Change NVARCHAR(1000),
	@ChangedBy NVARCHAR(256),
	@BasedOnVersionID INT /* The version that was changed.  0 if there wasn't one */
)
AS
SET NOCOUNT ON
SET XACT_ABORT ON

BEGIN TRAN
/* Held until the end, so that two changes made at once can't both be based on the same version */
DECLARE @CurrentVersionID INT = (SELECT ISNULL(MAX(VersionID),0) FROM Web.AccessVersion WITH(TABLOCKX,HOLDLOCK))
IF @CurrentVersionID <> @BasedOnVersionID
BEGIN
	ROLLBACK;
	THROW 50000,'Someone else has changed access since you opened this page.  Refresh it, and make your change again.',1;
END

INSERT INTO Web.AccessVersion(Profiles,Change,ChangedBy)
VALUES(@Profiles,@Change,@ChangedBy)

DECLARE @VersionID INT = SCOPE_IDENTITY()

INSERT INTO dbo.UserActionLog(user_name,action_type,details,status)
SELECT @ChangedBy,
	'WebAccess',
	(SELECT @VersionID AS VersionID, @Change AS Change FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
	'SUCCESS'
COMMIT

SELECT @VersionID AS VersionID
