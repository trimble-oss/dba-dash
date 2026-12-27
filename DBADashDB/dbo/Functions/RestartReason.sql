CREATE FUNCTION dbo.RestartReason(
	@InstanceID INT,
	@PreviousStartTime DATETIME2(0), /* A row in dbo.InstanceRestarts */
	@StartTime DATETIME2(0),
	@ChangedAfter DATETIME2(2),
	@ChangedBefore DATETIME2(2)
)
RETURNS TABLE
AS
/*
	Why SQL Server restarted, from dbo.RestartEvents.  Always returns a row.  Failover cluster instances use dbo.FailoverClusterReason instead.
	If Windows restarted, that's the cause, however SQL Server was stopped before it.  Otherwise it's how SQL Server last stopped.
		Windows Update			The server was restarted for Windows Update.  The reason lists the updates installed since Windows last started.
		Server shutdown			The server was shut down or restarted.  The reason says who by, if that was logged.
		Server crash			The server stopped without shutting down: a crash, loss of power or a reset.  Windows logs that when it next starts.
		SQL Server crash		The SQL Server service terminated unexpectedly: it crashed, or the process was killed.
		SHUTDOWN command		Someone ran the T-SQL SHUTDOWN command.  The reason has the login.
		SQL Server patched		The service was stopped, and an update was installed before it started again.  Otherwise, the version of SQL Server was different
								after it (that isn't collected as often).  That's from the timing - nothing logs that it's why.
								The update could be for another instance on the server, as the event doesn't say.  The version is only collected every hour, so
								the cause isn't held back for it.  If it's collected and hasn't changed, the cause changes to how the service was stopped.
		Service stopped			The service was stopped or restarted.  Windows doesn't log who by.
		Not logged				The event logs were read, but have nothing to say why.
		NULL					The event logs haven't been read.
	IsPending: the newest restart, where the event logs haven't been read (or given up on) yet.  The reason says so.
*/
RETURN
SELECT	C.Cause,
		CASE	WHEN C.Cause IN('Server crash','SQL Server crash','Network','Quorum lost','Storage','Cluster service failed','SQL Server failure','Node down') THEN 1
				WHEN C.Cause = 'Not logged' THEN 2
				ELSE 3 END AS CauseStatus,
		NULLIF(CASE WHEN FC.IsFailoverCluster = 1 THEN FC.Reason
		ELSE CONCAT(CASE C.Cause
				WHEN 'Windows Update' THEN CONCAT('The server was restarted for Windows Update',': ' + KB.KBs)
				WHEN 'Server shutdown' THEN CONCAT('The server was ',
													/* The agent describes it from the event's fields.  Otherwise it's the event's message, which could be in another language */
													CASE WHEN SD.Message LIKE N'restarted by %' OR SD.Message LIKE N'shut down by %' THEN SD.Message ELSE N'shut down or restarted' END,
													'.  Updates installed: ' + KB.KBs
													)
				WHEN 'Server crash' THEN 'The server stopped without shutting down: a crash, loss of power or a reset'
				WHEN 'SQL Server crash' THEN 'The SQL Server service terminated unexpectedly: it crashed or was killed'
				WHEN 'SHUTDOWN command' THEN CONCAT('SHUTDOWN command',': ' + CASE WHEN SS.Message LIKE N'%.' THEN LEFT(SS.Message,LEN(SS.Message)-1) ELSE SS.Message END)
				WHEN 'SQL Server patched' THEN ISNULL('The SQL Server service was stopped to install an update: ' + PU.Updates,'The SQL Server service was stopped to change its version')
				WHEN 'Service stopped' THEN 'The SQL Server service was stopped or restarted'
				WHEN 'Not logged' THEN 'Nothing was logged to say why SQL Server stopped'
				END,
				CASE WHEN V.NewVersion IS NOT NULL AND C.Cause IS NOT NULL THEN CONCAT('.  SQL Server version changed from ',V.OldVersion,' to ',V.NewVersion) END,
				CASE WHEN L.IsReadFailed = 1 THEN 'Couldn''t read the server''s event logs' END,
				CASE WHEN P.IsPending = 1 THEN 'Waiting for the server''s event logs' END
				) END,'') AS Reason,
		CAST(P.IsPending AS BIT) AS IsPending
