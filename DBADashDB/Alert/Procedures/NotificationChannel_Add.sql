CREATE PROC Alert.NotificationChannel_Add(
	@ChannelName NVARCHAR(100),
	@DisableFrom DATETIME=NULL,
	@DisableTo DATETIME=NULL,
	@NotificationChannelTypeID INT,
	@ChannelDetails NVARCHAR(MAX),
	@AcknowledgedNotification BIT=0,
	@GroupIDs dbo.IDs READONLY, /* Groups the channel belongs to.  Default group (0) if empty */
	@EmailServerID INT=NULL,
	@NotificationChannelID INT OUT
)
AS
SET XACT_ABORT ON
BEGIN TRAN

INSERT INTO Alert.NotificationChannel(	
	NotificationChannelTypeID,
	ChannelName,
	DisableFrom,
	DisableTo,
	ChannelDetails,
	AcknowledgedNotification,
	EmailServerID
	)
VALUES(@NotificationChannelTypeID,@ChannelName,@DisableFrom,@DisableTo,@ChannelDetails,@AcknowledgedNotification,@EmailServerID);

SET @NotificationChannelID = SCOPE_IDENTITY();

EXEC Alert.NotificationChannelGroupMember_Upd @NotificationChannelID=@NotificationChannelID,@GroupIDs=@GroupIDs

COMMIT
GO

