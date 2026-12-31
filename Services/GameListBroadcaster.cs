using CatsAndMouseApi.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace CatsAndMouseApi.Services;

/// <summary>
/// Pushes the waiting games to whoever may be looking at them, when they change. Being the only
/// sender of that broadcast keeps it in order: when each hub call sent its own, two changes at the
/// same moment could reach a client the wrong way round and leave it with the older list. It also
/// means no player's call waits for every other client to be written to.
/// </summary>
public sealed class GameListBroadcaster(
    GameService games,
    IHubContext<GameHub> hub,
    TimeProvider timeProvider,
    ILogger<GameListBroadcaster> logger) : BackgroundService
{
    // The first change goes out at once, and those that follow within this time go out together, so
    // the cost is four lists a second at most however many games come and go.
    public static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(250);

    // A client that has stopped reading keeps its write pending for ten seconds, until SignalR drops
    // it. Everyone else has their copy by then, so the next list does not wait for all of that. It
    // does wait a little: a network that is behind should get fewer lists, not a queue of them.
    public static readonly TimeSpan SlowClientPatience = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await games.GameListChanges.ReadAsync(stoppingToken);

            try
            {
                await BroadcastAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // An exception that leaves here stops the host, and every game with it.
                logger.LogError(exception, "The list of waiting games could not be sent");
            }

            await Task.Delay(MergeWindow, timeProvider, stoppingToken);
        }
    }

    private async Task BroadcastAsync(CancellationToken stoppingToken)
    {
        var sends = hub.Clients.SendAsync(games.BuildGameListBroadcast());
        await Task.WhenAny(sends, Task.Delay(SlowClientPatience, timeProvider, stoppingToken));
    }
}
