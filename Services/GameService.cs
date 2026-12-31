using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using CatsAndMouseApi.Enums;
using CatsAndMouseApi.Hubs;
using CatsAndMouseApi.Models;
using CatsAndMouseApi.Models.MessagesToClient;
using Microsoft.AspNetCore.SignalR;

namespace CatsAndMouseApi.Services;

/// <summary>
/// Every game and every registered connection, in memory. A singleton: hubs are created per
/// invocation, so the state lives here and the hub stays a thin transport. Each operation runs
/// under one lock and returns the messages it produced; the hub sends them after the lock is
/// released, so no client I/O ever happens while the lock is held. A change to the waiting games
/// is only signalled here: <see cref="GameListBroadcaster"/> sends the new list to everyone. A rule
/// violation is a <see cref="HubException"/>, whose message the caller receives.
/// </summary>
public sealed class GameService
{
    public const int MaxChatMessageLength = 1000;

    // A game takes about 2 KB, and 0.2 MB more once its feed is full of the longest chat lines. So
    // this bounds the store at about half a gigabyte, whatever clients do.
    public const int MaxStoredGames = 2_000;

    // The game list goes to every connected client whenever it changes, and each creator gets a
    // copy of their own. Capping it bounds that work at a few thousand items per change however
    // many games are waiting, where a full store of them would cost millions. A hundred is far more
    // than anyone scrolls through to pick an opponent.
    public const int MaxListedGames = 100;

    // The UI caps names at 10 characters. The server cannot trust that, and a name is broadcast to
    // every connected client in the game list, so it gets a generous cap of its own.
    public const int MaxUserNameLength = 32;

    // The UI sends a 36-character UUID. Every registered id is held in memory for as long as its
    // connection lives, so anything far longer is not a real client.
    public const int MaxUserIdLength = 64;

    public static readonly TimeSpan WaitingGameLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FinishedGameLifetime = TimeSpan.FromHours(2);
    public static readonly TimeSpan InactiveGameLifetime = TimeSpan.FromHours(12);

    // For a game that none of its players is connected to any more. Long enough to come back from a
    // locked phone or a lost signal, and short enough that games people walk out on do not pile up.
    public static readonly TimeSpan AbandonedGameLifetime = TimeSpan.FromMinutes(15);

    // Lifetimes are minutes to hours long, so this keeps expiry exact to well within them.
    public static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(15);

    private const int GameIdLength = 5;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, GameModel> _games = [with(StringComparer.Ordinal)];

    // Each user's latest game, so that finding it does not walk every game on every message. It is
    // the only one that can be waiting or being played, since a user has one such game at most. The
    // entry stays when the game ends, until the user's next game or its removal: check its state.
    private readonly Dictionary<string, GameModel> _latestGames = [with(StringComparer.Ordinal)];

    // One slot: a change signalled while another waits to be picked up is the same news, because the
    // list is built after the slot is emptied and so holds both.
    private readonly Channel<bool> _gameListChanges = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private readonly ConnectionMapping<string> _connections = new();

    // Only held on to: a timer that nothing refers to can be collected, and then it stops.
    private readonly ITimer _pruneTimer;

    private long _gameListVersion;

    public GameService(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;

        // On a timer and not on the next call, which on a quiet server may be hours away: a player
        // whose waiting game has expired would meanwhile sit and wait for nobody.
        _pruneTimer = timeProvider.CreateTimer(_ => PruneExpiredGames(), state: null, PruneInterval, PruneInterval);
    }

    /// <summary>Readable once the waiting games have changed since the last read.</summary>
    public ChannelReader<bool> GameListChanges => _gameListChanges.Reader;

    /// <summary>Goes up with every change to the waiting games.</summary>
    public long GameListVersion => Volatile.Read(ref _gameListVersion);

