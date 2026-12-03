CREATE PROC dbo.DailyReport_ReportLayout_Upd(
	@ReportSchemaName NVARCHAR(128),
	@ReportProcedureName NVARCHAR(128),
	@ReportLayout NVARCHAR(MAX)
)
AS
/*	Called when a custom report is changed in the app, so the scheduled emails of it look the same */
SET NOCOUNT ON
IF ISNULL(ISJSON(@ReportLayout),0) = 0
	THROW 50000, 'The report layout is not valid JSON.', 1;
IF dbo.ScheduledReport_HasAccess(@ReportSchemaName,@ReportProcedureName) = 0
	THROW 50000, 'The report does not exist or you do not have access to it.', 1;

UPDATE dbo.DailyReport
SET ReportLayout = @ReportLayout
WHERE ReportType = 2
AND ReportSchemaName = @ReportSchemaName
AND ReportProcedureName = @ReportProcedureName
