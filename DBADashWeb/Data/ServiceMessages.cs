using DBADash.Messaging;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text;

namespace DBADashWeb.Data;

/// <summary>
/// Sends messages to the DBA Dash service through the repository, and waits for the replies.  Whoever has the ID of a message can read its replies
/// or cancel it, so they stay on the server.  It checks nothing about who is asking: <see cref="InstanceMessenger"/> does.
/// </summary>
public sealed class ServiceMessages(RepositoryConnections connections, TimeProvider time, ILogger<ServiceMessages> logger)
{
    /// <summary>How long to wait at a time.  Each wait has a connection to the repository</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    /// <summary>How long after a message expires to still expect to be told that it did</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);

    /// <summary>How long the service has to finish with a message that nobody is waiting for</summary>
    private static readonly TimeSpan FinishWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How many can be finished with at once, for everyone.  Nobody is waiting for these, so they aren't part of <see cref="WorkLimits"/>, and
    /// with the service stopped they would otherwise add up until they used all of the connections to the repository.
    /// </summary>
    internal const int MaxFinishing = 10;

    /// <summary>How long one of them waits before it lets another have a turn</summary>
    private static readonly TimeSpan FinishingTurn = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim finishing = new(MaxFinishing);

    /// <param name="databaseUser">Who to send it as</param>
    /// <param name="cancels">Whether to have the service stop if nobody is waiting any more, or let it finish</param>
    /// <returns>The service's last reply: that it is done, a warning or why it failed</returns>
    public async Task<ResponseMessage> AskAsync(string databaseUser, int importAgentID, MessageBase message, bool cancels, Action<string>? progress, CancellationToken token)
    {
        if (message.Id == Guid.Empty) message.Id = Guid.NewGuid();
        await SendAsync(databaseUser, importAgentID, message, token);
        var isEnded = false;
        try
        {
            var until = time.GetUtcNow() + TimeSpan.FromSeconds(message.Lifetime) + Grace;
            while (time.GetUtcNow() < until)
            {
                if (await ReceiveAsync(databaseUser, message.Id, MaxWait, token) is not { } received) continue;
                switch (received.Type)
                {
                    case MessageProcessing.ReplyMessageType:
                        var reply = ResponseMessage.Deserialize(received.Body);
                        if (reply.Type != ResponseMessage.ResponseTypes.Progress) return reply;
                        progress?.Invoke(reply.Message);
                        break;
                    case MessageProcessing.EndDialogMessageType or MessageProcessing.ErrorMessageType:
                        isEnded = true;
                        await EndAsync(databaseUser, received.Handle);
                        throw NoReply(received.Type == MessageProcessing.ErrorMessageType ? received.Body : null, message.Id);
                }
            }
            throw NoReply(null, message.Id);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (cancels) _ = CancelAsync(databaseUser, importAgentID, message);
            throw new OperationCanceledException(token);
        }
        finally
        {
            // The service ends the conversation after its last reply, which nobody needs to wait for
            if (!isEnded) _ = FinishAsync(databaseUser, message.Id, TimeSpan.FromSeconds(message.Lifetime) + FinishWithin);
        }
    }

    private NoReplyException NoReply(byte[]? error, Guid id)
    {
        logger.LogWarning("There was no reply to message {MessageId}: {Error}", id, error == null ? "it wasn't answered" : MessageProcessing.ServiceBrokerXMLErrorToSimpleString(Encoding.Unicode.GetString(error)));
        return new NoReplyException("The DBA Dash service didn't answer.  Check that it is running, and that messaging is enabled in it.");
    }

    private async Task SendAsync(string databaseUser, int importAgentID, MessageBase message, CancellationToken token)
    {
        await using var open = await connections.OpenAsync(databaseUser, token);
        await using var command = new SqlCommand("Messaging.SendMessageFromGUIToService", open.Connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("@DBADashAgentID", importAgentID);
        command.Parameters.Add("@Payload", SqlDbType.VarBinary, -1).Value = message.Serialize();
        command.Parameters.AddWithValue("@ConversationGroup", message.Id);
        command.Parameters.AddWithValue("@InitDlgHandle", Guid.NewGuid());
        command.Parameters.AddWithValue("@Lifetime", message.Lifetime);
        await command.ExecuteNonQueryAsync(token);
    }

    private sealed record Received(Guid Handle, string Type, byte[]? Body);

    /// <returns>Null if there is nothing yet</returns>
    private async Task<Received?> ReceiveAsync(string databaseUser, Guid id, TimeSpan wait, CancellationToken token)
    {
        await using var open = await connections.OpenAsync(databaseUser, token);
        await using var command = new SqlCommand("Messaging.ReceiveReplyFromServiceToGUI", open.Connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = (int)wait.TotalSeconds + 30 };
        command.Parameters.AddWithValue("@ConversationGroupID", id);
        command.Parameters.AddWithValue("@Timeout", (int)wait.TotalMilliseconds);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new Received((Guid)reader["conversation_handle"], (string)reader["message_type_name"], reader["message_body"] as byte[]) : null;
    }

    private async Task EndAsync(string databaseUser, Guid handle)
    {
        try
        {
            await using var open = await connections.OpenAsync(databaseUser, CancellationToken.None);
            await using var command = new SqlCommand("Messaging.EndConversation", open.Connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue("@ConversationHandle", handle);
            await command.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't end conversation {Handle}", handle);
        }
    }

    /// <summary>Asks the service to stop working on a message.  Nobody needs to know whether it did.</summary>
    private async Task CancelAsync(string databaseUser, int importAgentID, MessageBase message)
    {
        try
        {
            var cancel = new CancellationMessage { Id = Guid.NewGuid(), CancelMessageId = message.Id, CollectAgent = message.CollectAgent, ImportAgent = message.ImportAgent, Lifetime = 60 };
            await SendAsync(databaseUser, importAgentID, cancel, CancellationToken.None);
            await FinishAsync(databaseUser, cancel.Id, TimeSpan.FromSeconds(cancel.Lifetime) + FinishWithin);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't cancel message {MessageId}", message.Id);
        }
    }

    /// <summary>Takes what is left of a conversation out of the queue, and ends it.  They take turns if there are many.</summary>
    private async Task FinishAsync(string databaseUser, Guid id, TimeSpan within)
    {
        try
        {
            var until = time.GetUtcNow() + within;
            while (time.GetUtcNow() < until)
            {
                await finishing.WaitAsync();
                try
                {
                    if (await ReceiveAsync(databaseUser, id, FinishingTurn, CancellationToken.None) is not { } received || received.Type == MessageProcessing.ReplyMessageType) continue;
                    await EndAsync(databaseUser, received.Handle);
                    return;
                }
                finally
                {
                    finishing.Release();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't finish with message {MessageId}", id);
        }
    }
}

/// <summary>Why something couldn't be done on an instance, for whoever asked for it</summary>
public class MessageException(string message) : Exception(message);

/// <summary>The service didn't say how it went</summary>
public sealed class NoReplyException(string message) : MessageException(message);
