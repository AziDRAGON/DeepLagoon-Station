using System.Collections;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task ResidentScanDropsDeletedAndReparentedRootsWithoutWaitingForAScan()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid survivor = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var system = em.System<SpaceChunkSystem>();
            var scan = (ICollection) typeof(SpaceChunkSystem).GetField("_scan", Private)!.GetValue(system)!;
            var transform = em.System<SharedTransformSystem>();
            var space = new EntityCoordinates(map.MapUid, new Vector2(500));
            survivor = em.SpawnEntity("Screwdriver", space);

            // No update between operations. The scan can be suspended while
            // snapshots wait for originals to finish retiring.
            for (var i = 0; i < 128; i++)
            {
                var temporary = em.SpawnEntity("Crowbar", space);
                em.DeleteEntity(temporary);
            }
            Assert.That(scan, Is.EquivalentTo(new[] { map.Grid.Owner, survivor }));
            for (var i = 0; i < 4; i++)
            {
                transform.SetCoordinates(survivor, map.GridCoords);
                Assert.That(scan, Is.EquivalentTo(new[] { map.Grid.Owner }));
                transform.SetCoordinates(survivor, space);
                transform.SetCoordinates(survivor, new EntityCoordinates(map.MapUid, new Vector2(700)));
                Assert.That(scan, Is.EquivalentTo(new[] { map.Grid.Owner, survivor }));
            }
            em.DeleteEntity(map.Grid);
            Assert.That(scan, Is.EquivalentTo(new[] { survivor }));
            ExpireIdle(em);
        });

        await Pump(pair, () => !em.EntityExists(survivor) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() =>
        {
            var system = em.System<SpaceChunkSystem>();
            Assert.That(system.TrackedRoots, Is.Zero);
            Assert.That((ICollection) typeof(SpaceChunkSystem).GetField("_scan", Private)!.GetValue(system)!, Is.Empty);
        });
        await Finish(pair, disk);
    }
}