/* Events are after the process that stopped had started, and the last collection that found it running.  Allow for the clocks of the server and the agent being
   different.  They're all from the server's clock, as the start time is. */
FROM (SELECT	CASE	WHEN @PreviousStartTime > DATEADD(mi,-2,@ChangedAfter) AND @PreviousStartTime <= @ChangedAfter THEN CAST(@PreviousStartTime AS DATETIME2(3))
						ELSE DATEADD(mi,-2,@ChangedAfter) END AS FromTime,
				DATEADD(s,2,CAST(@StartTime AS DATETIME2(3))) AS ToTime
		) W
/* When Windows last started before SQL Server did.  NULL if it didn't restart */
OUTER APPLY(SELECT MAX(E.EventTime) AS BootTime
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= W.FromTime
			AND E.EventTime <= W.ToTime
			AND E.EventName = N'System log'
			AND E.EventID = 6005
			) B
/* The start of Windows before that, to only use what was logged since.  It could be before the last collection */
OUTER APPLY(SELECT MAX(E.EventTime) AS PreviousBoot
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime < B.BootTime
			AND E.EventName = N'System log'
			AND E.EventID = 6005
			) PB
/* How SQL Server last stopped */
CROSS APPLY(SELECT MAX(E.EventTime) AS StopTime
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= W.FromTime
			AND E.EventTime <= W.ToTime
			AND (	(E.EventName = N'Application log' AND E.EventID IN(6006,17148))
					OR (E.EventName = N'System log' AND E.EventID IN(7031,7034))
					)
			) LS
/* Events for the same stop.  The most specific one */
OUTER APPLY(SELECT TOP(1)	E.EventID,
							E.Message
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(mi,-1,LS.StopTime)
			AND E.EventTime >= W.FromTime
			AND E.EventTime <= LS.StopTime
			AND (	(E.EventName = N'Application log' AND E.EventID IN(6006,17148))
					OR (E.EventName = N'System log' AND E.EventID IN(7031,7034))
					)
			ORDER BY CASE E.EventID WHEN 6006 THEN 0 WHEN 17148 THEN 2 ELSE 1 END,E.EventTime DESC
			) SS
/* SQL Server stopped as the server was shutting down */
CROSS APPLY(SELECT MAX(E.EventTime) AS SystemShutdownTime
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= W.FromTime
			AND E.EventTime <= W.ToTime
			AND E.EventName = N'Application log'
			AND E.EventID = 17147
			) SSD
/*
	The server restarted.  Not if SQL Server was stopped again well after Windows had started, which can only be told apart if there were no collections in between.
	It's normal for it to be stopped soon after, e.g. as an update finishes.
*/
CROSS APPLY(SELECT CASE	WHEN B.BootTime IS NOT NULL AND (LS.StopTime IS NULL OR LS.StopTime < B.BootTime OR DATEDIFF(s,B.BootTime,@StartTime) <= 1800) THEN 1
						WHEN SSD.SystemShutdownTime IS NOT NULL AND B.BootTime IS NULL AND (LS.StopTime IS NULL OR LS.StopTime < SSD.SystemShutdownTime) THEN 1
						ELSE 0 END AS IsServerRestart
			) SR
/* The last request to restart or shut down the server.  Requests can be cancelled, so it only counts if the server did restart */
OUTER APPLY(SELECT TOP(1)	E.EventTime AS ShutdownTime,
							E.Component,
							E.Message
			FROM dbo.RestartEvents E
			WHERE SR.IsServerRestart = 1
			AND E.InstanceID = @InstanceID
			AND E.EventTime >= W.FromTime
			AND E.EventTime <= ISNULL(B.BootTime,W.ToTime)
			AND (E.EventTime > PB.PreviousBoot OR PB.PreviousBoot IS NULL)
			AND E.EventName = N'System log'
			AND E.EventID = 1074
			ORDER BY E.EventTime DESC
			) SD
