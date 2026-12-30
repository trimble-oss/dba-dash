CREATE PROC Web.Access_Get
AS
SET NOCOUNT ON
/* No rows if access has never been set */
SELECT TOP(1) VersionID,
	Profiles
FROM Web.AccessVersion
ORDER BY VersionID DESC
