CREATE PROC AI.IndexFindings_Get(
    @MaxRows INT = 200,
    @InstanceFilter NVARCHAR(256) = NULL,
    /* Not used: the findings are what the latest index collections show, not a window - taken for the tool convention */
    @HoursBack INT = NULL
)
AS
/*
    The Index Findings report for the active instances whose names start with @InstanceFilter - see dbo.IndexFindings_Get.
    Two results: how many of each finding there are in all; then the findings, most important first, the first @MaxRows
    of them.
*/
SET NOCOUNT ON;

DECLARE @InstanceIDs dbo.IDs;

INSERT INTO @InstanceIDs (ID)
SELECT I.InstanceID
FROM dbo.Instances I
WHERE I.IsActive = 1
AND (@InstanceFilter IS NULL OR I.InstanceDisplayName LIKE @InstanceFilter + '%');

EXEC dbo.IndexFindings_Get @InstanceIDs = @InstanceIDs, @Top = @MaxRows;
