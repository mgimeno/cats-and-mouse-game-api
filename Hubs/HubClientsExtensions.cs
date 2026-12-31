using CatsAndMouseApi.Services;
using Microsoft.AspNetCore.SignalR;

namespace CatsAndMouseApi.Hubs;

public static class HubClientsExtensions
{
    /// <summary>
    /// Delivers the messages, to each connection in this order: a client has to see GameStart before
    /// the GameStatus that follows it, and chat lines in the order they were said.
    /// </summary>
    /// <remarks>
    /// All are started before any is awaited. A connection takes its messages in the order they are
    /// started, even while an earlier one is pending, so nothing is gained by waiting in between.
    /// It would only let a player whose phone has stopped reading hold back the other's own move.
    /// </remarks>
    public static Task SendAsync(this IHubClients<IClientProxy> clients, IReadOnlyList<ClientMessage> messages)
    {
        if (messages.Count == 1)
        {
            return clients.SendAsync(messages[0]);
        }

        var sends = new Task[messages.Count];
        for (var i = 0; i < sends.Length; i++)
        {
            sends[i] = clients.SendAsync(messages[i]);
        }

        return Task.WhenAll(sends);
    }

    /// <remarks>
    /// Listed recipients are sent to one by one, not with <c>Clients(connectionIds)</c>: that walks
    /// every connection to the server, asking of each whether it is on the list, where
    /// <c>Client(connectionId)</c> is a dictionary lookup. Writing the JSON once per recipient is
    /// cheap beside that walk, since a message has two or so.
    /// </remarks>
    private static Task SendAsync(this IHubClients<IClientProxy> clients, ClientMessage message)
    {
        var connectionIds = message.ConnectionIds;
        if (message.Audience == ClientMessageAudience.AllExcept)
        {
            return clients.AllExcept(connectionIds).SendAsync(message.MethodName, message.Message);
        }

        if (connectionIds.Count == 1)
        {
            return clients.Client(connectionIds[0]).SendAsync(message.MethodName, message.Message);
        }

        var sends = new Task[connectionIds.Count];
        for (var i = 0; i < sends.Length; i++)
        {
            sends[i] = clients.Client(connectionIds[i]).SendAsync(message.MethodName, message.Message);
        }

        return Task.WhenAll(sends);
    }
}
