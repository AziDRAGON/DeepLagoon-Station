using System.Numerics;
using Content.Server.Power.Components;
using Content.Server.Storage.Components;
using Content.Shared.Materials;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MachineMagnetTests
{
    [Test]
    public async Task GeneratorsBackOffWhenIdle()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var timing = pair.Server.ResolveDependency<IGameTiming>();
            var generator = e.SpawnEntity("PortableGeneratorPacman", map.GridCoords);
            var magnet = e.GetComponent<MaterialStorageMagnetPickupComponent>(generator);
            var pickup = e.System<MaterialStorageMagnetPickupSystem>();
            Assert.That(pickup.ToggleMagnet(generator, magnet), Is.True);
            pickup.Update(0);
            Assert.That(magnet.NextScan - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(3)));

            var materials = e.System<SharedMaterialStorageSystem>();
            var before = materials.GetMaterialAmount(generator, "FuelGradePlasma", localOnly: true);
            e.SpawnEntity("SheetPlasma1", map.GridCoords.Offset(new Vector2(0.1f, 0)));
            pickup.Update(0);
            Assert.That(materials.GetMaterialAmount(generator, "FuelGradePlasma", localOnly: true), Is.EqualTo(before));

            Assert.That(pickup.ToggleMagnet(generator, magnet), Is.False);
            Assert.That(pickup.ToggleMagnet(generator, magnet), Is.True);
            pickup.Update(0);
            Assert.That(materials.GetMaterialAmount(generator, "FuelGradePlasma", localOnly: true), Is.EqualTo(before + 100));
            Assert.That(magnet.NextScan - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(1)));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(4)]
    [TestCase(5)]
    public async Task GeneratorPicksUpOverlappingFixturesRegardlessOfMaterialCount(int materialCount)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var origin = map.GridCoords.Offset(new Vector2(0.5f, 0.5f));
            var generator = e.SpawnEntity("PortableGeneratorPacman", origin);
            var magnet = e.GetComponent<MaterialStorageMagnetPickupComponent>(generator);
            Assert.That(magnet.Range, Is.EqualTo(1f));

            // The sheet extends 0.25 units from its center. Only the first fixture overlaps.
            var edge = origin.Offset(new Vector2(1.1f, 0));
            var outside = origin.Offset(new Vector2(0, 1.4f));
            maps.SetTile(map.Grid, edge, map.Tile.Tile);
            maps.SetTile(map.Grid, outside, map.Tile.Tile);
            var overlappingSheet = e.SpawnEntity("SheetPlasma1", edge);
            var distantSheet = e.SpawnEntity("SheetPlasma1", outside);

            // The typed lookup switches algorithms above four components globally at range 1.
            for (var i = e.Count<MaterialComponent>(); i < materialCount; i++)
                e.SpawnEntity("SheetPlasma1", MapCoordinates.Nullspace);
            Assert.That(e.Count<MaterialComponent>(), Is.EqualTo(materialCount));

            var materials = e.System<SharedMaterialStorageSystem>();
            var before = materials.GetMaterialAmount(generator, "FuelGradePlasma", localOnly: true);
            var pickup = e.System<MaterialStorageMagnetPickupSystem>();
            Assert.That(pickup.ToggleMagnet(generator, magnet), Is.True);
            pickup.Update(0);

            Assert.That(e.EntityExists(overlappingSheet), Is.False);
            Assert.That(e.EntityExists(distantSheet), Is.True);
            Assert.That(materials.GetMaterialAmount(generator, "FuelGradePlasma", localOnly: true), Is.EqualTo(before + 100));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ReclaimerBacksOffOnEmptyFloorAndTakesOneTimedJob()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        EntityUid machine = default;
        await pair.Server.WaitAssertion(() =>
        {
            machine = e.SpawnEntity("MaterialReclaimer", map.GridCoords);
            e.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
        });
        await pair.RunSeconds(1);
        await pair.Server.WaitAssertion(() =>
        {
            var timing = pair.Server.ResolveDependency<IGameTiming>();
            var pickup = e.System<MaterialReclaimerMagnetPickupSystem>();
            var magnet = e.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine);
            Assert.That(magnet.MagnetEnabled, Is.True);
            magnet.NextScan = timing.CurTime;
            pickup.Update(0);
            Assert.That(magnet.NextScan - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(1.5)));

            var first = e.SpawnEntity("Screwdriver", map.GridCoords);
            var second = e.SpawnEntity("Screwdriver", map.GridCoords);
            var reclaimer = e.System<SharedMaterialReclaimerSystem>();
            reclaimer.SetReclaimerEnabled(machine, false);
            magnet.NextScan = timing.CurTime;
            pickup.Update(0);
            Assert.That(e.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);
            reclaimer.SetReclaimerEnabled(machine, true);
            magnet.NextScan = timing.CurTime;
            pickup.Update(0);
            Assert.That(e.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.True);
            Assert.That(magnet.NextScan - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(1)));
            magnet.NextScan = timing.CurTime;
            pickup.Update(0);
            var firstInserted = e.GetComponent<TransformComponent>(first).ParentUid == machine;
            var secondInserted = e.GetComponent<TransformComponent>(second).ParentUid == machine;
            Assert.That(firstInserted, Is.Not.EqualTo(secondInserted));
        });
        await pair.CleanReturnAsync();
    }
}
