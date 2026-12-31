using System.Threading.Channels;
using CatsAndMouseApi.Enums;
using CatsAndMouseApi.Hubs;
using CatsAndMouseApi.Models;
using CatsAndMouseApi.Models.MessagesToClient;
using CatsAndMouseApi.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CatsAndMouseApi.Tests;

public sealed class GameListBroadcasterTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly StubHubContext _hub = new();
    private readonly GameService _games;
    private readonly GameListBroadcaster _broadcaster;

    public GameListBroadcasterTests()
    {
        _games = new GameService(_time);
        _broadcaster = new GameListBroadcaster(_games, _hub, _time, LoggerFactory.Create(logging => logging.AddProvider(_logs)).CreateLogger<GameListBroadcaster>());
    }

    [Fact]
    public async Task First_change_goes_out_at_once_and_those_that_follow_go_out_together()
    {
        await _broadcaster.StartAsync(TestContext.Current.CancellationToken);

        // The clock stands still, so nothing here waited for the merge window.
        CreateGame("user-0");
        Assert.Single(await _hub.NextListAsync());

        for (var i = 1; i <= 5; i++)
        {
            CreateGame($"user-{i}");
        }

        await AssertNothingIsSentAsync();
        Assert.Equal(6, (await NextListAsTimePassesAsync()).Length);

        _time.Advance(GameListBroadcaster.MergeWindow);
        await AssertNothingIsSentAsync();
    }

    [Fact]
    public async Task Client_that_stopped_reading_does_not_hold_back_later_lists()
    {
        _hub.Send = () => new TaskCompletionSource().Task;
        await _broadcaster.StartAsync(TestContext.Current.CancellationToken);

        CreateGame("user-1");
        Assert.Single(await _hub.NextListAsync());
        CreateGame("user-2");

        Assert.Equal(2, (await NextListAsTimePassesAsync()).Length);
    }

    [Fact]
    public async Task Failed_broadcast_is_logged_and_the_next_one_still_goes_out()
    {
        _hub.Send = () => throw new InvalidOperationException("boom");
        await _broadcaster.StartAsync(TestContext.Current.CancellationToken);

        CreateGame("user-1");
        await _hub.NextListAsync();
        _hub.Send = () => Task.CompletedTask;
        CreateGame("user-2");

        Assert.Equal(2, (await NextListAsTimePassesAsync()).Length);
        Assert.Equal("boom", Assert.Single(_logs.Entries, entry => entry.Level == LogLevel.Error).Exception?.Message);
    }

    public async ValueTask DisposeAsync()
    {
        await _broadcaster.StopAsync(CancellationToken.None);
        _broadcaster.Dispose();
    }

    private void CreateGame(string userId)
    {
        _games.RegisterConnection($"{userId}-connection", userId);
        _games.CreateGame($"{userId}-connection", new CreateGameModel { UserName = userId, TeamId = TeamEnum.Cats });
    }

    /// <summary>The next list, moving the clock on until it comes: the broadcaster may not be waiting on it yet.</summary>
    private async Task<GameListItem[]> NextListAsTimePassesAsync()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            if (_hub.Lists.TryRead(out var list))
            {
                return list;
            }

            _time.Advance(GameListBroadcaster.MergeWindow);
            await Task.Delay(5, timeout.Token);
        }
    }

    private async Task AssertNothingIsSentAsync()
    {
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(_hub.Lists.TryRead(out _));
    }

    /// <summary>Records the lists sent to everyone but their creators, whose own copies it ignores.</summary>
    private sealed class StubHubContext : IHubContext<GameHub>, IHubClients
    {
        private readonly Channel<GameListItem[]> _lists = Channel.CreateUnbounded<GameListItem[]>();

        public Func<Task> Send { get; set; } = () => Task.CompletedTask;
        public ChannelReader<GameListItem[]> Lists => _lists.Reader;
        public IHubClients Clients => this;
        IGroupManager IHubContext<GameHub>.Groups => throw new NotSupportedException();
        public IClientProxy All => throw new NotSupportedException();

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new StubClientProxy(message =>
        {
            _lists.Writer.TryWrite(message.GameList);
            return Send();
        });

        public IClientProxy Client(string connectionId) => new StubClientProxy(_ => Task.CompletedTask);
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        public async Task<GameListItem[]> NextListAsync()
        {
            using var timeout = new CancellationTokenSource(Timeout);
            return await _lists.Reader.ReadAsync(timeout.Token);
        }
    }

    private sealed class StubClientProxy(Func<GameListMessage, Task> send) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Assert.Equal(ClientMethodNames.GameList, method);
            return send(Assert.IsType<GameListMessage>(Assert.Single(args)));
        }
    }
}
