CREATE FUNCTION dbo.FailoverClusterReason(
	@InstanceID INT,
	@PreviousNode NVARCHAR(128),
	@NewNode NVARCHAR(128),
	@ChangedAfter DATETIME2(2),
	@ChangedBefore DATETIME2(2),
	@StartTime DATETIME2(0) /* When SQL Server started.  NULL if it isn't known */
)
RETURNS TABLE
AS
/*
	Why a failover cluster instance failed over or restarted, from dbo.FailoverClusterEvents.  Always returns a row.
	Cause is the first of these that there's evidence for.  What the previous node logged comes first: to the other nodes, a node that lost its network looks
	the same as one that lost power.  It can't be read until the node is back, so the cause can change from Node down to something more specific.
		Server shutdown			Someone, or something like Windows Update, shut down or restarted the previous node, before any failure, and before the role
								was moved from it.  The reason says who, and any updates installed since Windows last started.
		Network					The previous node lost its own network connection to the rest of the cluster.  Events it logged about another node's network
								don't count.
		Quorum lost				The cluster service on the previous node stopped as it lost quorum, or shut down after the witness failed.  The reason says which
								other nodes were down.
		Storage					The previous node lost ownership of a shared disk, or a disk was removed from it.  The events don't say which instance uses the
								disk.  A removed disk could be a local one, so it needs other evidence that shared storage was lost.  Neither counts if the
								cluster only logged failed disks in another role.
		Cluster service failed	The cluster service on the previous node shut down after an unexpected problem, or terminated unexpectedly (it crashed or was
								killed).  It's also logged as terminated when it stops as it lost quorum, so that comes first.
		SQL Server patched		A SQL Server update was installed on the new node since the instance last started there (up to a day before), so this start is what
								applied it: updated where it was, or moved to a node that had been updated.  Any of the failures above come first, and for a move so
								does SQL Server failure.  Setup can look like one when it stops the instance where it is.
								The update could be for another instance on the node, as the event doesn't say.  The version is only collected every hour, so the
								cause isn't held back for it.  If it's collected and hasn't changed, the cause changes to what it would be without the update.
		SQL Server failure		The cluster found that SQL Server had failed.  It can't tell a crash from the service being stopped outside the cluster.
		Server crash			The previous node stopped without shutting down: a crash, loss of power or a reset.  Windows logs that when it next starts.
		Moved					The cluster logged that the role was moved from the previous node to the new one, and there was no failure.  A role that's
								known to be another one doesn't count.  If this instance's role was renamed, a move of another renamed role can't be told apart.
								The previous node could be restarted or go down after the move, e.g. to install updates, which isn't why it moved.
		No failure				The instance was stopped without a failure, which is what to expect when it's moved or taken offline by someone.
		Node down				The previous node was down or removed from the cluster, and there's nothing from the node itself to say why.
		Not logged				The start was logged but not the stop.
		NULL					There's nothing for this change.
	FailureTime is when the event that gave the cause was logged.
	Lost storage is added to the reason when it isn't the cause.
	IsPending: the newest change, where the previous node's event logs haven't been read yet, so the cause could change.  The reason says so.  For up to 7 days, as a
	node can be down a long time.  The agent gives up on a node that's up but can't be read after a day, and the reason says that instead.
*/
RETURN
SELECT	C.Cause,
		CASE	WHEN C.Cause IN('Network','Quorum lost','Storage','Cluster service failed','SQL Server failure','Server crash','Node down') THEN 1
				WHEN C.Cause = 'Not logged' THEN 2
				ELSE 3 END AS CauseStatus,
		NULLIF(CONCAT(CASE C.Cause
			WHEN 'Network' THEN CONCAT(@PreviousNode,' lost its network connection to the cluster',CASE WHEN Q.QuorumTime IS NOT NULL THEN ', and quorum' END)
			WHEN 'Quorum lost' THEN CONCAT('The cluster service on ',@PreviousNode,' stopped as it lost quorum',
											CASE	WHEN Q.IsWitnessFailure = 1 THEN ': the file share witness failed' + ISNULL(', and ' + OD.Nodes + OD.Verb,'')
													ELSE ': ' + OD.Nodes + OD.Verb END
											)
			WHEN 'Storage' THEN CONCAT(@PreviousNode,CASE WHEN DL.DiskOwnershipTime IS NOT NULL THEN ' lost ownership of a shared disk' ELSE ' lost its connection to the shared storage' END)
			WHEN 'Cluster service failed' THEN CONCAT('The cluster service on ',@PreviousNode,CASE WHEN S.ServiceFailedTime IS NOT NULL THEN ' shut down after an unexpected problem' ELSE ' terminated unexpectedly' END)
			WHEN 'SQL Server failure' THEN CONCAT(	F.Failure,
													'.  Health check ' + H.State + ': ' + H.Component,
													CASE WHEN M.FailureCount > 1 THEN CONCAT('.  ',M.FailureCount,' failures') END
													)
			WHEN 'Server crash' THEN CONCAT(@PreviousNode,' stopped without shutting down: a crash, loss of power or a reset')
			WHEN 'Server shutdown' THEN CONCAT(@PreviousNode,
											CASE	WHEN SD.Component = N'Windows Update' THEN ' was restarted for Windows Update'
													WHEN SD.Message LIKE N'restarted by %' OR SD.Message LIKE N'shut down by %' THEN N' was ' + SD.Message
													ELSE ' was shut down or restarted' END,
											CASE WHEN SD.Component = N'Windows Update' THEN ': ' ELSE '.  Updates installed: ' END + KB.KBs
											)
			WHEN 'SQL Server patched' THEN CASE WHEN @NewNode = @PreviousNode THEN CONCAT('The instance was stopped on ',@NewNode,' to install a SQL Server update: ',PU.Updates)
												ELSE CONCAT('Moved from ',@PreviousNode,' to ',@NewNode,' after a SQL Server update was installed on ',@NewNode,': ',PU.Updates) END
			WHEN 'Moved' THEN CONCAT('Moved from ',@PreviousNode,' to ',@NewNode)
			WHEN 'No failure' THEN CONCAT('Stopped without a failure being detected',CASE WHEN H.State = N'error' THEN '.  Health check error: ' + H.Component END) /* Warnings are common, and not why it stopped */
			WHEN 'Node down' THEN CONCAT(@PreviousNode,' was down or lost contact with the cluster')
			WHEN 'Not logged' THEN CONCAT('Nothing was logged by ',@PreviousNode,' when the instance stopped')
			END,
			/* Lost storage that wasn't the cause, e.g. the witness and the storage were on the same server */
			CASE WHEN C.Cause IN('Network','Quorum lost','Cluster service failed','SQL Server failure') AND Q.StorageTime IS NOT NULL
				THEN CONCAT('.  ',@PreviousNode,CASE WHEN DL.DiskOwnershipTime IS NOT NULL THEN ' had also lost ownership of a shared disk' ELSE ' had also lost its connection to the shared storage' END) END,
			CASE WHEN RF.IsReadFailed = 1 THEN CASE WHEN C.Cause IS NULL THEN '' ELSE '.  ' END + 'Couldn''t read ' + @PreviousNode + '''s event logs' END,
			CASE WHEN P.IsPending = 1 THEN CASE WHEN C.Cause IS NULL THEN '' ELSE '.  ' END
										+ CASE WHEN ND.IsDown = 1 THEN 'Waiting for ' + @PreviousNode + ' to come back up' ELSE 'Waiting for ' + @PreviousNode + '''s event logs' END
										+ ', which could change this' END
			),'') AS Reason,
		CASE C.Cause
			WHEN 'Network' THEN S.NetworkTime
			WHEN 'Quorum lost' THEN Q.QuorumTime
			WHEN 'Storage' THEN Q.StorageTime
			WHEN 'Cluster service failed' THEN ISNULL(S.ServiceFailedTime,S.ServiceCrashTime)
			WHEN 'SQL Server failure' THEN F.FailureTime
			WHEN 'Node down' THEN S.NodeDownTime
			END AS FailureTime,
		CAST(P.IsPending AS BIT) AS IsPending
