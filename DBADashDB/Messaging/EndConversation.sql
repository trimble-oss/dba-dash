CREATE PROC Messaging.EndConversation(
	@ConversationHandle UNIQUEIDENTIFIER
)
WITH EXECUTE AS OWNER
AS
/*
	Ends a conversation with the service once its last reply has been received.  Runs as owner, as only the owner of a conversation can end it,
	and Messaging.SendMessageFromGUIToService starts them as the owner of the database.  Without this, each one that a Messaging member starts
	stays in sys.conversation_endpoints until Messaging.Cleanup ends it, a day after it expired.
*/
SET NOCOUNT ON
IF EXISTS(
	SELECT 1
	FROM sys.conversation_endpoints
	WHERE conversation_handle = @ConversationHandle
	AND is_initiator = 1
	AND far_service LIKE '//dbadash.com/DBADashService/ComsTarget%'
	)
BEGIN
	END CONVERSATION @ConversationHandle
END
