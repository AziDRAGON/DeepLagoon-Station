using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server.Administration;
using Content.Server.Mind;
using Content.Server.Shuttles.Components;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Administration;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Content.Shared.Timing;
using Moq;
using Robust.Server.Console;
using Robust.Shared.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    private sealed record RecoveryScene(SpaceMap Map, EntityUid RetiringRoot, EntityUid Ship, object Region);

    private async Task<RecoveryScene> CreateRecoveryScene(Harness pair, Vector2? destination = null)
    {
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid distant = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.System<MetaDataSystem>().SetEntityName(map.Grid, "DL-traw-wreck");
            em.System<MetaDataSystem>().SetEntityName(em.SpawnEntity("Crowbar", map.GridCoords), "DL-traw-cargo");
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            if (destination is { } point)
            {
                var maps = em.System<SharedMapSystem>();
                var grid = maps.CreateGridEntity(map.MapId);
                maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
                em.System<SharedTransformSystem>().SetCoordinates(grid, new EntityCoordinates(map.MapUid, point));
                distant = grid.Owner;
            }
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && !em.EntityExists(distant) &&
            em.System<SpaceChunkSystem>().SleepingRegions == (destination.HasValue ? 2 : 1) &&
            typeof(SpaceChunkSystem).GetField("_work", Private)!.GetValue(em.System<SpaceChunkSystem>()) == null);
        RecoveryScene scene = null;
        await pair.Server.WaitAssertion(() =>
        {
            var system = em.System<SpaceChunkSystem>();
            var region = ((IDictionary)typeof(SpaceChunkSystem).GetField("_cold", Private)!.GetValue(system)!).Values
                .Cast<object>().Single(value => ((Box2)value.GetType().GetField("Bounds")!.GetValue(value)!).Contains(Vector2.Zero));
            var maps = em.System<SharedMapSystem>();
            var original = maps.CreateGridEntity(map.MapId);
            maps.SetTile(original, Vector2i.Zero, map.Tile.Tile);
            em.System<MetaDataSystem>().SetEntityPaused(original, true);
            ((HashSet<EntityUid>)typeof(SpaceChunkSystem).GetField("_retiring", Private)!.GetValue(system)!).Add(original);
            em.System<StagedMapDeletionSystem>().Queue(original);
            // Recreate the observed dependency: the snapshot is durable, but
            // its old frozen grid is still alive in the deletion backlog.
            region.GetType().GetField("RetiringRoots")!.SetValue(region, new[] { original.Owner });
            var ship = maps.CreateGridEntity(map.MapId);
            maps.SetTile(ship, Vector2i.Zero, map.Tile.Tile);
            em.EnsureComponent<ShipOwnershipComponent>(ship);
            em.System<SharedTransformSystem>().SetCoordinates(ship, new EntityCoordinates(map.MapUid, new Vector2(20, 0)));
            em.System<MetaDataSystem>().SetEntityPaused(ship, true);
            var held = (Dictionary<EntityUid, (EntityUid Map, Box2 Bounds)>)typeof(SpaceChunkSystem).GetField("_held", Private)!.GetValue(system)!;
            held[ship] = (map.MapUid, Box2.CenteredAround(Vector2.Zero, new Vector2(128)));
            scene = new(map, original, ship, region);
        });
        return scene;
    }

    [Test]
    public async Task TrawReportsMovedOriginalAndRecoversIndependentFtlDestination()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var target = new Vector2(3000, 0);
        var scene = await CreateRecoveryScene(pair, target);
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = em.System<SharedMapSystem>();
            var otherMap = maps.CreateMap(out _);
            em.System<SharedTransformSystem>().SetCoordinates(scene.RetiringRoot, new EntityCoordinates(otherMap, Vector2.Zero));
            em.System<MetaDataSystem>().SetEntityPaused(scene.RetiringRoot, true);
            var flight = em.AddComponent<FTLComponent>(scene.Ship);
            flight.State = FTLState.Starting;
            flight.TargetCoordinates = new EntityCoordinates(scene.Map.MapUid, target);
            var chunks = em.System<SpaceChunkSystem>();
            var output = chunks.RecoverShuttles(new[] { scene.Ship });
            Assert.That(output, Does.Contain("родитель отличается от исходной карты"));
            Assert.That(output, Does.Contain("областей первыми на загрузку: 1"));
            Assert.That(em.GetComponent<TransformComponent>(scene.RetiringRoot).ParentUid, Is.EqualTo(otherMap));
            Assert.That(em.IsPaused(scene.Ship), Is.True);
            Assert.That(flight.State, Is.EqualTo(FTLState.Starting));
            var cold = (IDictionary)typeof(SpaceChunkSystem).GetField("_cold", Private)!.GetValue(chunks)!;
            var urgent = (LinkedList<Guid>)typeof(SpaceChunkSystem).GetField("_urgentRequestQueue", Private)!.GetValue(chunks)!;
            var prioritized = cold[urgent.Single()]!;
            var bounds = (Box2)prioritized.GetType().GetField("Bounds")!.GetValue(prioritized)!;
            Assert.That(bounds.Contains(target), Is.True);
        });
        await Finish(pair, disk);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TrawCommandRestoresBlockedShipWithoutRemovingFlightStateOrCargo(bool ftl)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var scene = await CreateRecoveryScene(pair);
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            FTLComponent flight = null;
            EntityUid ftlMap = default;
            if (ftl)
            {
                ftlMap = em.System<SharedMapSystem>().CreateMap(out _);
                em.AddComponent<FTLMapComponent>(ftlMap);
                em.System<SharedTransformSystem>().SetCoordinates(scene.Ship, new EntityCoordinates(ftlMap, Vector2.Zero));
                em.System<MetaDataSystem>().SetEntityPaused(scene.Ship, false);
                em.EnsureComponent<ShuttleComponent>(scene.Ship);
                flight = em.AddComponent<FTLComponent>(scene.Ship);
                flight.State = FTLState.Travelling;
                flight.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 120);
                flight.TargetCoordinates = new EntityCoordinates(scene.Map.MapUid, Vector2.Zero);
            }
            var host = pair.Server.ResolveDependency<IServerConsoleHost>();
            var shell = new Mock<IConsoleShell>();
            var id = em.GetNetEntity(scene.Ship).ToString();
            host.AvailableCommands["traw"].Execute(shell.Object, "traw " + id, new[] { id });
            shell.Verify(s => s.WriteError(It.IsAny<string>()), Times.Never);
            Assert.That(em.EntityExists(scene.RetiringRoot), Is.False);
            Assert.That(em.EntityExists(scene.Ship), Is.True);
            Assert.That(em.GetComponent<MetaDataComponent>(scene.Map.MapUid).EntityPaused, Is.False);
            if (ftl)
            {
                Assert.That(em.GetComponent<FTLComponent>(scene.Ship), Is.SameAs(flight));
                Assert.That(flight.State, Is.EqualTo(FTLState.Travelling));
                Assert.That(em.GetComponent<TransformComponent>(scene.Ship).MapUid, Is.EqualTo(ftlMap));
            }
            else Assert.That(em.GetComponent<MetaDataComponent>(scene.Ship).EntityPaused, Is.True,
                "The command must wait for safe restoration rather than unpausing into an absent hull.");
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0 &&
            (ftl || !em.GetComponent<MetaDataComponent>(scene.Ship).EntityPaused));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(Named(em, "DL-traw-wreck")), Is.True);
            Assert.That(em.EntityExists(Named(em, "DL-traw-cargo")), Is.True);
            Assert.That(em.EntityExists(scene.Ship), Is.True);
        });
        await Finish(pair, disk);
    }

    [TestCase("checksum")]
    [TestCase("direct-grid-flight")]
    [TestCase("arriving")]
    [TestCase("offline-body")]
    [TestCase("mind")]
    [TestCase("unconfirmed")]
    [TestCase("invalid-batch")]
    public async Task TrawRejectsUnsafeRecoveryBeforeDeletingOldCopies(string reason)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var scene = await CreateRecoveryScene(pair);
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var system = em.System<SpaceChunkSystem>();
            var file = (string)scene.Region.GetType().GetField("File")!.GetValue(scene.Region)!;
            var bytes = File.ReadAllBytes(file);
            var inputs = new List<EntityUid> { scene.Ship };
            if (reason == "checksum") File.WriteAllText(file, "corrupted snapshot");
            if (reason == "offline-body")
            {
                var body = em.SpawnEntity(null, new EntityCoordinates(scene.RetiringRoot, Vector2.Zero));
                em.AddComponent<Content.Server._NF.Bank.BankCharacterComponent>(body).User = Guid.NewGuid();
            }
            if (reason is "direct-grid-flight" or "arriving")
            {
                var hyperspace = em.System<SharedMapSystem>().CreateMap(out _);
                em.AddComponent<FTLMapComponent>(hyperspace);
                var other = em.SpawnEntity(null, new EntityCoordinates(hyperspace, Vector2.Zero));
                var flight = em.AddComponent<FTLComponent>(other);
#pragma warning disable RA0002 // Deliberately simulate a second flight outside the recovery request.
                flight.State = reason == "arriving" ? FTLState.Arriving : FTLState.Travelling;
                flight.TargetCoordinates = new EntityCoordinates(
                    reason == "arriving" ? scene.Map.MapUid : scene.RetiringRoot, Vector2.Zero);
#pragma warning restore RA0002
            }
            if (reason == "mind")
            {
                var body = em.SpawnEntity("MobHumanDummy", new EntityCoordinates(scene.RetiringRoot, new Vector2(.5f)));
                var minds = em.System<MindSystem>();
                minds.TransferTo(minds.CreateMind(null, "Protected character"), body);
            }
            if (reason == "unconfirmed")
                ((HashSet<EntityUid>)typeof(SpaceChunkSystem).GetField("_retiring", Private)!.GetValue(system)!).Remove(scene.RetiringRoot);
            if (reason == "invalid-batch") inputs.Add(scene.Map.MapUid);
            try
            {
                Assert.That(() => system.RecoverShuttles(inputs), Throws.Exception);
                Assert.That(em.EntityExists(scene.RetiringRoot), Is.True);
                Assert.That(em.EntityExists(scene.Ship), Is.True);
                Assert.That(em.GetComponent<MetaDataComponent>(scene.Ship).EntityPaused, Is.True);
                Assert.That(File.Exists(file), Is.True);
                Assert.That(system.SleepingRegions, Is.EqualTo(1));
            }
            finally { File.WriteAllBytes(file, bytes); }
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task TrawIsAutoRegisteredForDebugAndDoesNotClearUnrelatedPauses()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var command = pair.Server.ResolveDependency<IServerConsoleHost>().AvailableCommands["traw"];
            Assert.That(command, Is.TypeOf<TrawCommand>());
            Assert.That(command.GetType().GetCustomAttribute<AdminCommandAttribute>()!.Flags, Is.EqualTo(AdminFlags.Debug));
            em.System<MetaDataSystem>().SetEntityPaused(map.Grid, true);
            em.System<SpaceChunkSystem>().RecoverShuttles(new[] { map.Grid.Owner });
            Assert.That(em.GetComponent<MetaDataComponent>(map.Grid).EntityPaused, Is.True);
            var shell = new Mock<IConsoleShell>();
            command.Execute(shell.Object, "traw not-an-id", new[] { "not-an-id" });
            shell.Verify(s => s.WriteError(It.IsAny<string>()), Times.Once);
        });
    }
}
