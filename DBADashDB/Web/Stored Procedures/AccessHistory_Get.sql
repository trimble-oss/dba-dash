CREATE PROC Web.AccessHistory_Get(
	@Top INT=50
)
AS
SET NOCOUNT ON
SELECT TOP(@Top) VersionID,
	Change,
	ChangedBy,
	ChangedDate
FROM Web.AccessVersion
ORDER BY VersionID DESC