/* Events that stopped the instance were before it started.  Allow for the clocks of the nodes being different, and an event being logged late */
FROM (SELECT DATEADD(mi,2,CASE WHEN @StartTime BETWEEN @ChangedAfter AND @ChangedBefore THEN @StartTime ELSE @ChangedBefore END) AS StoppedBy) W
/* The default name of this instance's clustered role, and of its SQL Server resource.  The role can be renamed */
CROSS APPLY(SELECT CONCAT(N'SQL Server (',ISNULL((	SELECT COALESCE(I.InstanceName,CASE WHEN CHARINDEX(N'\',I.Instance) > 0 THEN STUFF(I.Instance,1,CHARINDEX(N'\',I.Instance),N'') END)
													FROM dbo.Instances I
													WHERE I.InstanceID = @InstanceID
													),N'MSSQLSERVER'),N')') AS RoleName
			) RN
/* The cluster's diagnostics log */
CROSS APPLY(SELECT	COUNT(CASE WHEN E.Message LIKE N'Failure detected, %' THEN 1 END) AS FailureCount,
					COUNT(CASE WHEN E.Message LIKE N'Diagnostics is stopped%' OR E.Message LIKE N'Online worker helper is stopped%' OR E.Message LIKE N'Stop%' THEN 1 END) AS StopCount,
					COUNT(*) AS EventCount
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= @ChangedAfter
			AND E.EventTime <= @ChangedBefore
			AND E.EventName = N'info_message'
			) M
OUTER APPLY(SELECT TOP(1)	E.EventTime AS FailureTime,
							STUFF(E.Message,1,LEN(N'Failure detected,')+1,N'') AS Failure
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= @ChangedAfter
			AND E.EventTime <= @ChangedBefore
			AND E.EventName = N'info_message'
			AND E.Message LIKE N'Failure detected, %'
			ORDER BY E.EventTime DESC
			) F
/* The health check that failed, or had a warning.  It could be before the last collection that found the instance running */
OUTER APPLY(SELECT TOP(1)	E.Component,
							E.State
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(mi,-5,@ChangedAfter)
			AND E.EventTime <= ISNULL(F.FailureTime,@ChangedBefore)
			AND E.EventName = N'component_health_result'
			ORDER BY CASE WHEN E.State = N'error' THEN 0 ELSE 1 END, E.EventTime DESC
			) H
/* The System log of the nodes */
CROSS APPLY(SELECT	MIN(CASE WHEN L.IsPreviousNode = 1 AND (E.EventID IN(1006,1553,1554) /* About the node that logged it */
															/* A network interface of the previous node, not one of another node's */
															OR (E.EventID IN(1126,1127) AND L.IsPreviousNodeNamed = 1)
															/* It removed the node that took over, so that was running and they couldn't communicate */
															OR (E.EventID = 1135 AND L.IsNewNodeNamed = 1 AND @NewNode <> @PreviousNode)) THEN E.EventTime END) AS NetworkTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1177 THEN E.EventTime END) AS QuorumEventTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID IN(1562,1564) AND E.Component = N'FailoverClustering' THEN E.EventTime END) AS WitnessTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1556 AND E.Component = N'FailoverClustering' THEN E.EventTime END) AS ServiceFailedTime,
					/* The agent only collects these for the cluster service.  Not used for quorum: it could terminate for another reason after the witness failed */
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID IN(7031,7034) AND E.Component = N'Service Control Manager' THEN E.EventTime END) AS ServiceCrashTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1038 THEN E.EventTime END) AS DiskOwnershipTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 157 AND E.Component = N'disk' THEN E.EventTime END) AS DiskRemovedTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 20 AND E.Component = N'iScsiPrt' THEN E.EventTime END) AS IscsiLostTime,
					/* The cluster's disk resources that failed: in this instance's role (or one that could be), and in another one */
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1069 AND E.Message LIKE N'%Physical Disk%' AND O.IsOtherRole = 0 THEN E.EventTime END) AS DiskFailedTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1069 AND E.Message LIKE N'%Physical Disk%' AND O.IsOtherRole = 1 THEN E.EventTime END) AS OtherDiskFailedTime,
					MIN(CASE WHEN L.IsPreviousNode = 1 AND E.EventID = 1074 THEN E.EventTime END) AS ShutdownTime,
					MIN(CASE WHEN L.IsPreviousNode = 0 AND E.EventID IN(1135,1672) AND L.IsPreviousNodeNamed = 1 THEN E.EventTime END) AS NodeDownTime
			FROM dbo.FailoverClusterEvents E
			CROSS APPLY(SELECT	CASE WHEN E.NodeName = @PreviousNode THEN 1 ELSE 0 END AS IsPreviousNode,
								/* The name isn't part of a longer one */
								CASE WHEN CONCAT(N' ',E.Message,N' ') LIKE CONCAT(N'%[^a-zA-Z0-9-]',@PreviousNode,N'[^a-zA-Z0-9-]%') THEN 1 ELSE 0 END AS IsPreviousNodeNamed,
								CASE WHEN CONCAT(N' ',E.Message,N' ') LIKE CONCAT(N'%[^a-zA-Z0-9-]',@NewNode,N'[^a-zA-Z0-9-]%') THEN 1 ELSE 0 END AS IsNewNodeNamed
						) L
			CROSS APPLY(SELECT CASE	WHEN CHARINDEX(RN.RoleName,E.Message) > 0 THEN 0
									WHEN E.Message LIKE N'%SQL Server (%)%' OR E.Message LIKE N'%[^a-zA-Z0-9 ]Cluster Group[^a-zA-Z0-9 ]%' OR E.Message LIKE N'%[^a-zA-Z0-9 ]Available Storage[^a-zA-Z0-9 ]%' THEN 1
									ELSE 0 END AS IsOtherRole
						) O
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(mi,-2,@ChangedAfter)
			AND E.EventTime <= W.StoppedBy
			AND E.EventName = N'System log'
			) S