    /// <summary>
    /// To be called once a list meant for one client is written, with the version from before it was
    /// read. A change in between may have been broadcast already, and that client is then left with
    /// the older list, which arrived last. Broadcasting again puts it right.
    /// </summary>
    public void BroadcastGameListIfChangedSince(long version)
    {
        if (GameListVersion != version)
        {
            _gameListChanges.Writer.TryWrite(true);
        }
    }

    public IReadOnlyList<ClientMessage> RegisterConnection(string connectionId, string? userId)
    {
        userId = NormalizeUserId(userId);
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            // Registering has to happen under the same lock that guards the feed read below.
            // Outside it, a message sent in between would be broadcast to this brand new connection
            // *and* appear in the replay it is about to receive, showing up twice in the chat.
            var connectionCount = _connections.Add(userId, connectionId);

            if (FindInProgressGameForUser(userId) is { } game)
            {
                var player = GetRequiredPlayer(game, userId);
                messages.Add(BuildGameStatusMessage(game, player, [connectionId]));
                AddFeedReplay(messages, game, connectionId);

                if (connectionCount == 1)
                {
                    AddConnectionStatusChanged(messages, game, player, isConnected: true);
                }

                messages.Add(BuildHasInProgressGameMessage(connectionId, hasInProgressGame: true));
            }
            else
            {
                if (connectionCount == 1 && HasWaitingGameCreatedBy(userId))
                {
                    // Its creator is back, so it is on offer again.
                    SignalGameListChange();
                }

                messages.Add(BuildGameListMessageForUser(userId, connectionId));

                if (FindGameOnScreen(userId) is { } finishedGame)
                {
                    // The player may be reconnecting from the end of that game. The UI closes that
                    // screen on hearing that no game is in progress, so it is not told; the screen
                    // asks for its game itself.
                    AddFeedReplay(messages, finishedGame, connectionId);
                }
                else
                {
                    messages.Add(BuildHasInProgressGameMessage(connectionId, hasInProgressGame: false));
                }
            }
        }

