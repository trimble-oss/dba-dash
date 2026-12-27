CREATE PROC dbo.OfflineInstanceTimeline_Get(
	@FromDate DATETIME2,
	@ToDate DATETIME2,
	@InstanceIDs dbo.IDs READONLY
)
AS
/*
	Times instances were offline, latest first, and whether SQL Server restarted.  Dates are UTC.
	Failovers and restarts of failover cluster instances are included if they weren't detected as an outage: applications could have been affected.

	EventTime: the first connection that failed, or when SQL Server started if an outage wasn't detected.

	Result:
		(cause of the restart)	SQL Server started while it was offline.  See dbo.RestartReason and dbo.FailoverClusterReason for the causes.  For a failover cluster
								instance, also if it started up to a minute before and that hadn't been detected: it was too quick for a connection to fail until then.
		Failover				As above, on another node of the cluster, but the cause isn't known.
		Restarted				As above, but the cause isn't known.
		After a restart			SQL Server had started in the 5 minutes before, so it could have still been starting up.
		Didn't restart			SQL Server was running before and after, without a restart: a problem with the network, a login, a timeout...
		Continued				The DBA Dash service started tracking it again while it was still offline.  The next row has the rest of it.
		Still offline
		Unknown					The reason says why.

	OutageStatus:
		Detected
		Not detected			A failover or restart of a failover cluster instance, where all connections from DBA Dash worked.
		Part of an outage		Another failover or restart in an outage that has a row of its own.
*/
SET NOCOUNT ON

/* When SQL Server started, for each restart that's known about */
CREATE TABLE #Starts(
	InstanceID INT NOT NULL,
	StartTimeUtc DATETIME2(3) NOT NULL,
	PreviousStartTimeUtc DATETIME2(3) NULL,
	ChangedAfter DATETIME2(3) NULL,
	ChangedBefore DATETIME2(3) NULL,
	/* For a failover cluster instance */
	PreviousNode NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	NewNode NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
	ClusterStartTimeUtc DATETIME2(0) NULL, /* As recorded.  NULL if it wasn't known, where StartTimeUtc is when it was first seen */
	INDEX IX_Starts CLUSTERED(InstanceID,StartTimeUtc)
)

INSERT INTO #Starts(InstanceID,StartTimeUtc,PreviousStartTimeUtc,ChangedAfter,ChangedBefore,PreviousNode,NewNode,ClusterStartTimeUtc)
SELECT	H.InstanceID,
		ISNULL(H.sqlserver_start_time_utc,H.ChangedBefore),
		NULL,
		H.ChangedAfter,
		H.ChangedBefore,
		H.PreviousNode,
		H.NewNode,
		H.sqlserver_start_time_utc
FROM dbo.FailoverClusterHistory H
WHERE EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = H.InstanceID)

INSERT INTO #Starts(InstanceID,StartTimeUtc,PreviousStartTimeUtc,ChangedAfter,ChangedBefore)
SELECT	ST.InstanceID,
		ST.StartTimeUtc,
		ST.PreviousStartTimeUtc,
		ST.ChangedAfter,
		ST.ChangedBefore
FROM (	SELECT	R.InstanceID,
				R.StartTimeUtc,
				R.PreviousStartTimeUtc,
				R.ChangedAfter,
				R.ChangedBefore
		FROM dbo.InstanceRestarts R
		UNION ALL
		/* No restarts have been recorded, but it's been running since then */
		SELECT	I.InstanceID,
				ISNULL(I.sqlserver_start_time_utc,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time)),
				NULL,
				NULL,
				NULL
		FROM dbo.Instances I
		WHERE I.sqlserver_start_time IS NOT NULL
		AND I.UTCOffset IS NOT NULL
		AND NOT EXISTS(SELECT 1 FROM dbo.InstanceRestarts R WHERE R.InstanceID = I.InstanceID)
		UNION ALL
		/* The start before the first restart that was recorded */
		SELECT	FR.InstanceID,
				FR.PreviousStartTimeUtc,
				NULL,
				NULL,
				NULL
		FROM (	SELECT	R.InstanceID,
						R.PreviousStartTimeUtc,
						ROW_NUMBER() OVER(PARTITION BY R.InstanceID ORDER BY R.ChangedBefore) AS RowNum
				FROM dbo.InstanceRestarts R
				) FR
		WHERE FR.RowNum = 1
		AND FR.PreviousStartTimeUtc IS NOT NULL
		) ST
