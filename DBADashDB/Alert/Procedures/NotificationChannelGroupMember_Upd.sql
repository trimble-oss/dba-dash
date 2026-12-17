CREATE PROC Alert.NotificationChannelGroupMember_Upd(
	@NotificationChannelID INT,
	@GroupIDs dbo.IDs READONLY
)
AS
/*
	Sets the groups a channel belongs to.  With no groups it goes in the default group (0), so a channel is never left without any alerts.
	Called by Alert.NotificationChannel_Add & Alert.NotificationChannel_Upd
*/
SET NOCOUNT ON
SET XACT_ABORT ON
DECLARE @Groups dbo.IDs
INSERT INTO @Groups(ID)
SELECT ID
FROM @GroupIDs
UNION
SELECT 0
WHERE NOT EXISTS(SELECT 1 FROM @GroupIDs)

BEGIN TRAN

DELETE GM
FROM Alert.NotificationChannelGroupMember GM
WHERE GM.NotificationChannelID = @NotificationChannelID
AND NOT EXISTS(SELECT 1
			FROM @Groups G
			WHERE G.ID = GM.GroupID
			)

INSERT INTO Alert.NotificationChannelGroupMember(NotificationChannelID,GroupID)
SELECT @NotificationChannelID,G.ID
FROM @Groups G
WHERE NOT EXISTS(SELECT 1
			FROM Alert.NotificationChannelGroupMember GM
			WHERE GM.NotificationChannelID = @NotificationChannelID
			AND GM.GroupID = G.ID
			)

COMMIT
