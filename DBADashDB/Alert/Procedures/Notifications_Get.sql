CREATE PROC Alert.Notifications_Get
AS
/*
	Gets a list of alert notifications that need to be sent out

	A channel can belong to several groups.  Rules in different groups can raise the same alert (instance, type & key), which is an alert per group,
	so a channel in more than 1 of them would be sent the same issue more than once.  It's sent the highest priority one instead - see the final query.
	The alerts are unique by group, so this never applies to a channel in a single group.
*/
SET NOCOUNT ON
SET LANGUAGE British
DECLARE @AlertMaxNotificationCount INT=6

SELECT @AlertMaxNotificationCount  = ISNULL(TRY_CAST(SettingValue AS INT),@AlertMaxNotificationCount)
FROM dbo.Settings
WHERE SettingName = 'AlertMaxNotificationCount'

/* Notifications that are due, before removing duplicates across groups */
SELECT AA.AlertID,
		I.ConnectionID,
		I.InstanceDisplayName,
		AA.AlertKey,
		AA.LastMessage AS AlertDetails,
		AA.ResolvedDate,
		AA.IsResolved,
		AA.Priority,
		NC.NotificationChannelID,
		AA.NotificationCount,
		@AlertMaxNotificationCount AS AlertMaxNotificationCount,
		AA.TriggerDate,
		CASE WHEN AA.Escalated > AA.LastNotification THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsEscalated,
		CTK.ThreadKey AS CustomThreadKey,
		AA.AlertType,
		AA.IsAcknowledged,
		IM.Provider AS CloudProvider,
		ISNULL(JSON_VALUE(IMJ.Metadata,'$.compute.resourceId'),JSON_VALUE(IMJ.Metadata,'$.instanceId')) AS CloudResourceID,
		ISNULL(JSON_VALUE(IMJ.Metadata,'$.compute.location'),JSON_VALUE(IMJ.Metadata,'$.region')) AS CloudRegion,
		ISNULL(JSON_VALUE(IMJ.Metadata,'$.compute.subscriptionId'),JSON_VALUE(IMJ.Metadata,'$.accountId')) AS CloudAccountID,
		AA.InstanceID,
		AA.GroupID,
		ISNULL(AA.ActiveSince,AA.TriggerDate) AS ActiveSince,
		/* Has the channel been told about the current episode? */
		CASE WHEN EXISTS(SELECT 1
						FROM Alert.NotificationLog NL
						WHERE NL.AlertID = AA.AlertID
						AND NL.NotificationChannelID = NC.NotificationChannelID
						AND NL.NotificationDate >= ISNULL(AA.ActiveSince,AA.TriggerDate)
						AND NL.ErrorMessage IS NULL
						) THEN 1 ELSE 0 END AS IsTold
INTO #Due
FROM Alert.ActiveAlerts AA
JOIN dbo.Instances I ON AA.InstanceID = I.InstanceID
JOIN Alert.NotificationChannelGroupMember GM ON AA.GroupID = GM.GroupID
JOIN Alert.NotificationChannel NC ON GM.NotificationChannelID = NC.NotificationChannelID
LEFT JOIN Alert.CustomThreadKey CTK ON AA.AlertID = CTK.AlertID AND NC.NotificationChannelID = CTK.NotificationChannelID
LEFT JOIN dbo.InstanceMetadata IM ON I.InstanceID = IM.InstanceID AND IM.Provider IN('AWS','Azure')
/* Guard against invalid JSON so a bad metadata row can't break alert notifications */
OUTER APPLY(SELECT CASE WHEN ISJSON(IM.Metadata) = 1 THEN IM.Metadata END AS Metadata) IMJ
CROSS APPLY Alert.AlertDelayStatus_Get(AA.IsResolved,ISNULL(AA.ActiveSince,AA.TriggerDate),AA.ResolvingSince,AA.RuleID) DS
WHERE (AA.UpdatedDate > AA.LastNotification OR AA.LastNotification IS NULL)
/* Pending or resolving - nothing to say until the issue persists for the notify delay, resolves or comes back */
AND DS.IsHeld = 0
/* Resolved while it was pending - nobody was told about this episode so there's nothing to resolve */
AND NOT (AA.IsResolved=1
		AND DS.NotifyAfterMins > 0
		AND (AA.LastNotification IS NULL OR AA.LastNotification < ISNULL(AA.ActiveSince,AA.TriggerDate))
		)