JOIN dbo.Instances I ON I.InstanceID = ST.InstanceID
WHERE EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = ST.InstanceID)
AND I.contained_availability_group_name IS NULL
/* Already have it from the failover cluster history, which has the nodes.  The same start, give or take rounding */
AND NOT EXISTS(	SELECT 1
				FROM dbo.FailoverClusterHistory H
				WHERE H.InstanceID = ST.InstanceID
				AND (	H.sqlserver_start_time_utc BETWEEN DATEADD(s,-2,ST.StartTimeUtc) AND DATEADD(s,2,ST.StartTimeUtc)
						OR (H.sqlserver_start_time_utc IS NULL AND ST.StartTimeUtc > H.ChangedAfter AND ST.StartTimeUtc <= H.ChangedBefore)
						)
				)

/* Outages, including those just outside the period: a failover in the period could go with one */
SELECT	OI.InstanceID,
		OI.FirstFail,
		OI.LastFail,
		OI.ClosedDate,
		OI.IsCurrent,
		OI.FailCount,
		OI.FirstMessageID,
		OI.LastMessageID,
		C.ClosedDate AS EndDate,
		C.IsContinued,
		S.StartTimeUtc,
		S.PreviousStartTimeUtc,
		S.ChangedAfter,
		S.ChangedBefore,
		S.PreviousNode,
		S.NewNode,
		S.ClusterStartTimeUtc,
		S.IsBefore
INTO #Outages
FROM dbo.OfflineInstances OI
/* The next time it was offline */
OUTER APPLY(SELECT MIN(N.FirstFail) AS NextFail
			FROM dbo.OfflineInstances N
			WHERE N.InstanceID = OI.InstanceID
			AND N.FirstFail > OI.FirstFail
			) NX
CROSS APPLY(SELECT	ISNULL(OI.ClosedDate,SYSUTCDATETIME()) AS ClosedDate,
					/* See dbo.OfflineInstances_Add */
					CASE WHEN NX.NextFail = OI.ClosedDate THEN 1 ELSE 0 END AS IsContinued
			) C
/*
	The start of SQL Server that goes with it: the first while it was offline, otherwise the last one in the 5 minutes before.  It goes up to when it was closed, as
	SQL Server starts after the last failed connection.  The start time is from the server's clock and the others are from the agent's, so allow for a start up to
	2 minutes after, if it had last been seen before then and wasn't offline again first.
*/
OUTER APPLY(SELECT TOP(1)	ST.StartTimeUtc,
							ST.PreviousStartTimeUtc,
							ST.ChangedAfter,
							ST.ChangedBefore,
							ST.PreviousNode,
							ST.NewNode,
							ST.ClusterStartTimeUtc,
							CASE WHEN ST.StartTimeUtc < OI.FirstFail THEN 1 ELSE 0 END AS IsBefore
			FROM #Starts ST
			WHERE ST.InstanceID = OI.InstanceID
			AND ST.StartTimeUtc >= DATEADD(mi,-5,OI.FirstFail)
			AND (	ST.StartTimeUtc <= C.ClosedDate
					OR (C.IsContinued = 0
						AND ST.StartTimeUtc <= DATEADD(mi,2,C.ClosedDate)
						AND ST.ChangedAfter <= C.ClosedDate
						AND (NX.NextFail > ST.StartTimeUtc OR NX.NextFail IS NULL)
						)
					)
			ORDER BY	CASE WHEN ST.StartTimeUtc < OI.FirstFail THEN 1 ELSE 0 END,
						ABS(DATEDIFF_BIG(ms,OI.FirstFail,ST.StartTimeUtc))
			) S
WHERE OI.FirstFail < DATEADD(mi,10,@ToDate)
AND C.ClosedDate >= DATEADD(mi,-10,@FromDate)
AND EXISTS(	SELECT 1
			FROM @InstanceIDs T
			WHERE T.ID = OI.InstanceID
			)

