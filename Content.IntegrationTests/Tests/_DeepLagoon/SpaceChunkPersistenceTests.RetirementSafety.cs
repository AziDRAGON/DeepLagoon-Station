using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server.Shuttles.Components;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Content.Shared.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    private static string SingleRegionFile(SpaceChunkSystem chunks, DiskScope disk)
    {
        var cold = (IDictionary)typeof(SpaceChunkSystem).GetField("_cold", Private)!.GetValue(chunks)!;
        var region = cold.Values.Cast<object>().Single();
        var path = (string)region.GetType().GetField("File")!.GetValue(region)!;
        Assert.That(Path.GetFullPath(path).StartsWith(disk.Path + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase), Is.True);
        return path;
    }

    [TestCase("mapCargo")]
    [TestCase("gridCargo")]
    [TestCase("owner")]
    [TestCase("checksum")]
    [TestCase("checksumAndFlight")]
    public async Task ChangedOriginalRollsBackBeforeDestructiveHandoff(string change)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var chunks = em.System<SpaceChunkSystem>();
        EntityUid original = default, extra = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            original = em.SpawnEntity("Crowbar", map.GridCoords);
            ExpireIdle(em);
        });
        await Pump(pair, () => chunks.IsRetiring(map.Grid.Owner));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.IsPaused(map.Grid), Is.True);
            var target = new EntityCoordinates(map.MapUid, new Vector2(.5f));
            if (change == "owner")
                em.EnsureComponent<ShipOwnershipComponent>(map.Grid);
            else if (change is "mapCargo" or "gridCargo")
            {
                extra = change == "mapCargo"
                    ? em.SpawnEntity("Screwdriver", new MapCoordinates(target.Position, map.MapId))
                    : em.SpawnEntity("Screwdriver", new EntityCoordinates(map.MapUid, new Vector2(30)));
                if (change == "gridCargo")
                    em.System<SharedTransformSystem>().SetCoordinates(extra, map.GridCoords);
                Assert.That(em.GetComponent<TransformComponent>(extra).GridUid, Is.EqualTo(map.Grid.Owner));
            }
            else
            {
                if (change == "checksumAndFlight")
                {
                    var maps = em.System<SharedMapSystem>();
                    var hyper = maps.CreateMap(out var id);
                    em.AddComponent<FTLMapComponent>(hyper);
                    var ship = maps.CreateGridEntity(id).Owner;
                    em.EnsureComponent<ShipOwnershipComponent>(ship);
                    em.EnsureComponent<ShuttleComponent>(ship);
                    var flight = em.AddComponent<FTLComponent>(ship);
                    flight.State = FTLState.Travelling;
                    flight.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 120);
                    flight.TargetCoordinates = target;
                }
                File.WriteAllText(SingleRegionFile(chunks, disk), "invalid snapshot before handoff");
            }
            Assert.That(chunks.PrepareArrival(target), Is.False);
        });
        await Pump(pair, () => chunks.SleepingRegions == 0 && em.EntityExists(map.Grid) && !em.IsPaused(map.Grid));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(chunks.RetiringEntities, Is.Zero);
            Assert.That(chunks.IsRetiring(map.Grid.Owner), Is.False);
            Assert.That(em.System<StagedMapDeletionSystem>().IsPending(map.Grid), Is.False);
            Assert.That(em.EntityExists(original), Is.True);
            if (extra.IsValid()) Assert.That(em.EntityExists(extra), Is.True);
            if (change == "owner") Assert.That(em.HasComponent<ShipOwnershipComponent>(map.Grid), Is.True);
            Assert.That(chunks.PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero)), Is.True);
        });
        await Finish(pair, disk);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task IsolatedOriginalRejectsLateTransfersAndRecoversWithVerifiedBackup(bool newOwner)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var chunks = em.System<SpaceChunkSystem>();
        EntityUid late = default, staging = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            em.System<MetaDataSystem>().SetEntityName(em.SpawnEntity("Crowbar", map.GridCoords), "DL-original-cargo");
            ExpireIdle(em);
        });
        await Pump(pair, () => chunks.IsStagingMap(em.GetComponent<TransformComponent>(map.Grid).MapUid));
        await pair.Server.WaitAssertion(() =>
        {
            staging = em.GetComponent<TransformComponent>(map.Grid).MapUid!.Value;
            late = em.SpawnEntity("Screwdriver", new MapCoordinates(new Vector2(.5f), map.MapId));
            Assert.That(em.GetComponent<TransformComponent>(late).GridUid, Is.Not.EqualTo(map.Grid.Owner));
            var deletion = em.System<StagedMapDeletionSystem>();
            Assert.That(deletion.IsPendingAt(map.GridCoords), Is.True);
            Assert.That(chunks.PrepareArrival(map.GridCoords), Is.False);
            Assert.That(chunks.ProtectFromWorldgenGc(map.Grid), Is.True);
            chunks.Update(0);
            Assert.That(deletion.IsPending(map.Grid), Is.True);
            if (newOwner)
                em.EnsureComponent<ShipOwnershipComponent>(map.Grid);
            else
                em.System<SharedTransformSystem>().SetCoordinates(late, map.GridCoords);
            for (var i = 0; i < 10; i++) deletion.Update(0);
            Assert.That(em.EntityExists(map.Grid), Is.True);
            Assert.That(em.EntityExists(late), Is.True);
            if (newOwner)
                em.RemoveComponent<ShipOwnershipComponent>(map.Grid);
            else
                em.System<SharedTransformSystem>().SetCoordinates(late, new EntityCoordinates(map.MapUid, new Vector2(30)));
            File.WriteAllText(SingleRegionFile(chunks, disk), "primary damaged while in queue");
            Assert.That(chunks.PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero)), Is.False);
        });
        await Pump(pair, () => chunks.SleepingRegions == 0 && !em.EntityExists(staging));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(late), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(Named(em, "DL-original-cargo")).MapUid, Is.EqualTo(map.MapUid));
            Assert.That(em.EntityExists(map.Grid), Is.False);
            Assert.That(chunks.RetiringEntities, Is.Zero);
        });
        await Finish(pair, disk);
    }
}
