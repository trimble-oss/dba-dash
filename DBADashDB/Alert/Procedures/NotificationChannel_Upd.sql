CREATE PROC Alert.NotificationChannel_Upd(
	@ChannelName NVARCHAR(100),
	@DisableFrom DATETIME=NULL,
	@DisableTo DATETIME=NULL,
	@NotificationChannelTypeID INT,
	@ChannelDetails NVARCHAR(MAX),
	@NotificationChannelID INT,
	@AcknowledgedNotification BIT=0,
	@GroupIDs dbo.IDs READONLY, /* Groups the channel belongs to.  Default group (0) if empty */
	@EmailServerID INT=NULL
)
AS
SET XACT_ABORT ON
BEGIN TRAN

UPDATE Alert.NotificationChannel
SET NotificationChannelTypeID = @NotificationChannelTypeID,
	ChannelName = @ChannelName,
	DisableFrom = @DisableFrom,
	DisableTo = @DisableTo,
	ChannelDetails = @ChannelDetails,
	AcknowledgedNotification = @AcknowledgedNotification,
	EmailServerID = @EmailServerID
WHERE NotificationChannelID = @NotificationChannelID

EXEC Alert.NotificationChannelGroupMember_Upd @NotificationChannelID=@NotificationChannelID,@GroupIDs=@GroupIDs

COMMIT
