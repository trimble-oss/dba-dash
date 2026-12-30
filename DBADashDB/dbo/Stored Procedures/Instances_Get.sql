CREATE PROC dbo.Instances_Get(	
	@TagIDs VARCHAR(MAX)=NULL,
	@IsActive BIT=1,
	@IsAzure BIT=NULL,
	@SearchString NVARCHAR(128)=NULL,
	@GroupByTag NVARCHAR(50)=NULL,
	@ConnectionID NVARCHAR(128)=NULL,
	@Debug BIT =0,
	/* Further levels of grouping within @GroupByTag.  e.g. Group by Role, then Region.  Added last to keep the position of existing parameters. */
	@GroupByTag2 NVARCHAR(50)=NULL,
	@GroupByTag3 NVARCHAR(50)=NULL
)
AS
/* A level of grouping only applies when the level above it does */
IF @GroupByTag IS NULL SET @GroupByTag2 = NULL
IF @GroupByTag2 IS NULL SET @GroupByTag3 = NULL

DECLARE @SQL NVARCHAR(MAX)
/* Start with NVARCHAR(MAX).  Otherwise the concatenation is truncated at 4000 characters, even though @SQL is NVARCHAR(MAX) */
SET @SQL = CAST(N'' AS NVARCHAR(MAX)) + N'
SELECT  I.InstanceID,
	I.ConnectionID,
	I.Instance,
	CASE WHEN I.EngineEdition = 5 THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsAzure,
	D.DatabaseID AS AzureDatabaseID,
	D.name AS AzureDBName,
	I.IsActive,
	I.EngineEdition,
	I.InstanceDisplayName,
	I.InstanceGroupName,
	I.ShowInSummary,
	~I.ShowInSummary AS IsHidden,
	' + CASE WHEN @GroupByTag IS NULL THEN 'CAST(NULL AS NVARCHAR(128)) as TagGroup' ELSE 'ISNULL(T.TagValue,''[N/A]'') AS TagGroup' END + ',
	' + CASE WHEN @GroupByTag2 IS NULL THEN 'CAST(NULL AS NVARCHAR(128)) as TagGroup2' ELSE 'ISNULL(T2.TagValue,''[N/A]'') AS TagGroup2' END + ',
	' + CASE WHEN @GroupByTag3 IS NULL THEN 'CAST(NULL AS NVARCHAR(128)) as TagGroup3' ELSE 'ISNULL(T3.TagValue,''[N/A]'') AS TagGroup3' END + ',
	SO.elastic_pool_name,
	I.CollectAgentID,
	I.ImportAgentID,
	IA.MessagingEnabled & CA.MessagingEnabled AS MessagingEnabled,
	I.ProductVersion,
	CASE WHEN M.InstanceID IS NULL THEN CAST(0 AS BIT) ELSE CAST(1 AS BIT) END AS HasInstanceMetadata,
	FIRST_VALUE(CASE WHEN D.name = ''master'' THEN D.InstanceID ELSE NULL END) OVER(PARTITION BY Instance ORDER BY CASE WHEN D.name = ''master'' THEN 0 ELSE 1 END) AS MasterInstanceID,
	CASE WHEN EXISTS(SELECT 1 FROM dbo.ResourceGovernorWorkloadGroups WG WHERE WG.InstanceID = I.InstanceID) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasResourceGovernorWorkloadGroups,
	/* Latch stats collection is off by default.  Reporting is shown where it is switched on, or where there is still data from when it was. */
	CASE WHEN EXISTS(SELECT 1 FROM dbo.ScheduleInfo SI WHERE SI.InstanceID = I.InstanceID AND SI.Reference = ''LatchStats'' AND SI.IsEnabled = 1)
			OR EXISTS(SELECT 1 FROM dbo.LatchStatsCollection_60MIN LS WHERE LS.InstanceID = I.InstanceID)
		THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasLatchStats,
	/* Spinlock stats collection is also off by default - same rule as above. */
	CASE WHEN EXISTS(SELECT 1 FROM dbo.ScheduleInfo SI WHERE SI.InstanceID = I.InstanceID AND SI.Reference = ''SpinlockStats'' AND SI.IsEnabled = 1)
			OR EXISTS(SELECT 1 FROM dbo.SpinlockStatsCollection_60MIN SS WHERE SS.InstanceID = I.InstanceID)
		THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasSpinlockStats,
	/* Service Broker collection is off by default.  Reporting is shown where it is switched on, or where there is still data from when it was. */
	CASE WHEN EXISTS(SELECT 1 FROM dbo.ScheduleInfo SI WHERE SI.InstanceID = I.InstanceID AND SI.Reference = ''ServiceBroker'' AND SI.IsEnabled = 1)
			OR EXISTS(SELECT 1 FROM dbo.CollectionDates SBCD WHERE SBCD.InstanceID = I.InstanceID AND SBCD.Reference = ''ServiceBroker'')
		THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasServiceBroker,
	/* Failover cluster instances */
	CASE WHEN EXISTS(SELECT 1 FROM dbo.FailoverCluster FC WHERE FC.InstanceID = I.InstanceID) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasFailoverCluster,
	/* The job database of an elastic job agent - elastic jobs have been collected from it */
	CASE WHEN EXISTS(SELECT 1 FROM dbo.ElasticJobs EJ WHERE EJ.InstanceID = I.InstanceID)
			OR EXISTS(SELECT 1 FROM dbo.CollectionDates EJCD WHERE EJCD.InstanceID = I.InstanceID AND EJCD.Reference = ''ElasticJobs'')
		THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS HasElasticJobs,
	I.UTCOffset,
	I.IsReadOnlyReplica,
	Paused.CollectionsPausedUntil