/*
	Lost disks.  The event for a removed disk (157) only has its number, so it could be a local disk or a mounted backup.  It counts if a shared disk's ownership
	was lost, the cluster logged a failed disk, or an iSCSI connection was lost too.
*/
CROSS APPLY(SELECT	CASE WHEN D.IsOtherRole = 0 THEN S.DiskOwnershipTime END AS DiskOwnershipTime,
					CASE WHEN D.IsOtherRole = 0 AND COALESCE(S.DiskOwnershipTime,S.DiskFailedTime,S.IscsiLostTime) IS NOT NULL THEN S.DiskRemovedTime END AS DiskRemovedTime
			FROM (SELECT CASE WHEN S.OtherDiskFailedTime IS NOT NULL AND S.DiskFailedTime IS NULL THEN 1 ELSE 0 END AS IsOtherRole) D
			) DL
/*
	Quorum: lost (1177), or the cluster service shut down (1556) after the witness failed.  With the witness gone, the other nodes being down is what lost quorum.
	Storage: a lost disk counts.  A lost iSCSI connection can reconnect without harm, so it only gives an earlier time for a disk that was then removed.
*/
CROSS APPLY(SELECT	COALESCE(S.QuorumEventTime,CASE WHEN S.WitnessTime <= S.ServiceFailedTime THEN S.ServiceFailedTime END) AS QuorumTime,
					CASE WHEN S.QuorumEventTime IS NULL AND S.WitnessTime <= S.ServiceFailedTime THEN 1 ELSE 0 END AS IsWitnessFailure,
					(SELECT MIN(T.Time) FROM (VALUES(DL.DiskOwnershipTime),(DL.DiskRemovedTime),(CASE WHEN DL.DiskRemovedTime IS NOT NULL THEN S.IscsiLostTime END)) T(Time)) AS StorageTime
			) Q
