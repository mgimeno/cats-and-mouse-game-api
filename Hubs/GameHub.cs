using CatsAndMouseApi.Models;
using CatsAndMouseApi.Models.MessagesToClient;
using CatsAndMouseApi.Services;
using Microsoft.AspNetCore.SignalR;

namespace CatsAndMouseApi.Hubs;

/// <summary>
/// The SignalR surface the UI calls. Method names and parameter shapes are the client contract.
/// All state and rules live in <see cref="GameService"/>; each method hands the caller's
/// connection to it and delivers the messages it returns. A change to the waiting games reaches
/// everyone through <see cref="GameListBroadcaster"/> instead, so no call here waits for that.
/// </summary>
public sealed class GameHub(GameService games) : Hub
{
    /// <summary>
    /// Liveness probe for clients returning from the background. A page that was
    /// frozen can come back holding a socket the OS already tore down, which still
    /// reports itself as connected; only a completed round trip proves otherwise.
    /// </summary>
    /// <remarks>
    /// Must stay free of side effects and must not push any message. Callers invoke
    /// it on every return to the foreground, so anything done here runs constantly.
    /// </remarks>
    public Task Ping() => Task.CompletedTask;

    public async Task RegisterConnection(string userId)
    {
        var gameListVersion = games.GameListVersion;
        await Clients.SendAsync(games.RegisterConnection(Context.ConnectionId, userId));
        games.BroadcastGameListIfChangedSince(gameListVersion);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await Clients.SendAsync(games.Disconnect(Context.ConnectionId));
        await base.OnDisconnectedAsync(exception);
    }

    public Task<GameListItem> CreateGame(CreateGameModel model)
    {
        return Task.FromResult(games.CreateGame(Context.ConnectionId, model));
    }

    public Task<GameListItem?> GetWaitingGame(GameIdModel model)
    {
        return Task.FromResult(games.GetWaitingGame(Context.ConnectionId, model));
    }

    public Task JoinGame(JoinGameModel model)
    {
        return Clients.SendAsync(games.JoinGame(Context.ConnectionId, model));
    }

    public Task Move(MoveFigureModel model)
    {
        return Clients.SendAsync(games.Move(Context.ConnectionId, model));
    }

    public Task CancelGameThatHasNotStarted(CancelGameModel model)
    {
        games.CancelGameThatHasNotStarted(Context.ConnectionId, model);
        return Task.CompletedTask;
    }

    public Task SendInProgressGameStatusToCaller()
    {
        return Clients.SendAsync(games.GetInProgressGameStatus(Context.ConnectionId));
    }

    public Task SendWhetherHasInProgressGameToCaller()
    {
        return Clients.SendAsync(games.GetHasInProgressGame(Context.ConnectionId));
    }

    public Task SendChatMessage(ChatLineSentByClientModel model)
    {
        return Clients.SendAsync(games.SendChatMessage(Context.ConnectionId, model));
    }

    public Task ExitGame(GameIdModel model)
    {
        return Clients.SendAsync(games.ExitGame(Context.ConnectionId, model));
    }

    public Task Surrender()
    {
        return Clients.SendAsync(games.Surrender(Context.ConnectionId));
    }

    public Task PlayerWantsToRematch(GameIdModel model)
    {
        return Clients.SendAsync(games.PlayerWantsToRematch(Context.ConnectionId, model));
    }

    // The client calls it by this exact name, "Async" included.
    public async Task SendGamesAwaitingForSecondPlayerToCallerAsync()
    {
        var gameListVersion = games.GameListVersion;
        await Clients.SendAsync(games.GetGameList(Context.ConnectionId));
        games.BroadcastGameListIfChangedSince(gameListVersion);
    }
}