        return messages;
    }

    public IReadOnlyList<ClientMessage> Disconnect(string connectionId)
    {
        lock (_lock)
        {
            var result = _connections.RemoveConnection(connectionId);
            if (result is null || result.HasOtherActiveConnections)
            {
                return [];
            }

            List<ClientMessage> messages = [];
            var userId = result.Key;
            if (_latestGames.TryGetValue(userId, out var game))
            {
                if (game.IsWaitingForSecondPlayer())
                {
                    // Not cancelled, only taken off the list until its creator is back. A moment
                    // without signal looks the same from here as a closed page, and that page would
                    // go on saying that it waits for an opponent.
                    game.Touch();
                    SignalGameListChange();
                }
                else if (game.IsGameInProgress())
                {
                    AddConnectionStatusChanged(messages, game, GetRequiredPlayer(game, userId), isConnected: false);
                }
            }

            return messages;
        }
    }

    /// <summary>The new game as its creator sees it.</summary>
    public GameListItem CreateGame(string connectionId, CreateGameModel model)
    {
        ThrowIfMissing(model);

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);
            var userName = NormalizeUserName(model.UserName);
            ValidateTeam(model.TeamId);

            if (HasWaitingGameCreatedBy(userId))
            {
                throw new HubException("You are already creating another game");
            }

            if (FindInProgressGameForUser(userId) is not null)
            {
                throw new HubException("You are already playing another game");
            }

            var game = AddNewGame(model.GamePassword);
            game.SetFirstPlayer(model.TeamId, userName, userId);
            _latestGames[userId] = game;

            SignalGameListChange();
            return BuildGameListItem(game, includeUserId: true);
        }
    }

    public IReadOnlyList<ClientMessage> JoinGame(string connectionId, JoinGameModel model)
    {
        ThrowIfMissing(model);
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);
            var userName = NormalizeUserName(model.UserName);
            var gameId = NormalizeRequired(model.GameId, "Game id is required");

            if (!_games.TryGetValue(gameId, out var game))
            {
                throw new HubException("Game does not exist");
            }

            if (game.IsPasswordProtected() && !PasswordMatches(game.Password!, model.GamePassword))
            {
                throw new HubException("Game password is invalid");
            }

            if (!game.IsWaitingForSecondPlayer())
            {
                throw new HubException("Game is in progress or over");
            }

            if (string.Equals(game.Players[0].UserId, userId, StringComparison.Ordinal))
            {
                throw new HubException("You cannot join your own game");
            }

            if (FindInProgressGameForUser(userId) is not null)
            {
                throw new HubException("You are already playing another game");
            }

            // Otherwise somebody could join that one too, and this user would be in two games.
            CancelWaitingGameCreatedBy(userId);

            game.SetSecondPlayer(userName, userId);
            game.Start();
            _latestGames[userId] = game;

            messages.Add(ClientMessage.To(GetConnectionsOfPlayers(game), ClientMethodNames.GameStart, GameStartMessage.Instance));
            AddGameStatusForAllPlayers(messages, game);
            SignalGameListChange();

            var creator = game.Players[0];
            if (!_connections.HasConnections(creator.UserId))
            {
                // They shared the link and are not back yet. This says why nobody answers.
                AddConnectionStatusChanged(messages, game, creator, isConnected: false);
            }
        }

        return messages;
    }

    public IReadOnlyList<ClientMessage> Move(string connectionId, MoveFigureModel model)
    {
        ThrowIfMissing(model);
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            var game = GetRequiredInProgressGame(userId);
            var player = GetRequiredPlayer(game, userId);
            if (!player.IsTheirTurn)
            {
                throw new HubException("It's not your turn");
            }

            var figure = GameModel.GetPlayerFigure(player, model.FigureId) ?? throw new HubException("Figure does not exist");
            if (!figure.CanMoveTo(model.RowIndex, model.ColumnIndex))
            {
                throw new HubException("This figure cannot be moved to that position");
            }

            game.Move(figure, model.RowIndex, model.ColumnIndex);
            if (!game.IsGameOver())
            {
                game.SetNextTurn();
            }

            AddGameStatusForAllPlayers(messages, game);
        }

        return messages;
    }

    public void CancelGameThatHasNotStarted(string connectionId, CancelGameModel model)
    {
        ThrowIfMissing(model);

        lock (_lock)
        {
            var currentUserId = GetRequiredUserId(connectionId);
            var modelUserId = NormalizeRequired(model.UserId, "User id is required");
            if (!string.Equals(currentUserId, modelUserId, StringComparison.Ordinal))
            {
                throw new HubException("You cannot cancel another player's game");
            }

            var gameId = NormalizeRequired(model.GameId, "Game id is required");

            if (_games.TryGetValue(gameId, out var game) &&
                game.IsWaitingForSecondPlayer() &&
                game.GetPlayerByUserId(currentUserId) is not null)
            {
                RemoveGame(game, signalListChange: model.SendAwaitingGamesToAllClients);
            }
        }
    }

    /// <summary>The game the caller has on screen as they see it, or that they have none.</summary>
    public IReadOnlyList<ClientMessage> GetInProgressGameStatus(string connectionId)
    {
        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            return FindGameOnScreen(userId) is { } game
                ? [BuildGameStatusMessage(game, GetRequiredPlayer(game, userId), [connectionId])]
                : [BuildHasInProgressGameMessage(connectionId, hasInProgressGame: false)];
        }
    }

    public IReadOnlyList<ClientMessage> GetHasInProgressGame(string connectionId)
    {
        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            return [BuildHasInProgressGameMessage(connectionId, FindInProgressGameForUser(userId) is not null)];
        }
    }

    public IReadOnlyList<ClientMessage> GetGameList(string connectionId)
    {
        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            return [BuildGameListMessageForUser(userId, connectionId)];
        }
    }

    /// <summary>
    /// The waiting game a shared link leads to, or null when there is none. The list is not enough
    /// for that: it is capped, and it leaves out a game while its creator is away, which on a phone
    /// is where sending somebody the link takes them.
    /// </summary>
    public GameListItem? GetWaitingGame(string connectionId, GameIdModel model)
    {
        ThrowIfMissing(model);

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);
            var gameId = NormalizeRequired(model.GameId, "Game id is required");

            return _games.TryGetValue(gameId, out var game) && game.IsWaitingForSecondPlayer()
                ? BuildGameListItem(game, includeUserId: IsCreatedBy(game, userId))
                : null;
        }
    }

    public IReadOnlyList<ClientMessage> SendChatMessage(string connectionId, ChatLineSentByClientModel model)
    {
        ThrowIfMissing(model);
        var messageText = Truncate(NormalizeRequired(model.Message, "Message is required"), MaxChatMessageLength);

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            var game = GetRequiredGameForUser(model.GameId, userId);
            var player = GetRequiredPlayer(game, userId);

            var message = new ChatMessage(game.Id, new ChatLineModel(player.Name, player.TeamId, messageText));
            game.AddToFeed(message);

            return [ClientMessage.To(GetConnectionsOfPlayers(game), ClientMethodNames.ChatMessage, message)];
        }
    }

    public IReadOnlyList<ClientMessage> ExitGame(string connectionId, GameIdModel model)
    {
        ThrowIfMissing(model);
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            // It may have expired, or made room for another, with its result still on screen. The
            // player is out of it already, and an error would leave them an exit that never works.
            if (!_games.ContainsKey(NormalizeRequired(model.GameId, "Game id is required")))
            {
                return [];
            }

            var game = GetRequiredGameForUser(model.GameId, userId);
            var playerWhoLeft = GetRequiredPlayer(game, userId);
            var opponentPlayer = game.GetOpponentPlayer(playerWhoLeft) ?? throw new HubException("Opponent does not exist");

            var message = new PlayerHasLeftGameMessage(game.Id, playerWhoLeft.Name, playerWhoLeft.TeamId);
            game.AddToFeed(message);

            var opponentConnections = _connections.GetConnectionsByKey(opponentPlayer.UserId);
            messages.Add(ClientMessage.To(opponentConnections, ClientMethodNames.PlayerHasLeftGame, message));

            game.PlayerLeft(playerWhoLeft);

            if (!opponentPlayer.HasUserLeftTheGame)
            {
                messages.Add(BuildGameStatusMessage(game, opponentPlayer, opponentConnections));
            }
        }

        return messages;
    }

    public IReadOnlyList<ClientMessage> Surrender(string connectionId)
    {
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            var game = GetRequiredInProgressGame(userId);
            var playerWhoSurrenders = GetRequiredPlayer(game, userId);

            var message = new PlayerHasSurrenderedMessage(game.Id, playerWhoSurrenders.Name, playerWhoSurrenders.TeamId);
            game.AddToFeed(message);
            messages.Add(ClientMessage.To(GetConnectionsOfPlayers(game), ClientMethodNames.PlayerHasSurrendered, message));

            game.PlayerSurrenders(playerWhoSurrenders);
            AddGameStatusForAllPlayers(messages, game);
        }

        return messages;
    }

    public IReadOnlyList<ClientMessage> PlayerWantsToRematch(string connectionId, GameIdModel model)
    {
        ThrowIfMissing(model);
        List<ClientMessage> messages = [];

        lock (_lock)
        {
            var userId = GetRequiredUserId(connectionId);

            var game = GetRequiredGameForUser(model.GameId, userId);
            if (!game.IsGameOver())
            {
                throw new HubException("Game is not over");
            }

            if (game.HasAnyPlayerLeft())
            {
                throw new HubException("Opponent has left");
            }

            var playerWhoWantsToRematch = GetRequiredPlayer(game, userId);
            var opponentPlayer = game.GetOpponentPlayer(playerWhoWantsToRematch) ?? throw new HubException("Opponent does not exist");

            // Once the rematch has started it is the game both are playing, and asking again is harmless.
            if (game.RematchGameId is null)
            {
                if (FindInProgressGameForUser(userId) is not null)
                {
                    throw new HubException("You are already playing another game");
                }

                if (FindInProgressGameForUser(opponentPlayer.UserId) is not null)
                {
                    throw new HubException("Opponent is playing another game");
                }
            }

            if (!playerWhoWantsToRematch.WantsToRematch)
            {
                game.PlayerWantsToRematch(playerWhoWantsToRematch);

                var message = new PlayerWantsRematchMessage(game.Id, playerWhoWantsToRematch.Name, playerWhoWantsToRematch.TeamId);
                game.AddToFeed(message);
                messages.Add(ClientMessage.To(GetConnectionsOfPlayers(game), ClientMethodNames.PlayerWantsRematch, message));
            }

            if (game.IsReadyForRematch() && game.RematchGameId is null)
            {
                CancelWaitingGameCreatedBy(userId);
                CancelWaitingGameCreatedBy(opponentPlayer.UserId);

                // Teams swap on a rematch, and the mouse moves first as always. There is always room
                // for it: the game it follows is over, so at worst that one makes way.
                var rematchGame = AddNewGame(gamePassword: null);
                rematchGame.SetFirstPlayer(GetOppositeTeam(playerWhoWantsToRematch.TeamId), playerWhoWantsToRematch.Name, playerWhoWantsToRematch.UserId);
                rematchGame.SetSecondPlayer(opponentPlayer.Name, opponentPlayer.UserId);
                rematchGame.Start();
                _latestGames[userId] = rematchGame;
                _latestGames[opponentPlayer.UserId] = rematchGame;
                game.RematchGameId = rematchGame.Id;

                AddGameStatusForAllPlayers(messages, rematchGame);
            }
        }

        return messages;
    }

    /// <summary>
    /// The waiting games, for every connection that may be showing them. Built from the state at the
    /// time of the call, so it covers every change signalled before it.
    /// </summary>
    /// <remarks>
    /// Each creator's connections get their own copy in which their own game carries their user id,
    /// which is how the UI recognises it; everyone else gets the list with every user id blank.
    /// Nobody gets it during a game: they cannot see it, on a slow network it would hold up their
    /// opponent's next move, and the UI asks for it when they come back to it.
    /// </remarks>
    public IReadOnlyList<ClientMessage> BuildGameListBroadcast()
    {
        List<ClientMessage> messages = [];
        List<string> connectionsToLeaveOut = [];
        GameListItem[] publicList;

        lock (_lock)
        {
            foreach (var game in _games.Values)
            {
                if (game.IsGameInProgress())
                {
                    connectionsToLeaveOut.AddRange(GetConnectionsOfPlayers(game));
                }
            }

            var waitingGames = GetWaitingGamesNewestFirst();
            publicList = new GameListItem[waitingGames.Count];
            for (var i = 0; i < publicList.Length; i++)
            {
                publicList[i] = BuildGameListItem(waitingGames[i], includeUserId: false);
            }

            for (var i = 0; i < publicList.Length; i++)
            {
                var creatorId = waitingGames[i].Players[0].UserId;
                var creatorConnections = _connections.GetConnectionsByKey(creatorId);
                var creatorList = (GameListItem[])publicList.Clone();
                creatorList[i] = publicList[i] with { UserId = creatorId };

                messages.Add(ClientMessage.To(creatorConnections, ClientMethodNames.GameList, new GameListMessage(creatorList)));
                connectionsToLeaveOut.AddRange(creatorConnections);
            }
        }

        // SignalR looks up every connection to the server in this list, so it has to be one that is
        // searched by hash. The keys of a dictionary are.
        var leftOut = new OrderedDictionary<string, bool>(connectionsToLeaveOut.Count, StringComparer.Ordinal);
        foreach (var connectionId in connectionsToLeaveOut)
        {
            leftOut[connectionId] = true;
        }

        messages.Add(ClientMessage.ToAllExcept(leftOut.Keys, ClientMethodNames.GameList, new GameListMessage(publicList)));
        return messages;
    }

    private GameModel AddNewGame(string? gamePassword)
    {
        MakeRoomForNewGame();

        string gameId;
        do
        {
            gameId = RandomNumberGenerator.GetHexString(GameIdLength, lowercase: true);
        }
        while (_games.ContainsKey(gameId));

        var game = new GameModel(gameId, gamePassword, _timeProvider);
        _games.Add(gameId, game);
        return game;
    }

    private GameModel? FindInProgressGameForUser(string userId)
    {
        return _latestGames.TryGetValue(userId, out var game) && game.IsGameInProgress() ? game : null;
    }

    /// <summary>
    /// The game the user has on screen: the one they are playing or, once it is over, the same one
    /// for as long as both players can still agree on a rematch there.
    /// </summary>
    private GameModel? FindGameOnScreen(string userId)
    {
        return _latestGames.TryGetValue(userId, out var game) && !game.IsWaitingForSecondPlayer() && !game.HasAnyPlayerLeft()
            ? game
            : null;
    }

    private GameModel GetRequiredInProgressGame(string userId)
    {
        return FindInProgressGameForUser(userId) ?? throw new HubException("Game does not exist");
    }

    private GameModel GetRequiredGameForUser(string? gameId, string userId)
    {
        gameId = NormalizeRequired(gameId, "Game id is required");

        return _games.TryGetValue(gameId, out var game) && game.GetPlayerByUserId(userId) is not null
            ? game
            : throw new HubException("Game does not exist");
    }

    private static PlayerModel GetRequiredPlayer(GameModel game, string userId)
    {
        return game.GetPlayerByUserId(userId) ?? throw new HubException("Player does not exist");
    }

    private string GetRequiredUserId(string connectionId)
    {
        return _connections.GetKeyByConnection(connectionId) ?? throw new HubException("Connection is not registered");
    }

    private bool HasWaitingGameCreatedBy(string userId)
    {
        return _latestGames.TryGetValue(userId, out var game) && game.IsWaitingForSecondPlayer();
    }

    private void CancelWaitingGameCreatedBy(string userId)
    {
        if (_latestGames.TryGetValue(userId, out var game) && game.IsWaitingForSecondPlayer())
        {
            RemoveGame(game);
        }
    }

    private void RemoveGame(GameModel game, bool signalListChange = true)
    {
        _games.Remove(game.Id);

        for (var i = 0; i < game.Players.Count; i++)
        {
            // Once the user has a newer game, the entry is that one's.
            var userId = game.Players[i].UserId;
            if (_latestGames.TryGetValue(userId, out var latestGame) && ReferenceEquals(latestGame, game))
            {
                _latestGames.Remove(userId);
            }
        }

        if (signalListChange && game.IsWaitingForSecondPlayer())
        {
            SignalGameListChange();
        }
    }

    private void SignalGameListChange()
    {
        _gameListVersion++;
        _gameListChanges.Writer.TryWrite(true);
    }

    private bool HasConnectedPlayer(GameModel game)
    {
        for (var i = 0; i < game.Players.Count; i++)
        {
            if (_connections.HasConnections(game.Players[i].UserId))
            {
                return true;
            }
        }

        return false;
    }

    private void PruneExpiredGames()
    {
        lock (_lock)
        {
            var now = _timeProvider.GetTimestamp();

            // Removing while enumerating is safe for Dictionary since .NET Core 3.0.
            foreach (var game in _games.Values)
            {
                if (IsExpired(game, now))
                {
                    RemoveGame(game);
                }
            }
        }
    }

    private bool IsExpired(GameModel game, long now)
    {
        return (game.IsWaitingForSecondPlayer() && _timeProvider.GetElapsedTime(game.CreatedTimestamp, now) > WaitingGameLifetime) ||
               (game.FinishedTimestamp is { } finished && _timeProvider.GetElapsedTime(finished, now) > FinishedGameLifetime) ||
               (game.IsGameInProgress() && _timeProvider.GetElapsedTime(game.LastActivityTimestamp, now) > InactiveGameLifetime) ||
               // The last player to leave is the game's last activity, so this counts from there.
               (!game.IsGameOver() && _timeProvider.GetElapsedTime(game.LastActivityTimestamp, now) > AbandonedGameLifetime && !HasConnectedPlayer(game));
    }

    /// <summary>
    /// Keeps memory bounded whatever clients do. In a full store, the least recently active game
    /// that is over or has no player connected makes way. When every game has somebody in it, the
    /// new one is refused: dropping any of them, the new one included, would leave a player waiting
    /// in a game that no longer exists.
    /// </summary>
    private void MakeRoomForNewGame()
    {
        if (_games.Count < MaxStoredGames)
        {
            return;
        }

        GameModel? leastRecentlyActive = null;
        foreach (var game in _games.Values)
        {
            if ((leastRecentlyActive is null || game.LastActivityTimestamp < leastRecentlyActive.LastActivityTimestamp) &&
                (game.IsGameOver() || !HasConnectedPlayer(game)))
            {
                leastRecentlyActive = game;
            }
        }

        RemoveGame(leastRecentlyActive ?? throw new HubException("The server is full, try again later"));
    }

    private void AddGameStatusForAllPlayers(List<ClientMessage> messages, GameModel game)
    {
        // One snapshot for both players: only their index into it differs.
        var players = game.CreatePlayerSnapshots();
        for (var i = 0; i < game.Players.Count; i++)
        {
            messages.Add(ClientMessage.To(
                _connections.GetConnectionsByKey(game.Players[i].UserId),
                ClientMethodNames.GameStatus,
                new GameStatusMessage(new GameStatusForPlayerModel(game.Id, players, i))));
        }
    }

    private static ClientMessage BuildGameStatusMessage(GameModel game, PlayerModel player, string[] connectionIds)
    {
        return ClientMessage.To(
            connectionIds,
            ClientMethodNames.GameStatus,
            new GameStatusMessage(new GameStatusForPlayerModel(game.Id, game.CreatePlayerSnapshots(), game.IndexOfPlayer(player))));
    }

    private static ClientMessage BuildHasInProgressGameMessage(string connectionId, bool hasInProgressGame)
    {
        return ClientMessage.To(
            [connectionId],
            ClientMethodNames.HasInProgressGame,
            hasInProgressGame ? PlayerHasInProgressGameMessage.Yes : PlayerHasInProgressGameMessage.No);
    }

    private void AddConnectionStatusChanged(List<ClientMessage> messages, GameModel game, PlayerModel player, bool isConnected)
    {
        var message = new PlayerOnlyConnectionStatusChangedMessage(game.Id, player.Name, player.TeamId, isConnected);
        game.AddToFeed(message);
        messages.Add(ClientMessage.To(GetConnectionsOfPlayers(game), ClientMethodNames.PlayerOnlyConnectionStatusChanged, message));
    }

    private static void AddFeedReplay(List<ClientMessage> messages, GameModel game, string connectionId)
    {
        string[] recipient = [connectionId];
        foreach (var entry in game.Feed)
        {
            messages.Add(ClientMessage.To(recipient, entry.ClientMethodName, entry.Message));
        }
    }

    private ClientMessage BuildGameListMessageForUser(string userId, string connectionId)
    {
        var waitingGames = GetWaitingGamesNewestFirst();
        var gameList = new GameListItem[waitingGames.Count];
        for (var i = 0; i < gameList.Length; i++)
        {
            var game = waitingGames[i];
            gameList[i] = BuildGameListItem(game, includeUserId: IsCreatedBy(game, userId));
        }

        return ClientMessage.To([connectionId], ClientMethodNames.GameList, new GameListMessage(gameList));
    }

    /// <summary>
    /// The newest <see cref="MaxListedGames"/> games waiting for an opponent, newest first. Without
    /// those whose creator is not connected: a stranger who joined one would be left to wait in turn.
    /// </summary>
    private List<GameModel> GetWaitingGamesNewestFirst()
    {
        List<GameModel> waitingGames = [];
        foreach (var game in _games.Values)
        {
            if (game.IsWaitingForSecondPlayer() && HasConnectedPlayer(game))
            {
                waitingGames.Add(game);
            }
        }

        waitingGames.Sort(static (left, right) => right.CreatedTimestamp.CompareTo(left.CreatedTimestamp));

        if (waitingGames.Count > MaxListedGames)
        {
            waitingGames.RemoveRange(MaxListedGames, waitingGames.Count - MaxListedGames);
        }

        return waitingGames;
    }

    private static GameListItem BuildGameListItem(GameModel game, bool includeUserId)
    {
        var creator = game.Players[0];
        return new GameListItem(
            game.Id,
            includeUserId ? creator.UserId : string.Empty,
            creator.Name,
            creator.TeamId,
            game.IsPasswordProtected());
    }

    private static bool IsCreatedBy(GameModel game, string userId)
    {
        return string.Equals(game.Players[0].UserId, userId, StringComparison.Ordinal);
    }

    private string[] GetConnectionsOfPlayers(GameModel game)
    {
        var players = game.Players;
        if (players.Count == 1)
        {
            return _connections.GetConnectionsByKey(players[0].UserId);
        }

        return [.. _connections.GetConnectionsByKey(players[0].UserId), .. _connections.GetConnectionsByKey(players[1].UserId)];
    }

    /// <summary>
    /// A client can send null for any argument. That is its mistake, not a failure of the server, so
    /// it is answered like a rule violation instead of being logged as an error.
    /// </summary>
    private static void ThrowIfMissing(object? model)
    {
        if (model is null)
        {
            throw new HubException("Request is required");
        }
    }

    private static string NormalizeRequired(string? value, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new HubException(message);
        }

        return value.Trim();
    }

    private static string NormalizeUserId(string? userId)
    {
        var normalized = NormalizeRequired(userId, "User id is required");
        return normalized.Length <= MaxUserIdLength ? normalized : throw new HubException("User id is invalid");
    }

    private static string NormalizeUserName(string? userName)
    {
        return Truncate(NormalizeRequired(userName, "User name is required"), MaxUserNameLength);
    }

    /// <summary>Cuts to at most <paramref name="maxLength"/> characters without splitting a surrogate pair.</summary>
    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        // Half an emoji would reach every client as an invalid character.
        var length = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
        return value[..length];
    }

    /// <summary>Constant-time, so the response time says nothing about how much of a guess was right.</summary>
    private static bool PasswordMatches(string expected, string? actual)
    {
        return actual is not null &&
               CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(expected.AsSpan()), MemoryMarshal.AsBytes(actual.AsSpan()));
    }

    private static void ValidateTeam(TeamEnum teamId)
    {
        if (teamId is not TeamEnum.Cats and not TeamEnum.Mouse)
        {
            throw new HubException("Team is invalid");
        }
    }

    private static TeamEnum GetOppositeTeam(TeamEnum teamId)
    {
        return teamId switch
        {
            TeamEnum.Cats => TeamEnum.Mouse,
            TeamEnum.Mouse => TeamEnum.Cats,
            _ => throw new HubException("Team is invalid")
        };
    }
}