/* Logged as Windows starts after a crash.  It's also logged if a requested shut down didn't finish, but SQL Server had stopped cleanly by then: for the shut down,
   or it had been stopped by someone.  If it hadn't, the server crashed before it could be shut down, or the request was cancelled. */
CROSS APPLY(SELECT CASE WHEN SR.IsServerRestart = 1
						AND NOT EXISTS(	SELECT 1
										FROM dbo.RestartEvents E
										WHERE E.InstanceID = @InstanceID
										AND SD.ShutdownTime IS NOT NULL
										AND E.EventTime >= W.FromTime
										AND E.EventTime <= W.ToTime
										AND E.EventName = N'Application log'
										AND (	(E.EventID = 17147 AND E.EventTime >= SD.ShutdownTime)
												OR (E.EventID IN(6006,17148)
													AND E.EventTime <= B.BootTime
													AND (E.EventTime > PB.PreviousBoot OR PB.PreviousBoot IS NULL)
													)
												)
										)
						AND EXISTS(	SELECT 1
									FROM dbo.RestartEvents E
									WHERE E.InstanceID = @InstanceID
									AND E.EventTime >= DATEADD(mi,-5,B.BootTime)
									AND E.EventTime <= DATEADD(mi,5,B.BootTime)
									AND E.EventName = N'System log'
									AND E.EventID IN(41,6008)
									) THEN 1 ELSE 0 END AS IsCrash
			) CR
/* Updates installed since Windows last started, which would need the restart: KB numbers from their titles.  Up to a day before it was asked for.  One can be logged
   as installed once Windows is back, so in the few minutes after it starts too - and those logged then after the start before belong to that restart.
   Windows can restart twice within minutes to finish an update, so any logged after the last start count. */
