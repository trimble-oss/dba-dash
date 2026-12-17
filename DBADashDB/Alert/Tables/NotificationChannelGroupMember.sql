/*
	The groups each notification channel belongs to.  A channel receives the alerts of every group it's in, so one alert can reach several teams
	by adding each team's channel to a shared group.  Every channel is in at least 1 group: the default group (0) unless others are chosen.
*/
CREATE TABLE Alert.NotificationChannelGroupMember(
	NotificationChannelID INT NOT NULL,
	GroupID INT NOT NULL,
	CONSTRAINT PK_NotificationChannelGroupMember PRIMARY KEY(NotificationChannelID,GroupID),
	CONSTRAINT FK_NotificationChannelGroupMember_NotificationChannel FOREIGN KEY(NotificationChannelID) REFERENCES Alert.NotificationChannel(NotificationChannelID),
	CONSTRAINT FK_NotificationChannelGroupMember_NotificationChannelGroup FOREIGN KEY(GroupID) REFERENCES Alert.NotificationChannelGroup(GroupID)
)