AND (AA.IsAcknowledged = 0 OR (AA.AcknowledgedDate > AA.LastNotification AND NC.AcknowledgedNotification=1))
AND AA.NotificationCount < @AlertMaxNotificationCount
AND (NC.DisableFrom IS NULL /* Not disabled */
	OR NC.DisableFrom>SYSUTCDATETIME() /* Disabled period hasn't started */
	OR NC.DisableTo < SYSUTCDATETIME() /* Disabled period has ended */
	)
AND EXISTS(
			SELECT 1
			FROM Alert.NotificationChannelSchedule NCS 
			OUTER APPLY(SELECT SYSDATETIMEOFFSET() AT TIME ZONE TimeZone AS CurrentTime) AS TZ
			OUTER APPLY(SELECT CAST(TZ.CurrentTime AS TIME) AS CurrentTimeAsTime) AS T
			WHERE NC.NotificationChannelID = NCS.NotificationChannelID
			AND CHOOSE(DATEPART(dw,TZ.CurrentTime),NCS.Monday,NCS.Tuesday,NCS.Wednesday,NCS.Thursday,NCS.Friday,NCS.Saturday,NCS.Sunday) = CAST(1 AS BIT)
			AND (
					(T.CurrentTimeAsTime >= NCS.TimeFrom OR NCS.TimeFrom IS NULL) 
					AND (T.CurrentTimeAsTime <= NCS.TimeTo OR NCS.TimeTo IS NULL)
					OR (
						/* Configured TimeTo is less than TimeFrom, crossing midnight boundary. e.g. 22:00 to 03:00. */
						NCS.TimeTo<NCS.TimeFrom
						/* Either >= TimeFrom or <= TimeTo is OK when midnight boundary is crossed*/
						AND (T.CurrentTimeAsTime >= NCS.TimeFrom OR T.CurrentTimeAsTime <= NCS.TimeTo )
					) 
				)
			AND NCS.AlertNotificationLevel>=AA.Priority
			AND (	/* Only notifiy if re-trigger threshold has passed,
						Or we haven't notified,
						Or it's the first time the issue has been resolved
						Or it's the first time the issue has been resolved and it's been re-triggered
						Or issue has escallated since last notification
					*/
					DATEDIFF(mi,AA.LastNotification,TZ.CurrentTime) >= NCS.RetriggerThresholdMins 
					OR AA.LastNotification IS NULL 
					OR (AA.IsResolved=1 AND AA.ResolvedCount=1)
					OR (AA.IsResolved=0 AND AA.ResolvedDate > AA.LastNotification AND AA.ResolvedCount=1)
					OR (AA.Escalated > AA.LastNotification)
					OR (AA.AcknowledgedDate > AA.LastNotification)
					)
			AND EXISTS(
					SELECT 1
					WHERE NCS.ApplyToTagID = -1
					UNION ALL
					SELECT 1 
					FROM dbo.InstanceIDsTags IT
					WHERE IT.InstanceID = I.InstanceID
					AND IT.TagID = NCS.ApplyToTagID
					UNION ALL
					SELECT 1 
					FROM dbo.InstanceTags IT
					WHERE IT.Instance = I.Instance
					AND IT.TagID = NCS.ApplyToTagID
			)
		)
AND AA.IsBlackout=0

