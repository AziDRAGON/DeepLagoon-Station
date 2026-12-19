using System.Linq;
using System.Collections;
using System.Reflection;
using Content.Client._DeepLagoon.Currency;
using Content.Server.Afk.Events;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;
using System.Collections.Generic;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server.Mind;
using Content.Server.Preferences.Managers;
using Content.Shared.GameTicking;
using Content.Shared._DeepLagoon.Currency;
using Content.Shared.Mind;
using Content.Shared.Preferences;
using Content.Shared.Database;
using Content.Shared.Roles;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Asynchronous;
using Robust.Shared.Network;
using Robust.Shared.Enums;
using ServerWallet = Content.Server._DeepLagoon.Currency.LagoonCoinSystem;
using ClientWallet = Content.Client._DeepLagoon.Currency.LagoonCoinSystem;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class LagoonCoinIntegrationTests
{
    [Test]
    public async Task DisconnectedSessionStaysRemovedAndFinalParticipationIsCommittedOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var session = await server.AddDummySession("coin_disconnect_regression");
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => session.Status == SessionStatus.InGame &&
            preferences.TryGetCachedPreferences(session.UserId, out _), 600);
        var wallet = server.System<ServerWallet>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

        await server.WaitAssertion(() =>
        {
            server.PlayerMan.SetAttachedEntity(session, server.EntMan.SpawnEntity("MobHuman", map.GridCoords));
            var entries = (IDictionary) typeof(ServerWallet).GetField("_participation", flags)!.GetValue(wallet)!;
            var data = entries[session]!;
            data.GetType().GetField("Active")!.SetValue(data, true);
            data.GetType().GetField("Last")!.SetValue(data, server.ResolveDependency<IGameTiming>().RealTime - TimeSpan.FromMinutes(10));
        });

        await server.RemoveDummySession(session);
        await server.WaitAssertion(() =>
        {
            var entries = (IDictionary) typeof(ServerWallet).GetField("_participation", flags)!.GetValue(wallet)!;
            Assert.That(entries.Contains(session), Is.False, "Detach after disconnect must not reinsert the session.");
            var afk = new AFKEvent(session);
            server.EntMan.EventBus.RaiseEvent(EventSource.Local, ref afk);
            var unAfk = new UnAFKEvent(session);
            server.EntMan.EventBus.RaiseEvent(EventSource.Local, ref unAfk);
            typeof(ServerWallet).GetMethod("Accumulate", flags, [typeof(Robust.Shared.Player.ICommonSession)])!
                .Invoke(wallet, [session]);
            Assert.That(entries.Contains(session), Is.False, "Late events must keep the disconnected session absent.");

            wallet.Update(0);
            var tasks = server.ResolveDependency<ITaskManager>();
            AwaitRewards(tasks, wallet);
            var state = server.ResolveDependency<IServerDbManager>().GetEconomyAsync(session.UserId, 0);
            tasks.BlockWaitOnTask(state);
            var played = state.GetAwaiter().GetResult().State.PlayedTicks;
            Assert.That(played, Is.InRange(TimeSpan.FromMinutes(10).Ticks, TimeSpan.FromMinutes(11).Ticks));
            wallet.Update(0);
            AwaitRewards(tasks, wallet);
            var repeated = server.ResolveDependency<IServerDbManager>().GetEconomyAsync(session.UserId, 0);
            tasks.BlockWaitOnTask(repeated);
            Assert.That(repeated.GetAwaiter().GetResult().State.PlayedTicks, Is.EqualTo(played));
        });
        var reconnected = await server.AddDummySession("coin_disconnect_regression");
        await PoolManager.WaitUntil(server, () => reconnected.Status == SessionStatus.InGame, 600);
        await server.WaitAssertion(() =>
        {
            server.PlayerMan.SetAttachedEntity(reconnected, server.EntMan.SpawnEntity("MobHuman", map.GridCoords));
            var entries = (IDictionary) typeof(ServerWallet).GetField("_participation", flags)!.GetValue(wallet)!;
            Assert.That(entries.Contains(session), Is.False);
            Assert.That(entries.Contains(reconnected), Is.True, "A new session can resume participation.");
        });
        await server.RemoveDummySession(reconnected);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DelayedParticipationOverOneHourUsesTheOriginalReceiptOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true, Destructive = true });
        var preferences = pair.Server.ResolveDependency<IServerPreferencesManager>();
        var player = pair.Player!;
        await PoolManager.WaitUntil(pair.Server, () => preferences.TryGetCachedPreferences(player.UserId, out _), 600);
        await pair.Server.WaitAssertion(() =>
        {
            var server = pair.Server;
            var session = server.PlayerMan.Sessions.Single();
            var database = server.ResolveDependency<IServerDbManager>();
            var tasks = server.ResolveDependency<ITaskManager>();
            var before = database.GetEconomyAsync(session.UserId, 0);
            tasks.BlockWaitOnTask(before);
            var activity = new LagoonActivity("time:delayed-checkpoint:1", TimeSpan.FromMinutes(90).Ticks, 2,
                LagoonEconomyRules.MoscowDay(DateTime.UtcNow), "209", false);

            var first = database.RecordActivityAsync(session.UserId, activity);
            tasks.BlockWaitOnTask(first);
            var originalBalance = before.GetAwaiter().GetResult().Balance;
            var creditedBalance = first.GetAwaiter().GetResult().Balance;
            Assert.That(creditedBalance - originalBalance, Is.EqualTo(3 + LagoonEconomyRules.DailyReward));

            var retry = database.RecordActivityAsync(session.UserId, activity);
            tasks.BlockWaitOnTask(retry);
            Assert.That(retry.GetAwaiter().GetResult().Balance, Is.EqualTo(creditedBalance));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FactionRolesAddTwoCoinsToTheSupporterRateAndPersistIt()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Connected = true,
            Destructive = true,
            DummyTicker = false,
        });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var session = pair.Player!;
        var ticker = server.System<GameTicker>();
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => ticker.UserHasJoinedGame(session) &&
            preferences.TryGetCachedPreferences(session.UserId, out _), 600);

        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var body = entities.SpawnEntity("MobHuman", map.GridCoords);
            var minds = server.System<SharedMindSystem>();
            var mind = minds.CreateMind(session.UserId);
            minds.TransferTo(mind, body);
            var roles = server.System<SharedRoleSystem>();
            var wallet = server.System<ServerWallet>();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var participation = (IDictionary) typeof(ServerWallet).GetField("_participation", flags)!.GetValue(wallet)!;

            int RateFor(string job)
            {
                roles.MindAddJobRole(mind, silent: true, jobPrototype: job);
                wallet.Update(0);
                var data = participation[session]!;
                Assert.That(data.GetType().GetField("Active")!.GetValue(data), Is.True);
                return (int) data.GetType().GetField("Rate")!.GetValue(data)!;
            }

            Assert.That(RateFor("Contractor"), Is.EqualTo(2));
            Assert.That(RateFor("Deputy"), Is.EqualTo(4));
            Assert.That(RateFor("Pirate"), Is.EqualTo(4));
            Assert.That(RateFor("MMCEmployee"), Is.EqualTo(4));

            server.System<Content.Server._DeepLagoon.Currency.LagoonEconomySystem>().Remember(session,
                new LagoonEconomySnapshot(0, new LagoonEconomyState
                {
                    PassTier = 4,
                    PassTicks = TimeSpan.FromDays(1).Ticks,
                }));
            Assert.That(RateFor("Contractor"), Is.EqualTo(6));
            var factionRate = RateFor("MMCEmployee");
            Assert.That(factionRate, Is.EqualTo(8));

            SeedActivity(wallet, session, TimeSpan.TicksPerHour, factionRate, "faction-test", false);
            var sawmill = server.ResolveDependency<ILogManager>().GetSawmill("system.lagoon_coin");
            var originalLevel = sawmill.Level;
            sawmill.Level = LogLevel.Verbose;
            try
            {
                typeof(ServerWallet).GetField("_nextSave", flags)!.SetValue(wallet, TimeSpan.Zero);
                wallet.Update(0);
            }
            finally
            {
                sawmill.Level = originalLevel;
            }
            var tasks = server.ResolveDependency<ITaskManager>();
            AwaitRewards(tasks, wallet);
            var database = server.ResolveDependency<IServerDbManager>();
            var history = database.GetLagoonCoinHistoryAsync(session.UserId, 1);
            tasks.BlockWaitOnTask(history);
            Assert.That(history.GetAwaiter().GetResult().Any(entry => entry.Reason == "playtime" && entry.Amount == 8), Is.True);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task WalletOperationsPublishOnceToOnlineOwnerAndNeverChangeCharacterBank()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        List<LagoonCoinRewardEvent> rewards = null!;
        long initialBankBalance = 0;
        await pair.Client.WaitPost(() =>
        {
            var recorder = pair.Client.EntMan.System<RewardRecorder>();
            recorder.Enabled = true;
            rewards = recorder.Rewards;
            rewards.Clear();
        });
        EntityUid mob = default;
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.ResolveDependency<IEntityManager>();
            var player = pair.Server.PlayerMan.Sessions.Single();
            var ticker = entities.System<GameTicker>();
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            initialBankBalance = ReadBankBalance(pair.Server.ResolveDependency<IServerDbManager>(), tasks, player.UserId);

            ticker.ToggleReady(player, true);
            ticker.ToggleReady(player, false);
            ticker.ToggleReady(player, true);
            mob = entities.SpawnEntity("MobHumanDummy", map.GridCoords);
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
            var spawned = new PlayerSpawnCompleteEvent(mob, player, null, false, false, 1, map.MapUid, profile);
            entities.EventBus.RaiseEvent(EventSource.Local, spawned);
            entities.EventBus.RaiseEvent(EventSource.Local, spawned);
            entities.EventBus.RaiseEvent(EventSource.Local, new RoundStartedEvent(123));
            var wallet = entities.System<ServerWallet>();
            wallet.Update(0);
            SeedActivity(wallet, player, LagoonEconomyRules.ReadyActivity.Ticks, 2, "123", true);
            typeof(ServerWallet).GetMethod("SaveParticipation", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(wallet, null);
            wallet.Update(0);
            AwaitRewards(pair.Server.ResolveDependency<ITaskManager>(), wallet);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(pair.Client.ResolveDependency<IEntityManager>().System<ClientWallet>().Balance, Is.EqualTo(5));
            Assert.That(rewards.Select(ev => (ev.Amount, ev.Balance, ev.Reason)),
                Is.EqualTo(new[] { (5L, 5L, "playtime") }));
        });

        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.ResolveDependency<IEntityManager>();
            var player = pair.Server.PlayerMan.Sessions.Single();
            var mind = entities.System<MindSystem>().GetOrCreateMind(player.UserId);
            entities.System<MindSystem>().TransferTo(mind.Owner, mob, mind: mind.Comp);
            entities.System<SharedRoleSystem>().MindAddRole(mind.Owner, "MindRoleTraitor", mind.Comp, silent: true);
            // A completed free objective with a real issuer and icon for the character info UI.
            var objective = entities.SpawnEntity("WizardDemonstrateObjective", MapCoordinates.Nullspace);
            mind.Comp.Objectives.Add(objective);
            entities.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(123, TimeSpan.FromMinutes(30)));
            entities.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(123, TimeSpan.FromMinutes(30)));
            entities.System<ServerWallet>().Update(0);
            AwaitRewards(pair.Server.ResolveDependency<ITaskManager>(), entities.System<ServerWallet>());
            var database = pair.Server.ResolveDependency<IServerDbManager>();
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            var history = database.GetLagoonCoinHistoryAsync(player.UserId, 1);
            tasks.BlockWaitOnTask(history);
            Assert.That(history.GetAwaiter().GetResult().Count(entry => entry.Amount == 5 && entry.Reason == "ready"), Is.EqualTo(1));
            Assert.That(ReadBankBalance(database, tasks, player.UserId), Is.EqualTo(initialBankBalance));
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(pair.Client.ResolveDependency<IEntityManager>().System<ClientWallet>().Balance, Is.EqualTo(7));
            Assert.That(rewards.Select(ev => (ev.Amount, ev.Balance, ev.Reason)),
                Is.EqualTo(new[] { (5L, 5L, "playtime"), (2L, 7L, "antagonist-objective") }));
            pair.Client.ResolveDependency<IUserInterfaceManager>().PopupRoot.Children.OfType<LagoonCoinRewardNotification>().Single().Clear();
        });
        await pair.Server.WaitAssertion(() =>
        {
            var player = pair.Server.PlayerMan.Sessions.Single();
            var wallet = pair.Server.EntMan.System<ServerWallet>();
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            var debit = wallet.Deduct(player.UserId, 3, "Discord test debit", null, "discord:integration-debit");
            tasks.BlockWaitOnTask(debit);
            Assert.That(debit.GetAwaiter().GetResult().Balance, Is.EqualTo(4));
            var retry = wallet.Deduct(player.UserId, 3, "Discord test debit", null, "discord:integration-debit");
            tasks.BlockWaitOnTask(retry);
            Assert.That(retry.GetAwaiter().GetResult().Applied, Is.False);
            var database = pair.Server.ResolveDependency<IServerDbManager>();
            var history = database.GetLagoonCoinHistoryAsync(player.UserId, 1);
            tasks.BlockWaitOnTask(history);
            Assert.That(history.GetAwaiter().GetResult().Any(r => r.Amount == -3), Is.True);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(pair.Client.ResolveDependency<IEntityManager>().System<ClientWallet>().Balance, Is.EqualTo(4));
            Assert.That(rewards.Select(ev => (ev.Amount, ev.Balance, ev.Reason)),
                Is.EqualTo(new[] { (5L, 5L, "playtime"), (2L, 7L, "antagonist-objective"), (-3L, 4L, "Discord test debit") }));
            AssertNotification(-3, 4, "Discord test debit");
        });

        async Task CheckOperation(Func<ServerWallet, NetUserId, Task<LagoonCoinResult>> operation,
            long amount, long balance, string reason, int count)
        {
            await pair.Server.WaitAssertion(() =>
            {
                var player = pair.Server.PlayerMan.Sessions.Single();
                var wallet = pair.Server.EntMan.System<ServerWallet>();
                var tasks = pair.Server.ResolveDependency<ITaskManager>();
                var applied = operation(wallet, player.UserId);
                tasks.BlockWaitOnTask(applied);
                Assert.That(applied.GetAwaiter().GetResult(), Is.EqualTo(new LagoonCoinResult(balance, amount, true)));
                var retry = operation(wallet, player.UserId);
                tasks.BlockWaitOnTask(retry);
                Assert.That(retry.GetAwaiter().GetResult().Applied, Is.False);
            });
            await pair.RunTicksSync(10);
            await pair.Client.WaitAssertion(() =>
            {
                Assert.That(pair.Client.EntMan.System<ClientWallet>().Balance, Is.EqualTo(balance));
                Assert.That(rewards.Count, Is.EqualTo(count), "A retry must not announce the operation again.");
                Assert.That((rewards.Last().Amount, rewards.Last().Balance, rewards.Last().Reason), Is.EqualTo((amount, balance, reason)));
                AssertNotification(amount, balance, reason);
            });
        }

        void AssertNotification(long amount, long balance, string reason)
        {
            pair.Client.EntMan.System<ClientWallet>().FrameUpdate(0);
            var notification = pair.Client.ResolveDependency<IUserInterfaceManager>().PopupRoot.Children.OfType<LagoonCoinRewardNotification>().Single();
            Assert.That(Find<PanelContainer>(notification, "RewardPanel").Visible, Is.True);
            Assert.That(Find<Label>(notification, "RewardTitle").Text,
                Is.EqualTo(Robust.Shared.Localization.Loc.GetString(amount > 0 ? "lagoon-coin-reward-title" : "lagoon-coin-debit-title", ("amount", amount))));
            Assert.That(Find<Label>(notification, "RewardDetail").Text,
                Is.EqualTo(Robust.Shared.Localization.Loc.GetString("lagoon-coin-reward-detail", ("reason", reason), ("balance", balance))));
            notification.Clear();
        }

        await CheckOperation((wallet, user) => wallet.Grant(user, 10, "Administrator grant", null, "admin:integration-grant"),
            10, 14, "Administrator grant", 4);
        await CheckOperation((wallet, user) => wallet.RecordPurchase(user, 20, "integration-purchase", "Verified payment"),
            20, 34, "Verified payment", 5);
        await CheckOperation((wallet, user) => wallet.Spend(user, 7, "integration-spend", "Shop purchase"),
            -7, 27, "Shop purchase", 6);

        await pair.Server.WaitAssertion(() =>
        {
            var user = pair.Server.PlayerMan.Sessions.Single().UserId;
            var wallet = pair.Server.EntMan.System<ServerWallet>();
            var database = pair.Server.ResolveDependency<IServerDbManager>();
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            var failed = wallet.Spend(user, 100, "integration-insufficient", "Too expensive");
            tasks.BlockWaitOnTask(failed);
            Assert.Throws<InsufficientLagoonCoinsException>(() => failed.GetAwaiter().GetResult());

            var offline = new NetUserId(Guid.NewGuid());
            var preferences = database.InitPrefsAsync(offline, HumanoidCharacterProfile.DefaultWithSpecies("Human"), default);
            tasks.BlockWaitOnTask(preferences);
            preferences.GetAwaiter().GetResult();
            var grant = wallet.Grant(offline, 9, "Offline grant", null, "admin:integration-offline");
            tasks.BlockWaitOnTask(grant);
            Assert.That(grant.GetAwaiter().GetResult().Balance, Is.EqualTo(9));
            Assert.That(ReadBankBalance(database, tasks, user), Is.EqualTo(initialBankBalance));
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            var wallet = pair.Client.EntMan.System<ClientWallet>();
            wallet.FrameUpdate(0);
            Assert.That(wallet.Balance, Is.EqualTo(27));
            Assert.That(rewards.Count, Is.EqualTo(6), "Failed operations and another user's offline grant must not be announced.");
            var notification = pair.Client.ResolveDependency<IUserInterfaceManager>().PopupRoot.Children.OfType<LagoonCoinRewardNotification>().Single();
            Assert.That(Find<PanelContainer>(notification, "RewardPanel").Visible, Is.False);
            pair.Client.EntMan.System<RewardRecorder>().Enabled = false;
            rewards.Clear();
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(mob));
        await pair.CleanReturnAsync();
    }

    [TestCase(false, 5)]
    [TestCase(true, 7)]
    public async Task PlaytimeRewardPublishesOnceAboveTheGameViewport(bool subscribed, long expected)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        List<LagoonCoinRewardEvent> rewards = null!;
        long initialBankBalance = 0;
        await pair.Client.WaitPost(() =>
        {
            var recorder = pair.Client.EntMan.System<RewardRecorder>();
            recorder.Enabled = true;
            rewards = recorder.Rewards;
            rewards.Clear();
        });
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            initialBankBalance = ReadBankBalance(pair.Server.ResolveDependency<IServerDbManager>(),
                pair.Server.ResolveDependency<ITaskManager>(), session.UserId);
        });

        async Task SaveActivity(long ticks) => await pair.Server.WaitAssertion(() =>
        {
            var wallet = pair.Server.EntMan.System<ServerWallet>();
            wallet.Update(0);
            var session = pair.Server.PlayerMan.Sessions.Single();
            // Seed the same rate/day buckets consumed by the production outbox.
            SeedActivity(wallet, session, ticks, subscribed ? 4 : 2, "", false);
            typeof(ServerWallet).GetMethod("SaveParticipation", flags)!.Invoke(wallet, null);
            wallet.Update(0);
            var drain = (Task) typeof(ServerWallet).GetField("_drainTask", flags)!.GetValue(wallet)!;
            pair.Server.ResolveDependency<ITaskManager>().BlockWaitOnTask(drain);
            drain.GetAwaiter().GetResult();
        });

        await SaveActivity(TimeSpan.TicksPerHour / 8);
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            pair.Client.EntMan.System<ClientWallet>().FrameUpdate(0);
            var notification = pair.Client.ResolveDependency<IUserInterfaceManager>().PopupRoot.Children.OfType<LagoonCoinRewardNotification>().Single();
            Assert.That(Find<PanelContainer>(notification, "RewardPanel").Visible, Is.False);
            Assert.That(rewards, Is.Empty, "A fractional-hour checkpoint must not display a zero reward.");
        });

        await SaveActivity(TimeSpan.TicksPerHour * 7 / 8);
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            var wallet = pair.Client.EntMan.System<ClientWallet>();
            wallet.FrameUpdate(0);
            Assert.That(wallet.Balance, Is.EqualTo(expected));
            Assert.That(rewards.Select(ev => (ev.Amount, ev.Balance, ev.Reason)), Is.EqualTo(new[] { (expected, expected, "playtime") }));
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var notification = ui.PopupRoot.Children.OfType<LagoonCoinRewardNotification>().Single();
            Assert.That(notification.Parent, Is.SameAs(ui.PopupRoot), "Reward text must be above gameplay and browser panels.");
            Assert.That(Find<PanelContainer>(notification, "RewardPanel").Visible, Is.True);
            Assert.That(Find<Label>(notification, "RewardTitle").Text,
                Is.EqualTo(Robust.Shared.Localization.Loc.GetString("lagoon-coin-reward-title", ("amount", expected))));
            var detail = Find<Label>(notification, "RewardDetail").Text;
            Assert.That(detail, Is.EqualTo(Robust.Shared.Localization.Loc.GetString("lagoon-coin-reward-detail",
                ("reason", Robust.Shared.Localization.Loc.GetString("lagoon-coin-reason-playtime")), ("balance", expected))));
            Assert.That(notification.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Ignore));
            notification.Clear();
            wallet.FrameUpdate(0);
            Assert.That(Find<PanelContainer>(notification, "RewardPanel").Visible, Is.False);
            pair.Client.EntMan.System<RewardRecorder>().Enabled = false;
            rewards.Clear();
        });
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            var database = pair.Server.ResolveDependency<IServerDbManager>();
            Assert.That(ReadBankBalance(database, pair.Server.ResolveDependency<ITaskManager>(), session.UserId), Is.EqualTo(initialBankBalance));
        });
        await pair.CleanReturnAsync();
    }


    private static long ReadBankBalance(IServerDbManager database, ITaskManager tasks, NetUserId user)
    {
        var preferences = database.GetPlayerPreferencesAsync(user, default);
        tasks.BlockWaitOnTask(preferences);
        return ((HumanoidCharacterProfile) preferences.GetAwaiter().GetResult()!.SelectedCharacter).BankBalance;
    }

    private static void SeedActivity(ServerWallet wallet, Robust.Shared.Player.ICommonSession session,
        long ticks, int rate, string round, bool ready)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var participation = (IDictionary) typeof(ServerWallet).GetField("_participation", flags)!.GetValue(wallet)!;
        var data = participation[session]!;
        data.GetType().GetField("Active")!.SetValue(data, false);
        var buckets = (IDictionary) data.GetType().GetField("Buckets")!.GetValue(data)!;
        var bucketType = typeof(ServerWallet).GetNestedType("ActivityBucket", BindingFlags.NonPublic)!;
        var bucket = Activator.CreateInstance(bucketType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { LagoonEconomyRules.MoscowDay(DateTime.UtcNow), rate, round, ready }, null)!;
        buckets[bucket] = ticks;
    }

    private static void AwaitRewards(ITaskManager tasks, ServerWallet wallet)
    {
        // A reward becomes deliverable only after the background journal acknowledges it.
        tasks.BlockWaitOnTask((Task)typeof(ServerWallet).GetMethod("FlushOutbox", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(wallet, null)!);
        var drain = (Task) typeof(ServerWallet).GetField("_drainTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wallet)!;
        tasks.BlockWaitOnTask(drain);
        drain.GetAwaiter().GetResult();
        drain = (Task)typeof(ServerWallet).GetMethod("Drain", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(wallet, null)!;
        tasks.BlockWaitOnTask(drain);
        drain.GetAwaiter().GetResult();
    }

    private static T Find<T>(Control root, string name) where T : Control
        => Descendants(root).OfType<T>().Single(control => control.Name == name);

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (var child in root.Children)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private sealed class RewardRecorder : EntitySystem
    {
        public bool Enabled;
        public readonly List<LagoonCoinRewardEvent> Rewards = new();

        public override void Initialize()
        {
            base.Initialize();
            SubscribeNetworkEvent<LagoonCoinRewardEvent>(ev =>
            {
                if (Enabled) Rewards.Add(ev);
            });
        }
    }

}
