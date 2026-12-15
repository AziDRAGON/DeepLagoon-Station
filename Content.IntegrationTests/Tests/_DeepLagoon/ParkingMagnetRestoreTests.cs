using System.IO;
using System.Numerics;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Power.Components;
using Content.Server.Storage.Components;
using Content.Shared.Materials;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ParkingMagnetRestoreTests
{
    [Test]
    public async Task PostMapInitSnapshotResetsPickupTimersWithoutChangingMagnetSettings()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var timing = pair.Server.ResolveDependency<IGameTiming>();
            var maps = entities.System<SharedMapSystem>();
            var plating = new Tile(pair.Server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
            for (var x = 0; x < 6; x++)
                maps.SetTile(map.Grid, new Vector2i(x, 0), plating);
            entities.AddComponent<ParkingShuttleComponent>(map.Grid);
            var sourceLathe = entities.SpawnEntity("OreProcessor", map.GridCoords);
            var sourceReclaimer = entities.SpawnEntity("MaterialReclaimer", map.GridCoords.Offset(new Vector2(2, 0)));
            var sourceBag = entities.SpawnEntity("ConstructionBagOfHolding", map.GridCoords.Offset(new Vector2(4, 0)));
            var latheMagnet = entities.GetComponent<MaterialStorageMagnetPickupComponent>(sourceLathe);
            var reclaimerMagnet = entities.GetComponent<MaterialReclaimerMagnetPickupComponent>(sourceReclaimer);
            var bagMagnet = entities.GetComponent<MagnetPickupComponent>(sourceBag);
            latheMagnet.NextScan = reclaimerMagnet.NextScan = bagMagnet.NextScan = TimeSpan.FromDays(14);
            latheMagnet.MagnetEnabled = true;
            reclaimerMagnet.MagnetEnabled = false;
            bagMagnet.MagnetEnabled = false;
            latheMagnet.Range = reclaimerMagnet.Range = bagMagnet.Range = 1.25f;

            using var saved = new StringWriter();
            Assert.That(entities.System<MapLoaderSystem>().TrySaveGrid(map.Grid, saved), Is.True);
            var restored = entities.System<ParkingSystem>().LoadSnapshot(saved.ToString());
            (EntityUid Uid, T Magnet) RestoredMagnet<T>() where T : Component
            {
                var query = entities.AllEntityQueryEnumerator<T, TransformComponent>();
                (EntityUid Uid, T Magnet) result = default;
                var count = 0;
                while (query.MoveNext(out var uid, out var magnet, out var transform))
                {
                    if (transform.GridUid != restored) continue;
                    result = (uid, magnet);
                    count++;
                }
                Assert.That(count, Is.EqualTo(1));
                return result;
            }
            var (latheUid, lathe) = RestoredMagnet<MaterialStorageMagnetPickupComponent>();
            var (_, reclaimer) = RestoredMagnet<MaterialReclaimerMagnetPickupComponent>();
            var (_, bag) = RestoredMagnet<MagnetPickupComponent>();
            Assert.Multiple(() =>
            {
                Assert.That(lathe.NextScan, Is.LessThanOrEqualTo(timing.CurTime));
                Assert.That(reclaimer.NextScan, Is.LessThanOrEqualTo(timing.CurTime));
                Assert.That(bag.NextScan, Is.LessThanOrEqualTo(timing.CurTime));
                Assert.That(lathe.MagnetEnabled, Is.True);
                Assert.That(reclaimer.MagnetEnabled, Is.False);
                Assert.That(bag.MagnetEnabled, Is.False);
                Assert.That(new[] { lathe.Range, reclaimer.Range, bag.Range }, Is.All.EqualTo(1.25f));
            });

            // Return the loaded grid to a running map and let all three real scan loops run.
            entities.System<SharedTransformSystem>().SetCoordinates(restored,
                new EntityCoordinates(entities.System<SharedMapSystem>().GetMap(map.MapId), new Vector2(32, 0)));
            entities.System<MaterialStorageMagnetPickupSystem>().Update(0);
            entities.System<MaterialReclaimerMagnetPickupSystem>().Update(0);
            entities.System<MagnetPickupSystem>().Update(0);
            Assert.Multiple(() =>
            {
                Assert.That(lathe.NextScan, Is.GreaterThan(timing.CurTime).And.LessThanOrEqualTo(timing.CurTime + TimeSpan.FromSeconds(1)));
                Assert.That(reclaimer.NextScan, Is.GreaterThan(timing.CurTime).And.LessThanOrEqualTo(timing.CurTime + TimeSpan.FromSeconds(1)));
                Assert.That(bag.NextScan, Is.GreaterThan(timing.CurTime).And.LessThanOrEqualTo(timing.CurTime + TimeSpan.FromSeconds(1)));
            });

            var materials = entities.System<SharedMaterialStorageSystem>();
            var power = entities.GetComponent<ApcPowerReceiverComponent>(latheUid);
            power.NeedsPower = false;
            power.Powered = true;
            var oreBefore = materials.GetMaterialAmount(latheUid, "RawIron", localOnly: true);
            entities.SpawnEntity("SteelOre1", entities.GetComponent<TransformComponent>(latheUid).Coordinates.Offset(new Vector2(0.1f, 0)));
            lathe.NextScan = timing.CurTime;
            entities.System<MaterialStorageMagnetPickupSystem>().Update(0);
            Assert.That(materials.GetMaterialAmount(latheUid, "RawIron", localOnly: true), Is.EqualTo(oreBefore + 100),
                "A restored enabled magnet must actually collect nearby materials.");
        });
        await pair.CleanReturnAsync();
    }
}
