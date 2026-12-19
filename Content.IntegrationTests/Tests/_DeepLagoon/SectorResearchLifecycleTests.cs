using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Voyages;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Shared.GameTicking;
using Content.Shared.Database;
using Content.Shared._DeepLagoon.Voyages;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class SectorResearchLifecycleTests
{
    private static T Field<T>(object instance, string name) => (T)instance.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    [Test]
    public async Task CompletedOuterBranchRetiresOnlyIdleHistoryAndPublishesANewOrder()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var manager = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var voyages = server.EntMan.System<VoyageSystem>();
        var sectors = server.EntMan.System<SectorExpeditionSystem>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Complete(Task task) { tasks.BlockWaitOnTask(task); task.GetAwaiter().GetResult(); }
        await server.WaitAssertion(() =>
        {
            Complete(voyages.RefreshGalaxy());
            var backend = Field<ServerDbBase>(manager, "_db");
            var options = Field<Func<DbContextOptions<SqliteServerDbContext>>>(backend, "_options")();
            using (var db = new SqliteServerDbContext(options))
            {
                var row = db.LagoonEconomyRecords.Single(r => r.Id == "voyage:world:v2");
                var world = JsonSerializer.Deserialize<VoyageWorld>(row.Data)!;
                for (var ring = 0; ring < VoyageGalaxy.Rings; ring++) world.Known.Add($"sector-{ring}-0");
                world.Frontier[0] = 2;
                for (var depth = 0; depth <= 2; depth++)
                {
                    var id = SectorTravelRules.Node(0, depth);
                    world.Known.Add(id);
                    world.Research[id] = new SectorResearchProgress
                        { Completed = Enumerable.Range(0, SectorResearchDefinition.Count(id, world.Seed)).ToHashSet() };
                }
                row.Data = JsonSerializer.Serialize(world);
                db.SaveChanges();
            }
            Complete(voyages.RefreshGalaxy());
            var old = SectorTravelRules.Node(0, 1);
            var loading = Field<HashSet<(string, int)>>(sectors, "_planetLaunching");
            var created = Field<HashSet<(string, int)>>(sectors, "_createdPlanets");
            created.Add((old, 0));
            loading.Add((old, 0));
            var update = typeof(SectorExpeditionSystem).GetMethod("UpdateFrontier", flags)!;
            update.Invoke(sectors, null);
            Assert.That(Field<bool>(sectors, "_frontierBusy"), Is.False);
            Assert.That(voyages.WorldSnapshot.Frontier[0], Is.EqualTo(2));
            loading.Clear();
            typeof(SectorExpeditionSystem).GetField("_nextFrontier", flags)!.SetValue(sectors, TimeSpan.Zero);
            update.Invoke(sectors, null);
        });
        await PoolManager.WaitUntil(server, () => !Field<bool>(sectors, "_frontierBusy"), 1200);
        await server.WaitAssertion(() =>
        {
            var world = voyages.WorldSnapshot;
            var next = SectorTravelRules.Node(0, 3);
            Assert.That(world.Frontier[0], Is.EqualTo(3));
            Assert.That(Field<HashSet<(string, int)>>(sectors, "_createdPlanets"), Is.Empty);
            Assert.That(voyages.RouteGraph.SurveyPath(next), Is.Not.Empty);
            Assert.That(voyages.RouteGraph.Systems.Any(n => n.Id == "deep-0-1"), Is.False);
            Complete((Task)typeof(SectorExpeditionSystem).GetMethod("EnsureAutomaticOrders", flags)!.Invoke(sectors, null)!);
            var board = manager.ReadSectorResearchAsync(world.Cycle, Guid.Empty, 0);
            Complete(board);
            Assert.That(board.GetAwaiter().GetResult().Orders.Single(o => o.Sector == next).Remaining, Is.Positive);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ForcedEndAndImmediateRestartPreserveResearchButNormalEndStartsANewCycle()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server; var entities = server.EntMan;
        var manager = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var voyages = entities.System<VoyageSystem>();
        void Complete(Task task) { tasks.BlockWaitOnTask(task); task.GetAwaiter().GetResult(); }
        await server.WaitAssertion(() =>
        {
            Complete(voyages.RefreshGalaxy());
            var cycle = voyages.WorldSnapshot.Cycle;
            var backend = Field<ServerDbBase>(manager, "_db");
            var options = Field<Func<DbContextOptions<SqliteServerDbContext>>>(backend, "_options")();
            using (var db = new SqliteServerDbContext(options))
            {
                var row = db.LagoonEconomyRecords.Single(r => r.Id == "voyage:world:v2");
                var world = JsonSerializer.Deserialize<VoyageWorld>(row.Data)!;
                world.Research["echo"] = new SectorResearchProgress { Completed = [0, 2] };
                row.Data = JsonSerializer.Serialize(world); db.SaveChanges();
            }
            Complete(voyages.RefreshGalaxy());
            void AssertPreserved()
            {
                Complete(voyages.RefreshGalaxy());
                Assert.That(voyages.WorldSnapshot.Cycle, Is.EqualTo(cycle));
                Assert.That(voyages.WorldSnapshot.Closed, Is.False);
                Assert.That(voyages.WorldSnapshot.Research["echo"].Completed, Is.EquivalentTo(new[] { 0, 2 }));
            }
            // Cover both lifecycle notifications emitted by endround/restartround/API.
            var ticker = entities.System<GameTicker>();
            var forced = typeof(GameTicker).GetProperty(nameof(GameTicker.RoundEndForced))!;
            forced.SetValue(ticker, true);
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.InRound, GameRunLevel.PostRound));
            entities.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(1, TimeSpan.FromMinutes(5), forced: true));
            AssertPreserved();
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.PostRound, GameRunLevel.InRound));
            AssertPreserved();
            // restartroundnow can skip PostRound entirely.
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.InRound, GameRunLevel.PreRoundLobby));
            AssertPreserved();
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.PreRoundLobby, GameRunLevel.InRound));
            forced.SetValue(ticker, false);
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.InRound, GameRunLevel.PostRound));
            entities.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(2, TimeSpan.FromDays(7)));
            Complete(voyages.RefreshGalaxy());
            Assert.That(voyages.WorldSnapshot.Closed, Is.True);
            entities.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.PostRound, GameRunLevel.InRound));
            Complete(voyages.RefreshGalaxy());
            Assert.That(voyages.WorldSnapshot.Cycle, Is.Not.EqualTo(cycle));
            Assert.That(voyages.WorldSnapshot.Research, Is.Empty);
        });
        await pair.CleanReturnAsync();
    }
}
