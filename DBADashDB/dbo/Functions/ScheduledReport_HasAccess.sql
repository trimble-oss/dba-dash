CREATE FUNCTION dbo.ScheduledReport_HasAccess(
	@SchemaName NVARCHAR(128),
	@ProcedureName NVARCHAR(128)
)
RETURNS BIT
AS
/*
	If the current user can open the report in the app: they can execute its procedure, and they're in the role the report is limited to, if any.
	The role is set in the GUI's code for system reports - keep the list here the same - and in the report's metadata for user reports.
*/
BEGIN
	DECLARE @QualifiedName NVARCHAR(517) = QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@ProcedureName)
	IF @QualifiedName IS NULL OR OBJECT_ID(@QualifiedName,'P') IS NULL OR ISNULL(HAS_PERMS_BY_NAME(@QualifiedName,'OBJECT','EXECUTE'),0) = 0
		RETURN 0

	DECLARE @Role NVARCHAR(128)
	IF @SchemaName = 'dbo'
		SET @Role = CASE	WHEN @ProcedureName IN ('SQLLoginPasswordAge_Get','ServerRoleMembers_Get') THEN 'SecurityReports'
							WHEN @ProcedureName = 'FlushPlanLog_Get' THEN 'AllowPlanForcing'
							WHEN @ProcedureName = 'KillSessionLog_Get' THEN 'AllowKillSession'
							WHEN @ProcedureName = 'UserActionLog_Get' THEN 'AllowScheduleChanges'
					END
	ELSE
		SELECT @Role = CASE WHEN ISJSON(MetaData) = 1 THEN JSON_VALUE(MetaData,'$.ReportVisibilityRole') END
		FROM dbo.CustomReport
		WHERE SchemaName = @SchemaName
		AND ProcedureName = @ProcedureName
		AND Type = 'CustomReport'

	RETURN CASE WHEN @Role IS NULL OR @Role = 'public' OR IS_ROLEMEMBER(@Role) = 1 OR IS_ROLEMEMBER('db_owner') = 1 THEN 1 ELSE 0 END
END
