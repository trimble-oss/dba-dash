/*
	The security health check's data: what's collected for it, the checks, their configuration and results.  Not granted to anyone - the broad
	SELECT on dbo that App and other roles have doesn't reach it.  It's read and written through the dbo.SecurityCheck* procedures, which need
	SecurityReports (or ManageSecurityChecks to make changes), and reach it via ownership chaining (both schemas are owned by dbo).
	The procedures that evaluate the checks (Results_Upd) and import the collection (SecurityConfig_Upd) are here too, so only db_owner - the
	service - can run them directly.  Other procedures run them via ownership chaining.
*/
CREATE SCHEMA SecurityCheck
    AUTHORIZATION [dbo];