/*
	Other nodes that were down when the previous node lost quorum: shut down and not started again by then, or down in the FailoverCluster collection.
	A node's status then is from its last change before quorum was lost, however long ago.  With no change before, it's the status it had before its next change,
	or has now.  Collections stop while the instance is down, so a node found to be up again after quorum was lost is taken as down when it was.
*/
OUTER APPLY(SELECT	D.Nodes,
					CASE WHEN CHARINDEX(N',',D.Nodes) > 0 THEN ' were down' ELSE ' was down' END AS Verb
			FROM (SELECT STUFF((	SELECT N', ' + X.NodeName
									FROM (	SELECT E.NodeName
											FROM dbo.FailoverClusterEvents E
											WHERE E.InstanceID = @InstanceID
											AND E.EventTime >= DATEADD(mi,-30,@ChangedAfter)
											AND E.EventTime <= Q.QuorumTime
											AND E.EventName = N'System log'
											AND E.EventID = 1074
											AND E.NodeName <> @PreviousNode
											AND NOT EXISTS(	SELECT 1
															FROM dbo.FailoverClusterEvents B
															WHERE B.InstanceID = @InstanceID
															AND B.EventTime > E.EventTime
															AND B.EventTime <= Q.QuorumTime
															AND B.EventName = N'System log'
															AND B.NodeName = E.NodeName
															AND B.EventID = 6005
															AND B.Component = N'EventLog'
															)
											UNION
											SELECT N.NodeName
											FROM (	SELECT NodeName
													FROM dbo.FailoverClusterNodes
													WHERE InstanceID = @InstanceID
													UNION
													SELECT NodeName
													FROM dbo.FailoverClusterNodeHistory
													WHERE InstanceID = @InstanceID
													) N
											CROSS APPLY(SELECT TOP(1) ST.Status
														FROM (	SELECT	1 AS Seq,
																		DATEDIFF(s,NH.ChangedBefore,Q.QuorumTime) AS Distance,
																		NH.NewStatus AS Status
																FROM dbo.FailoverClusterNodeHistory NH
																WHERE NH.InstanceID = @InstanceID
																AND NH.NodeName = N.NodeName
																AND (	NH.ChangedBefore <= Q.QuorumTime
																		/* Went down in the collection interval that quorum was lost in */
																		OR (NH.ChangedAfter <= Q.QuorumTime AND NH.NewStatus = 1)
																		)
																UNION ALL
																SELECT	2,
																		DATEDIFF(s,Q.QuorumTime,NH.ChangedBefore),
																		NH.PreviousStatus
																FROM dbo.FailoverClusterNodeHistory NH
																WHERE NH.InstanceID = @InstanceID
																AND NH.NodeName = N.NodeName
																AND NH.ChangedBefore > Q.QuorumTime
																UNION ALL
																SELECT	3,
																		0,
																		FN.status
																FROM dbo.FailoverClusterNodes FN
																WHERE FN.InstanceID = @InstanceID
																AND FN.NodeName = N.NodeName
																) ST
														ORDER BY ST.Seq,ST.Distance
														) NS
											WHERE N.NodeName <> @PreviousNode
											AND NS.Status = 1
											) X
									GROUP BY X.NodeName
									ORDER BY X.NodeName
									FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS Nodes
					) D
			WHERE Q.QuorumTime IS NOT NULL
			) OD
/* The cluster's Operational log.  1641: a clustered role moving from one node to another.  It's also logged when the role fails over, so it's only used
   where there's no evidence of a failure */
CROSS APPLY(SELECT	MIN(E.EventTime) AS MovedTime,
					/* By its own clock, to compare with when it was restarted.  A restart moves the role too, up to a few seconds later */
					MIN(CASE WHEN E.NodeName = @PreviousNode THEN E.EventTime END) AS PreviousNodeMovedTime
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(mi,-2,@ChangedAfter)
			AND E.EventTime <= W.StoppedBy
			AND E.EventName = N'Operational log'
			AND E.EventID = 1641
			AND @NewNode <> @PreviousNode
			AND CONCAT(N' ',E.Message,N' ') LIKE CONCAT(N'%[^a-zA-Z0-9-]',@PreviousNode,N'[^a-zA-Z0-9-]%[^a-zA-Z0-9-]',@NewNode,N'[^a-zA-Z0-9-]%')
			/* Not a role that's known to be another one */
			AND (	CHARINDEX(RN.RoleName,E.Message) > 0
					OR NOT(	E.Message LIKE N'%SQL Server (%)%'
							OR E.Message LIKE N'%[^a-zA-Z0-9 ]Cluster Group[^a-zA-Z0-9 ]%'
							OR E.Message LIKE N'%[^a-zA-Z0-9 ]Available Storage[^a-zA-Z0-9 ]%'
							)
					)
			) MV
/* The first restart or shut down of the previous node.  The agent puts who asked for it, and why, in the message, and Windows Update in the component */
OUTER APPLY(SELECT TOP(1) E.Component,
						E.Message
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime = S.ShutdownTime
			AND E.EventName = N'System log'
			AND E.NodeName = @PreviousNode
			AND E.EventID = 1074
			) SD
/* When Windows last started on the previous node before it was restarted (Event Log service started), and first started after it - which can be days later */
OUTER APPLY(SELECT MAX(E.EventTime) AS PreviousStart
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(hh,-24,S.ShutdownTime)
			AND E.EventTime < S.ShutdownTime
			AND E.EventName = N'System log'
			AND E.NodeName = @PreviousNode
			AND E.EventID = 6005
			AND E.Component = N'EventLog'
			) BP
OUTER APPLY(SELECT MIN(E.EventTime) AS NextStart
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime > S.ShutdownTime
			AND E.EventTime <= DATEADD(d,7,S.ShutdownTime)
			AND E.EventName = N'System log'
			AND E.NodeName = @PreviousNode
			AND E.EventID = 6005
			AND E.Component = N'EventLog'
			) BN
/* Updates installed on the previous node since Windows last started, which would need the restart: KB numbers from their titles.  Up to a day before.  One
   can be logged as installed once Windows is back, so in the few minutes after it starts too. */
OUTER APPLY(SELECT STUFF((	SELECT N', ' + K.KB
							FROM dbo.FailoverClusterEvents E
							CROSS APPLY(SELECT PATINDEX(N'%KB[0-9][0-9][0-9][0-9][0-9][0-9]%',E.Message) AS Position) KP
							CROSS APPLY(SELECT SUBSTRING(E.Message,KP.Position,1 + PATINDEX(N'%[^0-9]%',SUBSTRING(E.Message,KP.Position + 2,10) + N' ')) AS KB) K
							WHERE E.InstanceID = @InstanceID
							AND E.EventTime > ISNULL(BP.PreviousStart,DATEADD(hh,-24,S.ShutdownTime))
							AND E.EventTime <= ISNULL(DATEADD(mi,15,BN.NextStart),S.ShutdownTime)
							AND E.EventName = N'System log'
							AND E.NodeName = @PreviousNode
							AND E.EventID = 19
							AND KP.Position > 0
							GROUP BY K.KB
							ORDER BY K.KB
							FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS KBs
			) KB
/* SQL Server updates installed on the new node since the instance last started there.  All by the clock of the new node */
OUTER APPLY(SELECT TOP(1) ISNULL(H.sqlserver_start_time_utc,H.ChangedBefore) AS LastStart
			FROM dbo.FailoverClusterHistory H
			WHERE H.InstanceID = @InstanceID
			AND H.NewNode = @NewNode
			AND H.ChangedBefore < @ChangedBefore
			ORDER BY H.ChangedBefore DESC
			) LS
CROSS APPLY(SELECT	MAX(E.EventTime) AS LastUpdate,
					STUFF((	SELECT N', ' + K.KB
							FROM dbo.FailoverClusterEvents U
							CROSS APPLY(SELECT PATINDEX(N'%KB[0-9][0-9][0-9][0-9][0-9][0-9]%',U.Message) AS Position) KP
							CROSS APPLY(SELECT CASE WHEN KP.Position > 0 THEN SUBSTRING(U.Message,KP.Position,1 + PATINDEX(N'%[^0-9]%',SUBSTRING(U.Message,KP.Position + 2,10) + N' ')) ELSE U.Message END AS KB) K
							WHERE U.InstanceID = @InstanceID
							AND U.EventTime >= DATEADD(hh,-24,@ChangedAfter)
							AND (U.EventTime > LS.LastStart OR LS.LastStart IS NULL)
							AND U.EventTime <= ISNULL(DATEADD(s,2,@StartTime),@ChangedBefore)
							AND U.EventName = N'Application log'
							AND U.NodeName = @NewNode
							AND U.EventID = 1022
							GROUP BY K.KB
							ORDER BY K.KB
							FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS Updates
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(hh,-24,@ChangedAfter)
			AND (E.EventTime > LS.LastStart OR LS.LastStart IS NULL)
			AND E.EventTime <= ISNULL(DATEADD(s,2,@StartTime),@ChangedBefore)
			AND E.EventName = N'Application log'
			AND E.NodeName = @NewNode
			AND E.EventID = 1022
			) PU
/* The version has been collected since, and it's the same: an update was for another instance, or the instance had already been running with it on another node.
   A change after another failover soon after could be from this one, so it counts */
CROSS APPLY(SELECT CASE WHEN EXISTS(SELECT 1
									FROM dbo.CollectionDates CD
									WHERE CD.InstanceID = @InstanceID
									AND CD.Reference = 'ServerProperties'
									AND CD.SnapshotDate >= @ChangedBefore
									)
						AND NOT EXISTS(	SELECT 1
										FROM dbo.SQLPatchingHistory PH
										WHERE PH.InstanceID = @InstanceID
										AND PH.ChangedDate >= DATEADD(mi,-2,@ChangedAfter) /* Setup can restart it twice */
										AND PH.ChangedDate <= DATEADD(d,1,@ChangedBefore)
										AND PH.OldVersion <> PH.NewVersion
										)
					THEN 1 ELSE 0 END AS IsSameVersion
			) SV
/*
	A crash is logged when Windows next starts, which can be a lot later.  It's the crash that caused this change if it's logged as the previous node first starts
	after it.  Otherwise up to the next change, or 7 days.  Not once the node has recovered, as a crash after that is another outage: it was back up in the
	cluster, or running the instance.  Windows logs the crash as it starts, before the node can join the cluster.
*/
OUTER APPLY(SELECT MIN(E.EventTime) AS BootTime
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime > @ChangedAfter
			AND E.EventTime <= DATEADD(d,7,@ChangedBefore)
			AND E.EventName = N'System log'
			AND E.NodeName = @PreviousNode
			AND E.EventID = 6005
			AND E.Component = N'EventLog'
			) BT
OUTER APPLY(SELECT MIN(NH.ChangedAfter) AS NextChange
			FROM dbo.FailoverClusterHistory NH
			WHERE NH.InstanceID = @InstanceID
			AND NH.ChangedBefore > @ChangedBefore
			) NC
OUTER APPLY(SELECT MIN(R.ChangedBefore) AS RecoveredBy
			FROM (	SELECT NH.ChangedBefore
					FROM dbo.FailoverClusterNodeHistory NH
					WHERE NH.InstanceID = @InstanceID
					AND NH.NodeName = @PreviousNode
					AND NH.NewStatus IN(0,2)
					AND NH.PreviousStatus NOT IN(0,2)
					AND NH.ChangedBefore > @ChangedBefore
					UNION ALL
					/* Includes this change, for a restart on the same node */
					SELECT H.ChangedBefore
					FROM dbo.FailoverClusterHistory H
					WHERE H.InstanceID = @InstanceID
					AND H.NewNode = @PreviousNode
					AND H.ChangedBefore >= @ChangedBefore
					) R
			) RC
/* Allow for the clocks being different */
CROSS APPLY(SELECT MIN(T.CrashBy) AS CrashBy
			FROM (VALUES(COALESCE(DATEADD(mi,5,BT.BootTime),NC.NextChange,DATEADD(d,7,@ChangedBefore))),(DATEADD(mi,5,RC.RecoveredBy))) T(CrashBy)
			) CB
CROSS APPLY(SELECT	COUNT(*) AS CrashCount
			FROM dbo.FailoverClusterEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= @ChangedAfter
			AND E.EventTime <= CB.CrashBy
			AND E.EventName = N'System log'
			AND E.NodeName = @PreviousNode
			AND E.EventID IN(41,6008)
			) CR
/* The status of the node from the FailoverCluster collection, which doesn't need access to the System log.  It doesn't count if the node was still up
   after the role had moved */
CROSS APPLY(SELECT	COUNT(*) AS DownCount
			FROM dbo.FailoverClusterNodeHistory NH
			WHERE NH.InstanceID = @InstanceID
			AND NH.NodeName = @PreviousNode
			AND NH.NewStatus = 1
			AND NH.ChangedBefore >= @ChangedAfter
			AND NH.ChangedBefore <= DATEADD(mi,5,@ChangedBefore)
			AND (MV.MovedTime IS NULL OR NH.ChangedAfter < MV.MovedTime)
			) N
/* Restarting a server stops its services and network, which can look like a failure.  Anything after the restart was asked for is because of it */
CROSS APPLY(SELECT ISNULL(MIN(T.FailureTime),'99991231') AS FirstFailure
			FROM (VALUES(S.NetworkTime),(Q.QuorumTime),(Q.StorageTime),(S.ServiceFailedTime),(S.ServiceCrashTime),(F.FailureTime)) T(FailureTime)
			) X
/* The agent gave up reading the previous node's event logs for this start */
CROSS APPLY(SELECT CASE WHEN EXISTS(SELECT 1
									FROM dbo.FailoverClusterEvents E
									WHERE E.InstanceID = @InstanceID
									AND E.EventTime >= DATEADD(mi,-2,@StartTime)
									AND E.EventTime <= DATEADD(mi,2,@StartTime)
									AND E.EventName = N'Logs not read'
									AND E.NodeName = @PreviousNode
									) THEN 1 ELSE 0 END AS IsReadFailed
			) RF
/*
	The newest change, where the event logs of the nodes are collected, but the previous node's haven't been read (or given up on) for this start yet.  It's read
	once SQL Server has been running a couple of minutes, or once the node is back.
*/
CROSS APPLY(SELECT CASE WHEN @StartTime IS NOT NULL
						AND @StartTime >= DATEADD(d,-7,SYSUTCDATETIME())
						AND RF.IsReadFailed = 0
						AND EXISTS(	SELECT 1
									FROM dbo.CollectionDates CD
									WHERE CD.InstanceID = @InstanceID
									AND CD.Reference = 'FailoverClusterNodeEvents'
									)
						AND NOT EXISTS(	SELECT 1
										FROM dbo.FailoverClusterHistory H
										WHERE H.InstanceID = @InstanceID
										AND H.ChangedBefore > @ChangedBefore
										)
						AND NOT EXISTS(	SELECT 1
										FROM dbo.FailoverClusterEvents E
										WHERE E.InstanceID = @InstanceID
										AND E.EventTime >= DATEADD(mi,-2,@StartTime)
										AND E.EventTime <= DATEADD(mi,2,@StartTime)
										AND E.EventName = N'Logs read'
										AND E.NodeName = @PreviousNode
										)
					THEN 1 ELSE 0 END AS IsPending
			) P
/* The previous node is down now, so it can't be read until it's back */
CROSS APPLY(SELECT CASE WHEN EXISTS(SELECT 1
									FROM dbo.FailoverClusterNodes FN
									WHERE FN.InstanceID = @InstanceID
									AND FN.NodeName = @PreviousNode
									AND FN.status NOT IN(0,2)
									) THEN 1 ELSE 0 END AS IsDown
			) ND
CROSS APPLY(SELECT CASE	/* Restarted after the role was moved: anything it logged as it stopped isn't why either */
						WHEN S.ShutdownTime <= X.FirstFailure AND MV.PreviousNodeMovedTime < S.ShutdownTime THEN 'Moved'
						WHEN S.ShutdownTime <= X.FirstFailure THEN 'Server shutdown'
						WHEN S.NetworkTime IS NOT NULL THEN 'Network'
						WHEN Q.QuorumTime IS NOT NULL THEN 'Quorum lost'
						WHEN Q.StorageTime IS NOT NULL THEN 'Storage'
						WHEN S.ServiceFailedTime IS NOT NULL OR S.ServiceCrashTime IS NOT NULL THEN 'Cluster service failed'
						WHEN M.FailureCount > 0 THEN 'SQL Server failure'
						/* A crash after the instance had been stopped is something else */
						WHEN CR.CrashCount > 0 AND M.StopCount = 0 THEN 'Server crash'
						/* The role also moves when the node is lost, after the other nodes remove it.  One that goes down after the move isn't why it moved */
						WHEN MV.MovedTime < S.NodeDownTime OR (MV.MovedTime IS NOT NULL AND S.NodeDownTime IS NULL AND N.DownCount = 0) THEN 'Moved'
						WHEN M.StopCount > 0 THEN 'No failure'
						WHEN S.NodeDownTime IS NOT NULL OR N.DownCount > 0 THEN 'Node down'
						WHEN M.EventCount > 0 THEN 'Not logged'
						END AS Cause
			) BC
CROSS APPLY(SELECT CASE	WHEN PU.Updates IS NOT NULL
						AND SV.IsSameVersion = 0
						AND (	(@NewNode <> @PreviousNode AND BC.Cause IN('Moved','No failure'))
								/* Installed since it was last seen running, so it had been stopped for it */
								OR (@NewNode = @PreviousNode AND PU.LastUpdate >= DATEADD(mi,-2,@ChangedAfter) AND (BC.Cause IN('SQL Server failure','No failure','Not logged') OR BC.Cause IS NULL))
								) THEN 'SQL Server patched'
						ELSE BC.Cause END AS Cause
			) C