FROM dbo.InstancesMatchingTags(@TagIDs) I
/* Read from dbo.Instances rather than the SELECT * function, which only exposes the columns it was created with */
OUTER APPLY(SELECT CASE WHEN P.CollectionsPausedUntil > SYSUTCDATETIME() THEN P.CollectionsPausedUntil END AS CollectionsPausedUntil
			FROM dbo.Instances P
			WHERE P.InstanceID = I.InstanceID) Paused
LEFT JOIN dbo.Databases D ON D.InstanceID = I.InstanceID AND I.EngineEdition = 5 AND D.IsActive=1
LEFT JOIN dbo.AzureDBServiceObjectives SO ON I.InstanceID = SO.InstanceID
LEFT JOIN dbo.DBADashAgent IA ON I.ImportAgentID = IA.DBADashAgentID
LEFT JOIN dbo.DBADashAgent CA ON I.CollectAgentID = CA.DBADashAgentID
LEFT JOIN dbo.InstanceMetadata M ON I.InstanceID = M.InstanceID
' + CASE WHEN @GroupByTag IS NULL THEN '' ELSE 'OUTER APPLY dbo.TagValue(I.InstanceID,@GroupByTag,I.EngineEdition) T' END + '
' + CASE WHEN @GroupByTag2 IS NULL THEN '' ELSE 'OUTER APPLY dbo.TagValue(I.InstanceID,@GroupByTag2,I.EngineEdition) T2' END + '
' + CASE WHEN @GroupByTag3 IS NULL THEN '' ELSE 'OUTER APPLY dbo.TagValue(I.InstanceID,@GroupByTag3,I.EngineEdition) T3' END + '
WHERE (D.InstanceID IS NOT NULL OR I.EngineEdition <> 5 OR I.EngineEdition IS NULL)
' + CASE WHEN @IsActive IS NULL THEN '' ELSE 'AND I.IsActive=@IsActive' END + '
' + CASE WHEN @IsAzure=1 THEN 'AND I.EngineEdition = 5' WHEN @IsAzure=0 THEN 'AND I.EngineEdition <> 5' ELSE '' END + '
' + CASE WHEN @SearchString IS NULL THEN '' ELSE 'AND (I.ConnectionID LIKE @SearchString OR I.Alias LIKE @SearchString OR I.Instance LIKE @SearchString)' END + '
' + CASE WHEN @ConnectionID IS NULL THEN '' ELSE 'AND I.ConnectionID = @ConnectionID' END + '
ORDER BY TagGroup,TagGroup2,TagGroup3,I.InstanceDisplayName'

IF @Debug=1
BEGIN
	EXEC dbo.PrintMax @SQL
END

EXEC sp_executesql @SQL,N'@TagIDs VARCHAR(MAX),@IsActive BIT,@SearchString NVARCHAR(128),@GroupByTag NVARCHAR(50),@GroupByTag2 NVARCHAR(50),@GroupByTag3 NVARCHAR(50),@ConnectionID NVARCHAR(128)',@TagIDs,@IsActive,@SearchString,@GroupByTag,@GroupByTag2,@GroupByTag3,@ConnectionID

