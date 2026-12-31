using System.Security.Claims;
using CatsAndMouseApi.Enums;
using CatsAndMouseApi.Hubs;
using CatsAndMouseApi.Models;
using CatsAndMouseApi.Models.MessagesToClient;
using CatsAndMouseApi.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Time.Testing;

namespace CatsAndMouseApi.Tests;

// Each test gets its own GameService, so tests share no state and run in parallel.
public sealed class GameHubTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly RecordingHubCallerClients _clients = new();
    private readonly GameService _games;

    public GameHubTests()
    {
        _games = new GameService(_time);
    }

    [Fact]
    public async Task Ping_does_not_require_a_registered_connection()
    {
        var hub = CreateHub("connection-1");

        await hub.Ping();

        Assert.Empty(_clients.Messages);
    }

    [Fact]
    public async Task Ping_sends_nothing_while_a_game_is_in_progress()
    {
        var (catsHub, _, game) = await StartedHubGame();
        await catsHub.SendChatMessage(new ChatLineSentByClientModel { GameId = game.GameId, Message = "hello" });
        _clients.Clear();

        await catsHub.Ping();

        // Clients probe with this on every return to the foreground. Replaying the game
        // state and chat history here would duplicate every chat line in their UI, and
        // announcing a reconnection would spam the opponent on each tab switch.
        Assert.Empty(_clients.Messages);
    }

    [Fact]
    public async Task RegisterConnection_without_game_sends_empty_list_and_no_in_progress_game()
    {
        var hub = CreateHub("connection-1");

        await hub.RegisterConnection("user-1");

        var gameList = _clients.SinglePayload<GameListMessage>("GameList", "connection-1");
        var hasInProgressGame = _clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", "connection-1");

        Assert.Empty(gameList.GameList);
        Assert.False(hasInProgressGame.HasInProgressGame);
    }

    [Fact]
    public async Task RegisterConnection_rejects_an_oversized_user_id()
    {
        var hub = CreateHub("connection-1");

        var exception = await Assert.ThrowsAsync<HubException>(() => hub.RegisterConnection(new string('u', GameService.MaxUserIdLength + 1)));

        Assert.Equal("User id is invalid", exception.Message);
    }

    [Fact]
    public async Task RegisterConnection_during_a_game_replays_status_and_feed_to_the_new_connection_only()
    {
        var (catsHub, _, game) = await StartedHubGame();
        await catsHub.SendChatMessage(new ChatLineSentByClientModel { GameId = game.GameId, Message = "hello" });
        _clients.Clear();

        var secondTab = CreateHub("cats-connection-2");
        await secondTab.RegisterConnection("cats-user");

        Assert.Equal(game.GameId, _clients.SinglePayload<GameStatusMessage>("GameStatus", "cats-connection-2").GameStatus.GameId);
        Assert.Equal("hello", _clients.SinglePayload<ChatMessage>("ChatMessage", "cats-connection-2").ChatLine.Message);
        Assert.DoesNotContain(_clients.Messages, message => message.ConnectionId == "cats-connection");

        // A second tab of a player who never left is not a reconnection worth announcing.
        Assert.DoesNotContain(_clients.Messages, message => message.MethodName == "PlayerOnlyConnectionStatusChanged");
    }

    [Fact]
    public async Task Answers_go_only_to_the_connection_that_asked()
    {
        await RegisteredHub("first-tab");
        var secondTab = CreateHub("second-tab-connection");
        await secondTab.RegisterConnection("first-tab-user");
        _clients.Clear();

        await secondTab.SendInProgressGameStatusToCaller();
        await secondTab.SendWhetherHasInProgressGameToCaller();
        await secondTab.SendGamesAwaitingForSecondPlayerToCallerAsync();

        Assert.Equal(3, _clients.Messages.Count);
        Assert.All(_clients.Messages, message => Assert.Equal("second-tab-connection", message.ConnectionId));
    }

    [Fact]
    public async Task Finished_game_stays_on_screen_while_a_rematch_is_possible()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await mouseHub.Surrender();
        _clients.Clear();

        // The UI asks this on every return to the page, and goes home if there is no game.
        await mouseHub.SendInProgressGameStatusToCaller();

        var status = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;
        Assert.Equal(game.GameId, status.GameId);
        Assert.True(status.Players[0].IsWinner);
        Assert.Single(_clients.Messages);

        await catsHub.ExitGame(new GameIdModel { GameId = game.GameId });
        _clients.Clear();
        await mouseHub.SendInProgressGameStatusToCaller();
        Assert.False(_clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", "mouse-connection").HasInProgressGame);
    }

    [Fact]
    public async Task Reconnecting_at_the_end_of_a_game_brings_back_its_chat_and_the_chance_of_a_rematch()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await mouseHub.Surrender();
        await mouseHub.OnDisconnectedAsync(null);
        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        _clients.Clear();

        var mouseAgain = CreateHub("mouse-connection-2");
        await mouseAgain.RegisterConnection("mouse-user");

        // No GameStatus, which would pull someone opening the home page into the old game, and no
        // HasInProgressGame, which would close the screen of someone still looking at it.
        Assert.Equal(["GameList", "PlayerHasSurrendered", "PlayerWantsRematch"], _clients.Messages.Select(message => message.MethodName));

        await mouseAgain.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        Assert.True(await HasGameInProgress(mouseAgain, "mouse-connection-2"));
    }

    [Fact]
    public async Task SendInProgressGameStatusToCaller_without_game_sends_no_in_progress_game()
    {
        var hub = CreateHub("connection-1");
        await hub.RegisterConnection("user-1");
        _clients.Clear();

        await hub.SendInProgressGameStatusToCaller();

        var hasInProgressGame = _clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", "connection-1");
        Assert.False(hasInProgressGame.HasInProgressGame);
        Assert.DoesNotContain(_clients.Messages, message => message.MethodName == "GameStatus");
    }

    [Fact]
    public async Task CreateGame_requires_registered_connection()
    {
        var hub = CreateHub("connection-1");

        var exception = await Assert.ThrowsAsync<HubException>(() => hub.CreateGame(new CreateGameModel
        {
            UserName = "Alice",
            TeamId = TeamEnum.Cats
        }));

        Assert.Equal("Connection is not registered", exception.Message);
    }

    [Fact]
    public async Task CreateGame_rejects_duplicate_waiting_game_for_same_user()
    {
        var hub = CreateHub("connection-1");
        await hub.RegisterConnection("user-1");
        await hub.CreateGame(new CreateGameModel { UserName = "Alice", TeamId = TeamEnum.Cats });

        var exception = await Assert.ThrowsAsync<HubException>(() => hub.CreateGame(new CreateGameModel
        {
            UserName = "Alice",
            TeamId = TeamEnum.Mouse
        }));

        Assert.Equal("You are already creating another game", exception.Message);
    }

    [Fact]
    public async Task CreateGame_caps_the_user_name_without_splitting_a_surrogate_pair()
    {
        var hub = CreateHub("connection-1");
        await hub.RegisterConnection("user-1");
        var name = new string('a', GameService.MaxUserNameLength - 1) + "\U0001F42D";

        var game = await hub.CreateGame(new CreateGameModel { UserName = name, TeamId = TeamEnum.Cats });

        Assert.Equal(new string('a', GameService.MaxUserNameLength - 1), game.UserName);
    }

    [Fact]
    public async Task Game_list_shows_a_creator_their_own_user_id_and_nobody_else()
    {
        var observerHub = CreateHub("observer-connection");
        await observerHub.RegisterConnection("observer-user");
        var creatorHub = CreateHub("creator-connection");
        await creatorHub.RegisterConnection("creator-user");

        var created = await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });

        // The user id is the credential RegisterConnection asks for: only its owner may see it.
        Assert.Equal("creator-user", created.UserId);

        var broadcast = _games.BuildGameListBroadcast();
        var toCreator = Assert.Single(broadcast, message => message.Audience == ClientMessageAudience.Connections);
        Assert.Equal(["creator-connection"], toCreator.ConnectionIds);
        Assert.Equal("creator-user", Assert.Single(Assert.IsType<GameListMessage>(toCreator.Message).GameList).UserId);

        var toEveryoneElse = Assert.Single(broadcast, message => message.Audience == ClientMessageAudience.AllExcept);
        Assert.Equal(["creator-connection"], toEveryoneElse.ConnectionIds);
        var publicItem = Assert.Single(Assert.IsType<GameListMessage>(toEveryoneElse.Message).GameList);
        Assert.Equal(string.Empty, publicItem.UserId);
        Assert.Equal("Creator", publicItem.UserName);

        _clients.Clear();
        await observerHub.SendGamesAwaitingForSecondPlayerToCallerAsync();
        Assert.Equal(string.Empty, Assert.Single(_clients.SinglePayload<GameListMessage>("GameList", "observer-connection").GameList).UserId);
    }

    [Fact]
    public async Task Game_list_is_not_pushed_to_players_in_a_game()
    {
        var (catsHub, _, _) = await StartedHubGame();
        await CreateWaitingGame("creator");

        Assert.Equal(["cats-connection", "mouse-connection", "creator-connection"], ConnectionsLeftOut());

        await catsHub.Surrender();
        Assert.Equal(["creator-connection"], ConnectionsLeftOut());

        IReadOnlyList<string> ConnectionsLeftOut()
        {
            return Assert.Single(_games.BuildGameListBroadcast(), message => message.Audience == ClientMessageAudience.AllExcept).ConnectionIds;
        }
    }

    [Fact]
    public async Task Game_status_never_carries_user_ids()
    {
        var (_, mouseHub, _) = await StartedHubGame();
        _clients.Clear();

        await mouseHub.SendInProgressGameStatusToCaller();

        // PlayerStatusModel has no user id at all: the opponent's would let either player act as the other.
        var status = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;
        Assert.DoesNotContain(typeof(PlayerStatusModel).GetProperties(), property => property.Name.Contains("User", StringComparison.Ordinal) && property.Name != nameof(PlayerStatusModel.HasUserLeftTheGame));
        Assert.Equal(2, status.Players.Length);
    }

    [Fact]
    public async Task JoinGame_starts_game_and_sends_status_to_both_players()
    {
        var catsHub = CreateHub("cats-connection");
        var mouseHub = CreateHub("mouse-connection");
        await catsHub.RegisterConnection("cats-user");
        var game = await catsHub.CreateGame(new CreateGameModel { UserName = "Cats", TeamId = TeamEnum.Cats });
        await mouseHub.RegisterConnection("mouse-user");
        _clients.Clear();

        await mouseHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Mouse" });

        _clients.SinglePayload<GameStartMessage>("GameStart", "cats-connection");
        _clients.SinglePayload<GameStartMessage>("GameStart", "mouse-connection");
        var catsStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "cats-connection").GameStatus;
        var mouseStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;

        Assert.Equal(0, catsStatus.MyPlayerIndex);
        Assert.Equal(1, mouseStatus.MyPlayerIndex);
        Assert.False(catsStatus.Players[0].IsTheirTurn);
        Assert.True(mouseStatus.Players[1].IsTheirTurn);
        Assert.Empty(PublicGameList());
    }

    [Fact]
    public async Task JoinGame_rejects_invalid_password()
    {
        var catsHub = CreateHub("cats-connection");
        var mouseHub = CreateHub("mouse-connection");
        await catsHub.RegisterConnection("cats-user");
        var game = await catsHub.CreateGame(new CreateGameModel
        {
            UserName = "Cats",
            TeamId = TeamEnum.Cats,
            GamePassword = "secret"
        });
        await mouseHub.RegisterConnection("mouse-user");

        var exception = await Assert.ThrowsAsync<HubException>(() => mouseHub.JoinGame(new JoinGameModel
        {
            GameId = game.GameId,
            UserName = "Mouse",
            GamePassword = "wrong"
        }));

        Assert.Equal("Game password is invalid", exception.Message);
        Assert.True(game.IsPasswordProtected);
    }

    [Fact]
    public async Task JoinGame_accepts_the_right_password()
    {
        var catsHub = CreateHub("cats-connection");
        var mouseHub = CreateHub("mouse-connection");
        await catsHub.RegisterConnection("cats-user");
        var game = await catsHub.CreateGame(new CreateGameModel { UserName = "Cats", TeamId = TeamEnum.Cats, GamePassword = "secret" });
        await mouseHub.RegisterConnection("mouse-user");

        await mouseHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Mouse", GamePassword = "secret" });

        Assert.Contains(_clients.Messages, message => message.MethodName == "GameStart");
    }

    [Fact]
    public async Task JoinGame_rejects_joining_your_own_game()
    {
        var hub = CreateHub("connection-1");
        await hub.RegisterConnection("user-1");
        var game = await hub.CreateGame(new CreateGameModel { UserName = "Alice", TeamId = TeamEnum.Cats });

        var exception = await Assert.ThrowsAsync<HubException>(() => hub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Alice" }));

        Assert.Equal("You cannot join your own game", exception.Message);
    }

    [Fact]
    public async Task Move_rejects_out_of_turn_and_invalid_destinations()
    {
        var (catsHub, mouseHub, _) = await StartedHubGame();

        var outOfTurnException = await Assert.ThrowsAsync<HubException>(() => catsHub.Move(new MoveFigureModel
        {
            FigureId = 1,
            RowIndex = 1,
            ColumnIndex = 0
        }));
        Assert.Equal("It's not your turn", outOfTurnException.Message);

        var invalidMoveException = await Assert.ThrowsAsync<HubException>(() => mouseHub.Move(new MoveFigureModel
        {
            FigureId = 0,
            RowIndex = 0,
            ColumnIndex = 0
        }));
        Assert.Equal("This figure cannot be moved to that position", invalidMoveException.Message);
    }

    [Fact]
    public async Task Move_valid_move_advances_turn_and_sends_status()
    {
        var (_, mouseHub, _) = await StartedHubGame();
        _clients.Clear();

        await mouseHub.Move(new MoveFigureModel
        {
            FigureId = 0,
            RowIndex = 6,
            ColumnIndex = 3
        });

        var catsStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "cats-connection").GameStatus;
        var mouseStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;

        Assert.True(catsStatus.Players[0].IsTheirTurn);
        Assert.False(mouseStatus.Players[1].IsTheirTurn);
        Assert.Equal(6, mouseStatus.Players[1].Figures[0].Position.RowIndex);
        Assert.Equal(3, mouseStatus.Players[1].Figures[0].Position.ColumnIndex);
        Assert.Same(catsStatus.Players, mouseStatus.Players);
    }

    [Fact]
    public async Task Opponent_who_stopped_reading_does_not_hold_back_the_board_of_whoever_moves()
    {
        var (_, mouseHub, _) = await StartedHubGame();
        _clients.Clear();
        _clients.StalledConnectionId = "cats-connection";

        var move = mouseHub.Move(new MoveFigureModel { FigureId = 0, RowIndex = 6, ColumnIndex = 3 });

        Assert.False(move.IsCompleted);
        var status = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;
        Assert.Equal(6, status.Players[1].Figures[0].Position.RowIndex);
    }

    [Fact]
    public async Task SendChatMessage_trims_whitespace_and_caps_payload_length()
    {
        var (_, mouseHub, game) = await StartedHubGame();
        _clients.Clear();

        await mouseHub.SendChatMessage(new ChatLineSentByClientModel
        {
            GameId = game.GameId,
            Message = $"  {new string('x', 1_200)}  "
        });

        var chat = _clients.SinglePayload<ChatMessage>("ChatMessage", "cats-connection");

        Assert.Equal(1_000, chat.ChatLine.Message.Length);
        Assert.False(chat.ChatLine.Message.StartsWith(' '));
        Assert.Equal(TeamEnum.Mouse, chat.ChatLine.TeamId);
    }

    [Fact]
    public async Task Waiting_game_survives_a_lost_connection_but_is_not_listed_meanwhile()
    {
        var game = await CreateWaitingGame("creator");
        var friendHub = await RegisteredHub("friend");
        TakeGameListChange();

        // Well into its wait, so that its age alone does not look like a long absence.
        _time.Advance(GameService.AbandonedGameLifetime + GameService.PruneInterval);
        await CreateHubFor("creator").OnDisconnectedAsync(null);
        Assert.True(TakeGameListChange());
        Assert.Empty(PublicGameList());

        _time.Advance(GameService.PruneInterval);
        await RegisteredHub("passer-by");
        _clients.Clear();
        await CreateHub("creator-connection-2").RegisterConnection("creator-user");

        // Their page never stopped saying that it waits for an opponent. Now that is true again.
        Assert.True(TakeGameListChange());
        Assert.Equal("creator-user", Assert.Single(_clients.SinglePayload<GameListMessage>("GameList", "creator-connection-2").GameList).UserId);
        Assert.Equal(game.GameId, Assert.Single(PublicGameList()).GameId);
        await friendHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Friend" });
    }

    [Fact]
    public async Task Shared_link_works_while_the_creator_is_away_sending_it()
    {
        var game = await CreateWaitingGame("creator");
        await CreateHubFor("creator").OnDisconnectedAsync(null);
        var friendHub = await RegisteredHub("friend");

        var linkedGame = await friendHub.GetWaitingGame(new GameIdModel { GameId = game.GameId });
        Assert.Equal(game with { UserId = string.Empty }, linkedGame);

        _clients.Clear();
        await friendHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Friend" });
        Assert.Equal(["GameStart", "GameStatus", "PlayerOnlyConnectionStatusChanged"], _clients.Messages.Select(message => message.MethodName));
        Assert.All(_clients.Messages, message => Assert.Equal("friend-connection", message.ConnectionId));
        Assert.False(_clients.SinglePayload<PlayerOnlyConnectionStatusChangedMessage>("PlayerOnlyConnectionStatusChanged", "friend-connection").IsConnected);

        // Back from the other app, the creator lands in the game.
        _clients.Clear();
        await CreateHub("creator-connection-2").RegisterConnection("creator-user");
        Assert.Equal(game.GameId, _clients.SinglePayload<GameStatusMessage>("GameStatus", "creator-connection-2").GameStatus.GameId);
        Assert.True(_clients.SinglePayload<PlayerOnlyConnectionStatusChangedMessage>("PlayerOnlyConnectionStatusChanged", "friend-connection").IsConnected);
    }

    [Fact]
    public async Task GetWaitingGame_knows_whose_game_it_is_and_finds_only_waiting_ones()
    {
        var game = await CreateWaitingGame("creator");
        var friendHub = await RegisteredHub("friend");

        Assert.Equal("creator-user", (await CreateHubFor("creator").GetWaitingGame(new GameIdModel { GameId = game.GameId }))?.UserId);
        Assert.Null(await friendHub.GetWaitingGame(new GameIdModel { GameId = "nope" }));

        await friendHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Friend" });
        Assert.Null(await friendHub.GetWaitingGame(new GameIdModel { GameId = game.GameId }));
    }

    [Fact]
    public async Task Waiting_game_is_dropped_once_its_creator_has_been_away_too_long()
    {
        await CreateWaitingGame("creator");
        await CreateHubFor("creator").OnDisconnectedAsync(null);

        _time.Advance(GameService.AbandonedGameLifetime + GameService.PruneInterval);
        await RegisteredHub("passer-by");
        await CreateHub("creator-connection-2").RegisterConnection("creator-user");

        Assert.Empty(PublicGameList());
    }

    [Fact]
    public async Task Waiting_game_is_not_offered_after_its_creator_leaves()
    {
        var creatorHub = CreateHub("creator-connection");
        await creatorHub.RegisterConnection("creator-user");
        await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });

        await creatorHub.OnDisconnectedAsync(null);
        var observerHub = CreateHub("observer-connection");

        await observerHub.RegisterConnection("observer-user");

        var gameList = _clients.LastPayload<GameListMessage>("GameList");
        Assert.Empty(gameList.GameList);
    }

    [Fact]
    public async Task Disconnecting_during_a_game_tells_the_opponent_and_reconnecting_tells_them_again()
    {
        var (catsHub, _, _) = await StartedHubGame();
        _clients.Clear();

        await catsHub.OnDisconnectedAsync(null);
        var disconnected = _clients.SinglePayload<PlayerOnlyConnectionStatusChangedMessage>("PlayerOnlyConnectionStatusChanged", "mouse-connection");
        Assert.False(disconnected.IsConnected);
        _clients.Clear();

        await CreateHub("cats-connection-new").RegisterConnection("cats-user");
        var reconnected = _clients.SinglePayload<PlayerOnlyConnectionStatusChangedMessage>("PlayerOnlyConnectionStatusChanged", "mouse-connection");
        Assert.True(reconnected.IsConnected);
    }

    [Fact]
    public async Task CancelGameThatHasNotStarted_rejects_another_users_game()
    {
        var creatorHub = CreateHub("creator-connection");
        var otherHub = CreateHub("other-connection");
        await creatorHub.RegisterConnection("creator-user");
        var game = await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });
        await otherHub.RegisterConnection("other-user");

        var exception = await Assert.ThrowsAsync<HubException>(() => otherHub.CancelGameThatHasNotStarted(new CancelGameModel
        {
            GameId = game.GameId,
            UserId = "creator-user"
        }));

        Assert.Equal("You cannot cancel another player's game", exception.Message);
    }

    [Fact]
    public async Task CancelGameThatHasNotStarted_removes_the_game_from_the_list()
    {
        var creatorHub = CreateHub("creator-connection");
        await creatorHub.RegisterConnection("creator-user");
        var game = await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });

        await creatorHub.CancelGameThatHasNotStarted(new CancelGameModel { GameId = game.GameId, UserId = "creator-user" });

        Assert.Empty(PublicGameList());
    }

    [Fact]
    public async Task Every_change_to_the_waiting_games_is_signalled()
    {
        var creatorHub = await RegisteredHub("creator");
        Assert.False(TakeGameListChange());

        var game = await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });
        Assert.True(TakeGameListChange());
        Assert.False(TakeGameListChange());

        await creatorHub.CancelGameThatHasNotStarted(new CancelGameModel { GameId = game.GameId, UserId = "creator-user" });
        Assert.True(TakeGameListChange());

        game = await CreateWaitingGame("quiet-canceller");
        TakeGameListChange();
        await CreateHubFor("quiet-canceller").CancelGameThatHasNotStarted(new CancelGameModel
        {
            GameId = game.GameId,
            UserId = "quiet-canceller-user",
            SendAwaitingGamesToAllClients = false
        });
        Assert.False(TakeGameListChange());

        game = await CreateWaitingGame("host");
        TakeGameListChange();
        await (await RegisteredHub("guest")).JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Guest" });
        Assert.True(TakeGameListChange());

        await CreateWaitingGame("leaver");
        TakeGameListChange();
        await CreateHubFor("leaver").OnDisconnectedAsync(null);
        Assert.True(TakeGameListChange());

        await CreateWaitingGame("patient");
        TakeGameListChange();
        // Nobody has to call the hub for this one: its creator may be the only one there.
        _time.Advance(GameService.WaitingGameLifetime + GameService.PruneInterval);
        Assert.True(TakeGameListChange());
    }

    [Fact]
    public async Task ExitGame_tells_the_opponent_and_ends_the_game_in_their_favour()
    {
        var (catsHub, _, game) = await StartedHubGame();
        _clients.Clear();

        await catsHub.ExitGame(new GameIdModel { GameId = game.GameId });

        var left = _clients.SinglePayload<PlayerHasLeftGameMessage>("PlayerHasLeftGame", "mouse-connection");
        Assert.Equal(TeamEnum.Cats, left.TeamId);
        var mouseStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;
        Assert.True(mouseStatus.Players[mouseStatus.MyPlayerIndex].IsWinner);
        Assert.True(mouseStatus.Players[0].HasUserLeftTheGame);
    }

    [Fact]
    public async Task ExitGame_works_even_if_the_game_no_longer_exists()
    {
        var (catsHub, _, game) = await StartedHubGame();
        await catsHub.Surrender();
        _time.Advance(GameService.FinishedGameLifetime + GameService.PruneInterval);
        _clients.Clear();

        await catsHub.ExitGame(new GameIdModel { GameId = game.GameId });

        Assert.Empty(_clients.Messages);
    }

    [Fact]
    public async Task PlayerWantsToRematch_when_both_players_agree_starts_new_game_with_swapped_teams()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await catsHub.Surrender();
        _clients.Clear();

        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        await mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });

        var catsUserStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "cats-connection").GameStatus;
        var mouseUserStatus = _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus;
        var catsUserPlayer = catsUserStatus.Players[catsUserStatus.MyPlayerIndex];
        var mouseUserPlayer = mouseUserStatus.Players[mouseUserStatus.MyPlayerIndex];

        Assert.NotEqual(game.GameId, catsUserStatus.GameId);
        Assert.Equal(catsUserStatus.GameId, mouseUserStatus.GameId);
        Assert.Equal(TeamEnum.Mouse, catsUserPlayer.TeamId);
        Assert.Equal(TeamEnum.Cats, mouseUserPlayer.TeamId);
        Assert.True(catsUserPlayer.IsTheirTurn);
        Assert.False(mouseUserPlayer.IsTheirTurn);
    }

    [Fact]
    public async Task List_overtaken_by_a_change_while_it_was_being_sent_is_followed_by_another()
    {
        var creatorHub = await RegisteredHub("creator");
        var observerHub = CreateHubFor("observer");
        Func<Task>[] callsAnsweredWithTheList =
        [
            () => observerHub.RegisterConnection("observer-user"),
            () => observerHub.SendGamesAwaitingForSecondPlayerToCallerAsync()
        ];

        foreach (var call in callsAnsweredWithTheList)
        {
            // Between the reading of the list and its sending, it changes and the change is broadcast.
            _clients.OnNextSend = () =>
            {
                var game = creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats }).Result;
                creatorHub.CancelGameThatHasNotStarted(new CancelGameModel { GameId = game.GameId, UserId = "creator-user" });
                Assert.True(TakeGameListChange());
            };

            await call();

            Assert.True(TakeGameListChange());
        }
    }

    [Fact]
    public async Task Rematch_is_refused_while_the_opponent_plays_someone_else()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await catsHub.Surrender();
        await mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        var otherGame = await mouseHub.CreateGame(new CreateGameModel { UserName = "Mouse", TeamId = TeamEnum.Mouse });
        await (await RegisteredHub("other")).JoinGame(new JoinGameModel { GameId = otherGame.GameId, UserName = "Other" });

        var exception = await Assert.ThrowsAsync<HubException>(() => catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId }));

        Assert.Equal("Opponent is playing another game", exception.Message);
        _clients.Clear();
        await mouseHub.SendInProgressGameStatusToCaller();
        Assert.Equal(otherGame.GameId, _clients.SinglePayload<GameStatusMessage>("GameStatus", "mouse-connection").GameStatus.GameId);
    }

    [Fact]
    public async Task Rematch_withdraws_a_game_either_player_was_waiting_in()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await catsHub.Surrender();
        await mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        await mouseHub.CreateGame(new CreateGameModel { UserName = "Mouse", TeamId = TeamEnum.Mouse });
        Assert.Single(PublicGameList());

        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });

        Assert.Empty(PublicGameList());
        Assert.True(await HasGameInProgress(mouseHub, "mouse-connection"));

        // A repeated request, from a double click say, changes nothing.
        _clients.Clear();
        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        Assert.Empty(_clients.Messages);
    }

    [Fact]
    public async Task A_player_cannot_create_or_join_another_game_while_playing()
    {
        var (catsHub, _, _) = await StartedHubGame();
        var otherGame = await CreateWaitingGame("other");

        var onCreate = await Assert.ThrowsAsync<HubException>(() => catsHub.CreateGame(new CreateGameModel { UserName = "Cats", TeamId = TeamEnum.Cats }));
        var onJoin = await Assert.ThrowsAsync<HubException>(() => catsHub.JoinGame(new JoinGameModel { GameId = otherGame.GameId, UserName = "Cats" }));

        Assert.Equal("You are already playing another game", onCreate.Message);
        Assert.Equal("You are already playing another game", onJoin.Message);
    }

    [Fact]
    public async Task Joining_a_game_withdraws_the_one_the_player_was_waiting_in()
    {
        var game = await CreateWaitingGame("host");
        var ownGame = await CreateWaitingGame("guest");

        await CreateHubFor("guest").JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Guest" });

        Assert.Empty(PublicGameList());
        var thirdHub = await RegisteredHub("third");
        var exception = await Assert.ThrowsAsync<HubException>(() => thirdHub.JoinGame(new JoinGameModel { GameId = ownGame.GameId, UserName = "Third" }));
        Assert.Equal("Game does not exist", exception.Message);
    }

    [Fact]
    public async Task A_missing_argument_is_a_rule_violation()
    {
        var hub = await RegisteredHub("sloppy");
        Func<Task>[] calls =
        [
            () => hub.RegisterConnection(null!),
            () => hub.CreateGame(null!),
            () => hub.GetWaitingGame(null!),
            () => hub.JoinGame(null!),
            () => hub.Move(null!),
            () => hub.CancelGameThatHasNotStarted(null!),
            () => hub.SendChatMessage(null!),
            () => hub.ExitGame(null!),
            () => hub.PlayerWantsToRematch(null!)
        ];

        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<HubException>(call);
        }
    }

    [Fact]
    public async Task Waiting_game_expires_after_its_lifetime()
    {
        var creatorHub = CreateHub("creator-connection");
        await creatorHub.RegisterConnection("creator-user");
        await creatorHub.CreateGame(new CreateGameModel { UserName = "Creator", TeamId = TeamEnum.Cats });
        var observerHub = CreateHub("observer-connection");
        await observerHub.RegisterConnection("observer-user");

        _time.Advance(GameService.WaitingGameLifetime - TimeSpan.FromSeconds(1));
        _clients.Clear();
        await observerHub.SendGamesAwaitingForSecondPlayerToCallerAsync();
        Assert.Single(_clients.SinglePayload<GameListMessage>("GameList", "observer-connection").GameList);

        _time.Advance(GameService.PruneInterval);
        _clients.Clear();
        await observerHub.SendGamesAwaitingForSecondPlayerToCallerAsync();
        Assert.Empty(_clients.SinglePayload<GameListMessage>("GameList", "observer-connection").GameList);
    }

    [Fact]
    public async Task Finished_game_expires_after_its_lifetime()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await catsHub.Surrender();

        _time.Advance(GameService.FinishedGameLifetime + GameService.PruneInterval);

        var exception = await Assert.ThrowsAsync<HubException>(() => mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId }));
        Assert.Equal("Game does not exist", exception.Message);
    }

    [Fact]
    public async Task Expiry_of_a_finished_game_leaves_its_rematch_alone()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await catsHub.Surrender();
        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        await mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });

        _time.Advance(GameService.FinishedGameLifetime + GameService.PruneInterval);

        var exception = await Assert.ThrowsAsync<HubException>(() => mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId }));
        Assert.Equal("Game does not exist", exception.Message);
        Assert.True(await HasGameInProgress(mouseHub, "mouse-connection"));
    }

    [Fact]
    public async Task Inactive_game_in_progress_expires_but_an_active_one_does_not()
    {
        var (_, mouseHub, _) = await StartedHubGame();

        _time.Advance(GameService.InactiveGameLifetime - TimeSpan.FromMinutes(1));
        await mouseHub.Move(new MoveFigureModel { FigureId = 0, RowIndex = 6, ColumnIndex = 3 });

        _time.Advance(TimeSpan.FromMinutes(2));
        _clients.Clear();
        await mouseHub.SendWhetherHasInProgressGameToCaller();
        Assert.True(_clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", "mouse-connection").HasInProgressGame);

        _time.Advance(GameService.InactiveGameLifetime);
        _clients.Clear();
        await mouseHub.SendWhetherHasInProgressGameToCaller();
        Assert.False(_clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", "mouse-connection").HasInProgressGame);
    }

    [Fact]
    public async Task Abandoned_game_expires_counting_from_when_its_last_player_left()
    {
        var (catsHub, mouseHub, _) = await StartedHubGame();
        await catsHub.OnDisconnectedAsync(null);

        // One player is enough to keep the game, however long the other has been away. When that one
        // drops too the time starts then, or a moment without signal would cost them the game.
        _time.Advance(GameService.AbandonedGameLifetime * 2);
        await mouseHub.OnDisconnectedAsync(null);
        _time.Advance(GameService.AbandonedGameLifetime - TimeSpan.FromSeconds(1));
        await RegisteredHub("passer-by");

        var mouseInTime = CreateHub("mouse-connection-2");
        await mouseInTime.RegisterConnection("mouse-user");
        Assert.True(await HasGameInProgress(mouseInTime, "mouse-connection-2"));

        await mouseInTime.OnDisconnectedAsync(null);
        _time.Advance(GameService.AbandonedGameLifetime + GameService.PruneInterval);
        await RegisteredHub("another-passer-by");

        var mouseTooLate = CreateHub("mouse-connection-3");
        await mouseTooLate.RegisterConnection("mouse-user");
        Assert.False(await HasGameInProgress(mouseTooLate, "mouse-connection-3"));
    }

    [Fact]
    public async Task Full_store_refuses_a_new_game_rather_than_drop_one_with_a_player_in_it()
    {
        var oldestGame = await CreateWaitingGame("oldest");
        await FillStore(alreadyStored: 1);
        var lateHub = await RegisteredHub("late");

        var exception = await Assert.ThrowsAsync<HubException>(() => lateHub.CreateGame(new CreateGameModel { UserName = "Late", TeamId = TeamEnum.Cats }));

        Assert.Equal("The server is full, try again later", exception.Message);
        await lateHub.JoinGame(new JoinGameModel { GameId = oldestGame.GameId, UserName = "Late" });
    }

    [Fact]
    public async Task Full_store_drops_the_least_recently_active_game_that_is_over_or_abandoned()
    {
        // By last activity: a game being played, one that is over, one both players have left.
        var (_, liveMouseHub, _) = await StartedHubGame("live-");
        _time.Advance(TimeSpan.FromSeconds(1));
        var (finishedCatsHub, _, finishedGame) = await StartedHubGame("finished-");
        await finishedCatsHub.Surrender();
        _time.Advance(TimeSpan.FromSeconds(1));
        var (abandonedCatsHub, abandonedMouseHub, _) = await StartedHubGame("abandoned-");
        await abandonedCatsHub.OnDisconnectedAsync(null);
        await abandonedMouseHub.OnDisconnectedAsync(null);
        await FillStore(alreadyStored: 3);

        await CreateWaitingGame("first-newcomer");
        var exception = await Assert.ThrowsAsync<HubException>(() => finishedCatsHub.PlayerWantsToRematch(new GameIdModel { GameId = finishedGame.GameId }));
        Assert.Equal("Game does not exist", exception.Message);

        await CreateWaitingGame("second-newcomer");
        var abandonedCatsAgain = CreateHub("abandoned-cats-connection-2");
        await abandonedCatsAgain.RegisterConnection("abandoned-cats-user");
        Assert.False(await HasGameInProgress(abandonedCatsAgain, "abandoned-cats-connection-2"));

        await Assert.ThrowsAsync<HubException>(() => CreateWaitingGame("third-newcomer"));
        Assert.True(await HasGameInProgress(liveMouseHub, "live-mouse-connection"));
    }

    [Fact]
    public async Task Rematch_finds_room_in_a_full_store()
    {
        var (catsHub, mouseHub, game) = await StartedHubGame();
        await FillStore(alreadyStored: 1);
        await catsHub.Surrender();

        await catsHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });
        await mouseHub.PlayerWantsToRematch(new GameIdModel { GameId = game.GameId });

        Assert.True(await HasGameInProgress(catsHub, "cats-connection"));
        Assert.True(await HasGameInProgress(mouseHub, "mouse-connection"));
    }

    [Fact]
    public async Task Game_list_holds_the_newest_games_up_to_its_cap()
    {
        for (var i = 0; i < GameService.MaxListedGames + 10; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            var hub = CreateHub($"connection-{i}");
            await hub.RegisterConnection($"user-{i}");
            await hub.CreateGame(new CreateGameModel { UserName = $"User {i}", TeamId = TeamEnum.Cats });
        }

        _clients.Clear();
        await CreateHub("observer-connection").RegisterConnection("observer-user");
        var gameList = _clients.SinglePayload<GameListMessage>("GameList", "observer-connection").GameList;

        Assert.Equal(GameService.MaxListedGames, gameList.Length);
        Assert.Equal($"User {GameService.MaxListedGames + 9}", gameList[0].UserName);
        Assert.Equal("User 10", gameList[^1].UserName);
    }

    private GameHub CreateHub(string connectionId)
    {
        return new GameHub(_games)
        {
            Clients = _clients,
            Context = new TestHubCallerContext(connectionId)
        };
    }

    private GameHub CreateHubFor(string name)
    {
        return CreateHub($"{name}-connection");
    }

    private async Task<GameHub> RegisteredHub(string name)
    {
        var hub = CreateHubFor(name);
        await hub.RegisterConnection($"{name}-user");
        return hub;
    }

    private async Task<GameListItem> CreateWaitingGame(string name)
    {
        var hub = await RegisteredHub(name);
        return await hub.CreateGame(new CreateGameModel { UserName = name, TeamId = TeamEnum.Cats });
    }

    private async Task FillStore(int alreadyStored)
    {
        for (var i = alreadyStored; i < GameService.MaxStoredGames; i++)
        {
            await CreateWaitingGame($"filler-{i}");
        }
    }

    private async Task<bool> HasGameInProgress(GameHub hub, string connectionId)
    {
        _clients.Clear();
        await hub.SendWhetherHasInProgressGameToCaller();
        return _clients.SinglePayload<PlayerHasInProgressGameMessage>("HasInProgressGame", connectionId).HasInProgressGame;
    }

    /// <summary>The list as everyone but the creators gets it.</summary>
    private GameListItem[] PublicGameList()
    {
        var toEveryoneElse = _games.BuildGameListBroadcast().Single(message => message.Audience == ClientMessageAudience.AllExcept);
        return Assert.IsType<GameListMessage>(toEveryoneElse.Message).GameList;
    }

    private bool TakeGameListChange()
    {
        return _games.GameListChanges.TryRead(out _);
    }

    private async Task<(GameHub CatsHub, GameHub MouseHub, GameListItem Game)> StartedHubGame(string prefix = "")
    {
        var catsHub = CreateHub($"{prefix}cats-connection");
        var mouseHub = CreateHub($"{prefix}mouse-connection");

        await catsHub.RegisterConnection($"{prefix}cats-user");
        var game = await catsHub.CreateGame(new CreateGameModel { UserName = "Cats", TeamId = TeamEnum.Cats });
        await mouseHub.RegisterConnection($"{prefix}mouse-user");
        await mouseHub.JoinGame(new JoinGameModel { GameId = game.GameId, UserName = "Mouse" });

        return (catsHub, mouseHub, game);
    }
}