OUTER APPLY(SELECT STUFF((	SELECT N', ' + K.KB
							FROM dbo.RestartEvents E
							CROSS APPLY(SELECT PATINDEX(N'%KB[0-9][0-9][0-9][0-9][0-9][0-9]%',E.Message) AS Position) KP
							CROSS APPLY(SELECT SUBSTRING(E.Message,KP.Position,1 + PATINDEX(N'%[^0-9]%',SUBSTRING(E.Message,KP.Position + 2,10) + N' ')) AS KB) K
							WHERE E.InstanceID = @InstanceID
							AND E.EventTime >= DATEADD(hh,-24,SD.ShutdownTime)
							AND (E.EventTime > DATEADD(mi,15,PB.PreviousBoot) OR E.EventTime > B.BootTime OR PB.PreviousBoot IS NULL)
							AND E.EventTime <= ISNULL(DATEADD(mi,15,B.BootTime),SD.ShutdownTime)
							AND E.EventName = N'System log'
							AND E.EventID = 19
							AND KP.Position > 0
							GROUP BY K.KB
							ORDER BY K.KB
							FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS KBs
			) KB
OUTER APPLY(SELECT MIN(R.ChangedAfter) AS NextChange
			FROM dbo.InstanceRestarts R
			WHERE R.InstanceID = @InstanceID
			AND R.ChangedBefore > @ChangedBefore
			) NX
/* The version was different the next time it was collected, before another restart.  The ServerProperties collection runs less often than OSInfo */
OUTER APPLY(SELECT TOP(1)	PH.OldVersion,
							PH.NewVersion
			FROM dbo.SQLPatchingHistory PH
			WHERE PH.InstanceID = @InstanceID
			AND PH.ChangedDate >= @ChangedAfter
			AND PH.ChangedDate <= DATEADD(d,1,@ChangedBefore)
			AND (PH.ChangedDate <= NX.NextChange OR NX.NextChange IS NULL)
			AND PH.OldVersion <> PH.NewVersion
			ORDER BY PH.ChangedDate
			) V
/* The version has been collected since the restart, and it's the same: an update was for another instance.  A change after another restart soon after could be
   from this one, so it counts */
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
/* Updates installed for the database engine while it was stopped.  Setup starts SQL Server itself, so it's soon after.  It could be stopped and started more than
   once, so it isn't compared to the last stop. */
OUTER APPLY(SELECT STUFF((	SELECT N', ' + K.KB
							FROM dbo.RestartEvents E
							CROSS APPLY(SELECT PATINDEX(N'%KB[0-9][0-9][0-9][0-9][0-9][0-9]%',E.Message) AS Position) KP
							CROSS APPLY(SELECT CASE WHEN KP.Position > 0 THEN SUBSTRING(E.Message,KP.Position,1 + PATINDEX(N'%[^0-9]%',SUBSTRING(E.Message,KP.Position + 2,10) + N' ')) ELSE E.Message END AS KB) K
							WHERE E.InstanceID = @InstanceID
							AND E.EventTime >= W.FromTime
							AND E.EventTime >= DATEADD(hh,-1,@StartTime)
							AND E.EventTime <= W.ToTime
							AND E.EventName = N'Application log'
							AND E.EventID = 1022
							GROUP BY K.KB
							ORDER BY K.KB
							FOR XML PATH(''),TYPE).value('.','NVARCHAR(MAX)'),1,2,N'') AS Updates
			) PU
/* Whether the event logs have been read for this start */
CROSS APPLY(SELECT	ISNULL(MAX(CASE WHEN E.EventName = N'Logs read' THEN 1 END),0) AS IsRead,
					ISNULL(MAX(CASE WHEN E.EventName = N'Logs not read' THEN 1 END),0) AS IsReadFailed
			FROM dbo.RestartEvents E
			WHERE E.InstanceID = @InstanceID
			AND E.EventTime >= DATEADD(s,-2,CAST(@StartTime AS DATETIME2(3)))
			AND E.EventTime <= DATEADD(s,2,CAST(@StartTime AS DATETIME2(3)))
			AND E.EventName IN(N'Logs read',N'Logs not read')
			) L
/* A failover cluster instance has its own history, and events from every node.  The same start, give or take rounding */
CROSS APPLY(SELECT	COUNT(*) AS IsFailoverCluster,
					MAX(X.Cause) AS Cause,
					MAX(X.Reason) AS Reason,
					MAX(CAST(X.IsPending AS INT)) AS IsPending
			FROM (	SELECT TOP(1)	R.Cause,
									R.Reason,
									R.IsPending
					FROM dbo.FailoverClusterHistory H
					CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
					WHERE H.InstanceID = @InstanceID
					AND H.sqlserver_start_time_utc BETWEEN DATEADD(s,-2,@StartTime) AND DATEADD(s,2,@StartTime)
					ORDER BY H.ChangedBefore
					) X
			) FC
/* The newest restart, where the event logs are collected but haven't been read for it yet.  The agent gives up after a day */
CROSS APPLY(SELECT CASE WHEN FC.IsFailoverCluster = 1 THEN ISNULL(FC.IsPending,0)
						WHEN L.IsRead = 0
						AND L.IsReadFailed = 0
						AND NX.NextChange IS NULL
						AND @StartTime >= DATEADD(hh,-26,SYSUTCDATETIME())
						AND EXISTS(	SELECT 1
									FROM dbo.CollectionDates CD
									WHERE CD.InstanceID = @InstanceID
									AND CD.Reference = 'RestartEvents'
									) THEN 1
						ELSE 0 END AS IsPending
			) P
CROSS APPLY(SELECT CASE	WHEN FC.IsFailoverCluster = 1 THEN FC.Cause
						WHEN L.IsRead = 0 THEN NULL /* A later read could have some events from before this start, but not all of them */
						WHEN CR.IsCrash = 1 THEN 'Server crash'
						WHEN SR.IsServerRestart = 1 AND SD.Component = N'Windows Update' THEN 'Windows Update'
						WHEN SR.IsServerRestart = 1 THEN 'Server shutdown'
						WHEN SS.EventID IN(7031,7034) THEN 'SQL Server crash'
						WHEN SS.EventID = 6006 THEN 'SHUTDOWN command'
						WHEN (PU.Updates IS NOT NULL AND SV.IsSameVersion = 0) OR V.NewVersion IS NOT NULL THEN 'SQL Server patched'
						WHEN SS.EventID = 17148 THEN 'Service stopped'
						ELSE 'Not logged' END AS Cause
			) C