SELECT	E.InstanceID,
		I.InstanceDisplayName,
		E.EventTime,
		E.OutageStatus,
		E.FirstFail,
		E.LastFail,
		E.ClosedDate,
		HD.HumanDuration AS Duration,
		E.FailCount,
		RES.Result,
		CASE	WHEN RES.Result = 'Failover' THEN 2
				WHEN E.StartTimeUtc IS NOT NULL THEN ISNULL(RR.CauseStatus,3)
				WHEN RES.Result = 'Still offline' THEN 1
				ELSE 3 END AS ResultStatus,
		CASE	WHEN E.NewNode <> E.PreviousNode THEN E.PreviousNode + N' ' + NCHAR(8594) + N' ' + E.NewNode
				WHEN E.NewNode IS NOT NULL THEN N'Restarted on ' + E.NewNode
				END AS Failover,
		CASE RES.Result
			WHEN 'After a restart' THEN CONCAT('SQL Server had started ',DATEDIFF(s,E.StartTimeUtc,E.FirstFail),' seconds before',': ' + RR.Cause,'.  ' + RR.Reason)
			WHEN 'Didn''t restart' THEN CONCAT('SQL Server was already running and didn''t restart','.  ' + ND.NodesDown)
			WHEN 'Continued' THEN 'It was still offline when the DBA Dash service started tracking it again'
			WHEN 'Unknown' THEN CONCAT(CASE	WHEN I.contained_availability_group_name IS NOT NULL THEN 'Contained availability group: check the instances that host it'
											WHEN I.sqlserver_start_time IS NULL THEN 'The start time of SQL Server isn''t collected'
											WHEN CD.SnapshotDate < E.ClosedDate THEN 'Waiting for the start time of SQL Server to be collected'
											ELSE 'SQL Server has started since, but there''s no record of whether it restarted at the time' END,
										'.  ' + ND.NodesDown)
			WHEN 'Still offline' THEN ND.NodesDown
			ELSE COALESCE(	RR.Reason,
							CASE	WHEN E.NewNode <> E.PreviousNode THEN 'It failed over to another node.  The cause isn''t known'
									WHEN E.OutageStatus = 'Detected' THEN 'SQL Server started while it was offline.  The cause isn''t known'
									ELSE 'SQL Server restarted.  The cause isn''t known' END)
			END AS Reason,
		CASE WHEN E.NewNode IS NULL THEN E.StartTimeUtc ELSE E.ClusterStartTimeUtc END AS StartTimeUtc,
		E.ChangedAfter,
		E.ChangedBefore,
		CASE WHEN E.OutageStatus = 'Detected' THEN CONCAT('',EMF.Message,', ' + EML.Message) END AS Message
FROM (	SELECT	O.InstanceID,
				O.FirstFail AS EventTime,
				'Detected' AS OutageStatus,
				O.FirstFail,
				O.LastFail,
				O.ClosedDate,
				O.EndDate,
				O.IsCurrent,
				O.IsContinued,
				O.FailCount,
				O.FirstMessageID,
				O.LastMessageID,
				O.StartTimeUtc,
				O.PreviousStartTimeUtc,
				O.ChangedAfter,
				O.ChangedBefore,
				O.PreviousNode,
				O.NewNode,
				O.ClusterStartTimeUtc,
				/* A failover that was too quick to be detected until just after it.  If it was detected, this is another outage after it */
				CASE	WHEN O.IsBefore = 1
						AND O.NewNode IS NOT NULL
						AND O.StartTimeUtc >= DATEADD(mi,-1,O.FirstFail)
						AND NOT EXISTS(	SELECT 1
										FROM #Outages P
										WHERE P.InstanceID = O.InstanceID
										AND P.StartTimeUtc = O.StartTimeUtc
										AND P.FirstFail < O.FirstFail
										) THEN 0
						ELSE O.IsBefore END AS IsBefore
		FROM #Outages O
		/* Up to when it was closed, not the last failed connection: it could still be offline, or the service could have been stopped for some of it */
		WHERE (	(O.FirstFail < @ToDate AND O.EndDate >= @FromDate)
				/* The failover that goes with it is in the period */
				OR (O.NewNode IS NOT NULL AND O.StartTimeUtc >= @FromDate AND O.StartTimeUtc < @ToDate)
				)
		UNION ALL
		SELECT	S.InstanceID,
				S.StartTimeUtc,
				CASE WHEN EXISTS(	SELECT 1
									FROM #Outages O
									WHERE O.InstanceID = S.InstanceID
									AND S.StartTimeUtc >= O.FirstFail
									AND S.StartTimeUtc <= O.EndDate
									) THEN 'Part of an outage' ELSE 'Not detected' END,
				NULL,
				NULL,
				NULL,
				NULL,
				0,
				0,
				NULL,
				NULL,
				NULL,
				S.StartTimeUtc,
				NULL,
				S.ChangedAfter,
				S.ChangedBefore,
				S.PreviousNode,
				S.NewNode,
				S.ClusterStartTimeUtc,
				0
		FROM #Starts S
		WHERE S.NewNode IS NOT NULL
		AND S.StartTimeUtc >= @FromDate
		AND S.StartTimeUtc < @ToDate
		AND NOT EXISTS(	SELECT 1
						FROM #Outages O
						WHERE O.InstanceID = S.InstanceID
						AND O.ChangedBefore = S.ChangedBefore
						AND O.NewNode IS NOT NULL
						)
		) E