internal sealed class RecordingHubCallerClients : IHubCallerClients
{
    public List<SentClientMessage> Messages { get; } = [];
    public Action? OnNextSend { get; set; }

    /// <summary>A connection whose client has stopped reading: what is sent to it stays pending.</summary>
    public string? StalledConnectionId { get; set; }

    // Broadcasts are not the hub's to send. See GameListBroadcaster.
    public IClientProxy All => throw new NotSupportedException();
    public IClientProxy Caller => throw new NotSupportedException();
    public IClientProxy Others => throw new NotSupportedException();

    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
    public IClientProxy Client(string connectionId)
    {
        var onSend = OnNextSend;
        OnNextSend = null;
        onSend?.Invoke();
        return new RecordingClientProxy(Messages, connectionId, connectionId == StalledConnectionId ? new TaskCompletionSource().Task : Task.CompletedTask);
    }

    // Not to be used: it walks every connection to the server. See HubClientsExtensions.
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
    public IClientProxy Group(string groupName) => throw new NotSupportedException();
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
    public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
    public IClientProxy User(string userId) => throw new NotSupportedException();
    public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

    public void Clear()
    {
        Messages.Clear();
    }

    /// <summary>The one message by that name sent to the connection.</summary>
    public T SinglePayload<T>(string methodName, string connectionId)
    {
        var message = Messages.Single(message =>
            message.MethodName == methodName &&
            message.ConnectionId == connectionId);

        return Assert.IsType<T>(Assert.Single(message.Arguments));
    }

    public T LastPayload<T>(string methodName)
    {
        var message = Messages.Last(message => message.MethodName == methodName);
        return Assert.IsType<T>(Assert.Single(message.Arguments));
    }
}

internal sealed class RecordingClientProxy(List<SentClientMessage> messages, string connectionId, Task result) : IClientProxy
{
    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
    {
        messages.Add(new SentClientMessage(method, connectionId, args));
        return result;
    }
}

internal sealed record SentClientMessage(string MethodName, string ConnectionId, IReadOnlyList<object?> Arguments);

internal sealed class TestHubCallerContext(string connectionId) : HubCallerContext
{
    public override string ConnectionId { get; } = connectionId;
    public override string? UserIdentifier => null;
    public override ClaimsPrincipal User { get; } = new(new ClaimsIdentity());
    public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
    public override IFeatureCollection Features { get; } = new FeatureCollection();
    public override CancellationToken ConnectionAborted => CancellationToken.None;

    public override void Abort()
    {
    }
}
