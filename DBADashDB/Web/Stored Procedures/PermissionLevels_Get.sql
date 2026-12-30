CREATE PROC Web.PermissionLevels_Get
AS
SET NOCOUNT ON
/*	The database users the caller can run queries as, which are the permission levels it can give people.  Only users without a login: anything
	else is someone's own access. */
SELECT P.name AS DatabaseUser
FROM sys.database_principals P
WHERE P.type = 'S'
AND P.authentication_type = 0
AND P.principal_id > 4 /* dbo, guest, INFORMATION_SCHEMA and sys */
AND HAS_PERMS_BY_NAME(QUOTENAME(P.name),'USER','IMPERSONATE') = 1
ORDER BY P.name