SELECT D.AlertID,
		D.ConnectionID,
		D.InstanceDisplayName,
		D.AlertKey,
		D.AlertDetails,
		D.ResolvedDate,
		D.IsResolved,
		D.Priority,
		D.NotificationChannelID,
		D.NotificationCount,
		D.AlertMaxNotificationCount,
		D.TriggerDate,
		D.IsEscalated,
		D.CustomThreadKey,
		D.AlertType,
		D.IsAcknowledged,
		D.CloudProvider,
		D.CloudResourceID,
		D.CloudRegion,
		D.CloudAccountID
FROM #Due D
WHERE NOT EXISTS(
			/* The same alert in another of the channel's groups */
			SELECT 1
			FROM Alert.ActiveAlerts S
			JOIN Alert.NotificationChannelGroupMember GM ON S.GroupID = GM.GroupID AND GM.NotificationChannelID = D.NotificationChannelID
			CROSS APPLY(SELECT	CASE WHEN EXISTS(SELECT 1
												FROM Alert.NotificationLog NL
												WHERE NL.AlertID = S.AlertID
												AND NL.NotificationChannelID = D.NotificationChannelID
												AND NL.NotificationDate >= ISNULL(S.ActiveSince,S.TriggerDate)
												AND NL.ErrorMessage IS NULL
												) THEN 1 ELSE 0 END AS IsTold,
								CASE WHEN EXISTS(SELECT 1
												FROM #Due SD
												WHERE SD.AlertID = S.AlertID
												AND SD.NotificationChannelID = D.NotificationChannelID
												) THEN 1 ELSE 0 END AS IsDue,
								CASE WHEN S.Priority < D.Priority OR (S.Priority = D.Priority AND S.AlertID < D.AlertID) THEN 1 ELSE 0 END AS IsHigher
						) X
			WHERE S.InstanceID = D.InstanceID
			AND S.AlertType = D.AlertType
			AND S.AlertKey = D.AlertKey
			AND S.AlertID <> D.AlertID
			AND (
					/*
						Active: a higher priority one is active and the channel has been told, or is about to be.
						If that one can't be sent and the channel hasn't been told (e.g. other channels have used up its notification limit), this one still is.
						Once the channel has been told, reaching the limit doesn't start notifications for this one - it's the same issue.
						When that one resolves, this one is sent if it's still active.
					*/
					(D.IsResolved = 0 AND D.IsAcknowledged = 0
						AND S.IsResolved = 0
						AND X.IsHigher = 1
						AND (X.IsTold = 1 OR (X.IsDue = 1 AND S.IsAcknowledged = 0))
					)
					/*
						Resolved or acknowledged: the channel wasn't told about this one as it was sent the other instead.
						If it was told, it's sent so that incidents and threads opened for it are updated.
					*/
					OR ((D.IsResolved = 1 OR D.IsAcknowledged = 1)
						AND D.IsTold = 0
						AND (X.IsTold = 1 OR (X.IsDue = 1 AND X.IsHigher = 1))
					)
				)
			)
AND NOT (
	/*
		Resolved or acknowledged, as above, but the alert the channel was sent instead has since been closed.  Closing removes its notification log, so this
		goes by whether the closed alert was notified during this one's current episode - not by channel.
	*/
	(D.IsResolved = 1 OR D.IsAcknowledged = 1)
	AND D.IsTold = 0
	AND EXISTS(SELECT 1
			FROM Alert.ClosedAlerts CA
			JOIN Alert.NotificationChannelGroupMember GM ON CA.GroupID = GM.GroupID AND GM.NotificationChannelID = D.NotificationChannelID
			WHERE CA.InstanceID = D.InstanceID
			AND CA.AlertType = D.AlertType
			AND CA.AlertKey = D.AlertKey
			AND CA.GroupID <> D.GroupID
			AND CA.ClosedDate >= D.ActiveSince
			AND CA.LastNotification >= D.ActiveSince
			AND ((D.IsResolved = 1 AND CA.IsResolved = 1)
				OR (D.IsResolved = 0 AND CA.IsAcknowledged = 1)
				)
			)
	)