JOIN dbo.Instances I ON E.InstanceID = I.InstanceID
LEFT JOIN dbo.CollectionDates CD ON CD.InstanceID = E.InstanceID AND CD.Reference = 'OSInfo'
LEFT JOIN dbo.FailoverCluster FC ON FC.InstanceID = E.InstanceID
LEFT JOIN dbo.ErrorMessage EMF ON EMF.ErrorMessageID = E.FirstMessageID
LEFT JOIN dbo.ErrorMessage EML ON EML.ErrorMessageID = E.LastMessageID AND E.FirstMessageID <> E.LastMessageID
OUTER APPLY dbo.SecondsToHumanDuration(DATEDIFF_BIG(s,E.FirstFail,E.LastFail)) AS HD
/* The first restart after it.  It was running from PreviousStartTimeUtc until at least ChangedAfter */
OUTER APPLY(SELECT TOP(1)	R.PreviousStartTimeUtc,
							R.ChangedAfter
			FROM dbo.InstanceRestarts R
			WHERE R.InstanceID = E.InstanceID
			AND R.StartTimeUtc >= E.FirstFail
			ORDER BY R.StartTimeUtc
			) NR
OUTER APPLY(SELECT MAX(R.StartTimeUtc) AS StartTimeUtc
			FROM dbo.InstanceRestarts R
			WHERE R.InstanceID = E.InstanceID
			) LR
/* As above, for a failover cluster instance: the last start before it, and the first change after it */
OUTER APPLY(SELECT MAX(S.StartTimeUtc) AS StartTimeUtc
			FROM #Starts S
			WHERE S.InstanceID = E.InstanceID
			AND S.NewNode IS NOT NULL
			AND S.StartTimeUtc < E.FirstFail
			) CP
OUTER APPLY(SELECT MIN(S.ChangedAfter) AS ChangedAfter
			FROM #Starts S
			WHERE S.InstanceID = E.InstanceID
			AND S.NewNode IS NOT NULL
			AND S.StartTimeUtc >= E.FirstFail
			) CN
/* The same process was running before it was offline, and when it was collected after */
CROSS APPLY(SELECT CASE WHEN I.contained_availability_group_name IS NOT NULL THEN 0
						WHEN NR.ChangedAfter IS NOT NULL AND NR.PreviousStartTimeUtc < E.FirstFail AND NR.ChangedAfter >= E.EndDate THEN 1
						WHEN NR.ChangedAfter IS NULL AND COALESCE(LR.StartTimeUtc,I.sqlserver_start_time_utc,DATEADD(mi,I.UTCOffset,I.sqlserver_start_time)) < E.FirstFail AND CD.SnapshotDate >= E.EndDate THEN 1
						WHEN CP.StartTimeUtc IS NOT NULL AND ISNULL(CN.ChangedAfter,FC.SnapshotDate) >= E.EndDate THEN 1
						ELSE 0 END AS IsSameProcess
			) P
OUTER APPLY(SELECT	X.Cause,
					X.CauseStatus,
					X.Reason
			FROM dbo.RestartReason(E.InstanceID,E.PreviousStartTimeUtc,E.StartTimeUtc,E.ChangedAfter,E.ChangedBefore) X
			WHERE E.ChangedBefore IS NOT NULL
			AND E.NewNode IS NULL
			UNION ALL
			SELECT	X.Cause,
					X.CauseStatus,
					X.Reason
			FROM dbo.FailoverClusterReason(E.InstanceID,E.PreviousNode,E.NewNode,E.ChangedAfter,E.ChangedBefore,E.ClusterStartTimeUtc) X
			WHERE E.NewNode IS NOT NULL
			) RR
CROSS APPLY(SELECT CASE	WHEN E.IsBefore = 0 THEN COALESCE(RR.Cause,CASE WHEN E.NewNode <> E.PreviousNode THEN 'Failover' END,'Restarted')
						WHEN E.IsBefore = 1 THEN 'After a restart'
						WHEN E.IsCurrent = 1 THEN 'Still offline'
						WHEN P.IsSameProcess = 1 THEN 'Didn''t restart'
						WHEN E.IsContinued = 1 THEN 'Continued'
						ELSE 'Unknown' END AS Result
			) RES
/* Nodes of a failover cluster that were down at some point in the outage.  They're collected through the instance, so it can be after it's back */
OUTER APPLY(SELECT 'Cluster nodes that were down: ' + STUFF((	SELECT N', ' + DN.NodeName
																FROM (	SELECT	NH.NodeName,
																				NH.NewStatus,
																				NH.ChangedAfter,
																				LEAD(NH.ChangedBefore) OVER(PARTITION BY NH.NodeName ORDER BY NH.ChangedBefore) AS NextChange
																		FROM dbo.FailoverClusterNodeHistory NH
																		WHERE NH.InstanceID = E.InstanceID
																		) DN
																WHERE DN.NewStatus = 1 /* Down */
																AND DN.ChangedAfter <= E.EndDate
																AND (DN.NextChange >= E.FirstFail OR DN.NextChange IS NULL)
																GROUP BY DN.NodeName
																ORDER BY DN.NodeName
																FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS NodesDown
			WHERE E.StartTimeUtc IS NULL
			) ND
ORDER BY E.EventTime DESC,I.InstanceDisplayName
