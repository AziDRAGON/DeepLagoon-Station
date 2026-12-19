using System.Collections.Generic;
using System.Linq;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.GridClaimer;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server.Storage.Components;
using Content.Server.Worldgen.Systems.Debris;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Materials;
using Content.Shared.Materials.OreSilo;
using Content.Shared.Power;
using Content.Shared.Stacks;
using Content.Shared.Station.Components;
using Content.Shared.Storage;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MagnetGridTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task OreMagnetRespectsOtherDecks(bool otherShip, bool docked)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var transforms = e.System<SharedTransformSystem>();
            var ship = maps.CreateGridEntity(map.MapId);
            transforms.SetCoordinates(ship, new EntityCoordinates(map.MapUid, 3, 0));
            e.EnsureComponent<ShuttleComponent>(ship);
            if (otherShip)
                e.EnsureComponent<ShuttleComponent>(map.Grid);
            else
                e.EnsureComponent<StationMemberComponent>(map.Grid).Station = e.SpawnEntity(null, map.MapCoords);
            for (var x = 0; x < 3; x++)
            for (var y = 0; y < 2; y++)
            {
                maps.SetTile(map.Grid, new Vector2i(x, y), map.Tile.Tile);
                maps.SetTile(ship, new Vector2i(x, y), map.Tile.Tile);
            }

            EntityUid Spawn(string id, EntityUid grid, float x, float y) =>
                e.SpawnEntity(id, new EntityCoordinates(grid, x, y));

            if (docked)
            {
                var a = Spawn("AirlockShuttle", map.Grid, 2.5f, 1.5f);
                var b = Spawn("AirlockShuttle", ship, .5f, 1.5f);
                transforms.SetLocalRotation(a, Angle.FromDegrees(90));
                transforms.SetLocalRotation(b, Angle.FromDegrees(270));
                var port = e.GetComponent<DockingComponent>(a);
                e.System<DockingSystem>().Dock((a, port), (b, e.GetComponent<DockingComponent>(b)));
                Assert.That(port.DockedWith, Is.EqualTo(b));
            }

            var magnet = Spawn("MachineOreMagnet", ship, .5f, .5f);
            var target = Spawn("MachineMaterialSilo", ship, 1.5f, .5f);
            var source = Spawn("MachineMaterialSilo", map.Grid, .5f, .5f);
            foreach (var machine in new[] { magnet, target, source })
            {
                var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
                power.NeedsPower = false;
                power.Powered = true;
            }

            // Cover both direct transfer and the fallback into the magnet's storage.
            if (docked)
            {
                e.EventBus.RaiseLocalEvent(target, new ToggleOreSiloClientMessage(e.GetNetEntity(magnet)));
                Assert.That(e.System<SharedOreSiloSystem>().GetAvailableSilo(magnet), Is.EqualTo(target));
            }

            var storage = e.System<MaterialStorageSystem>();
            var pallet = Spawn("CargoPalletSell", map.Grid, 2.5f, .5f);
            Assert.That(storage.TryChangeMaterialAmount(source, "RawIron", 700), Is.True);
            var cargo = storage.EjectMaterial(source, "RawIron", coordinates: e.GetComponent<TransformComponent>(pallet).Coordinates).Single();
            Assert.That(e.GetComponent<TransformComponent>(cargo).GridUid, Is.EqualTo(map.Grid.Owner));
            var floor = Spawn("SteelOre1", map.Grid, 1.5f, .5f);
            var own = Spawn("CargoPalletSell", ship, 2.5f, .5f);
            e.SpawnEntity("SteelOre1", e.GetComponent<TransformComponent>(own).Coordinates);
            // The ore fixture extends 0.2 past its center, across the 30-unit boundary.
            var space = Spawn("SteelOre1", map.MapUid, 33.6f, .5f);
            var distant = Spawn("SteelOre1", map.MapUid, 3.5f, 30.9f);
            Assert.That(e.GetComponent<TransformComponent>(space).GridUid, Is.Null);
            var rock = maps.CreateGridEntity(map.MapId);
            transforms.SetCoordinates(rock, new EntityCoordinates(map.MapUid, 12, 0));
            maps.SetTile(rock, Vector2i.Zero, map.Tile.Tile);
            e.EnsureComponent<WorldgenAsteroidComponent>(rock);
            Spawn("SteelOre1", rock, .5f, .5f);

            var pickup = e.System<MagnetPickupSystem>();
            var settings = e.GetComponent<MagnetPickupComponent>(magnet);
            Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
            int OnDeck(EntityUid id) => e.TryGetComponent<TransformComponent>(id, out var t) &&
                t.GridUid == map.Grid.Owner ? e.GetComponent<StackComponent>(id).Count : 0;
            int Stored() => e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities
                .Sum(id => e.GetComponent<StackComponent>(id).Count);
            Assert.Multiple(() =>
            {
                for (var scan = 1; scan <= 2; scan++)
                {
                    settings.NextScan = TimeSpan.Zero;
                    pickup.Update(0);
                    var received = storage.GetMaterialAmount(target, "RawIron", localOnly: true);
                    TestContext.Out.WriteLine($"ship={otherShip} docked={docked} scan={scan} pallet={OnDeck(cargo)} floor={OnDeck(floor)} magnet={Stored()} silo={received}");
                    Assert.That(storage.GetMaterialAmount(source, "RawIron", localOnly: true), Is.Zero);
                    Assert.That(OnDeck(cargo), Is.EqualTo(7));
                    Assert.That(OnDeck(floor), Is.EqualTo(1));
                    Assert.That(e.GetComponent<TransformComponent>(distant).ParentUid, Is.EqualTo(map.MapUid));
                    Assert.That(Stored(), Is.EqualTo(docked ? 0 : 3));
                    Assert.That(received, Is.EqualTo(docked ? 300 : 0));
                }
            });

            // A deliberate insertion is independent of the automatic pickup policy.
            Assert.That(e.System<SharedStorageSystem>().Insert(magnet, floor, out _), Is.True);
            Assert.That(Stored(), Is.EqualTo(docked ? 1 : 4));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OreMagnetCollectsLooseOreOnlyFromUnoccupiedDebris()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var transforms = e.System<SharedTransformSystem>();
            var magnet = e.SpawnEntity("MachineOreMagnet", map.GridCoords);
            var power = e.GetComponent<ApcPowerReceiverComponent>(magnet);
            power.NeedsPower = false;
            power.Powered = true;
            Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);

            EntityUid Deck(int x)
            {
                var grid = maps.CreateGridEntity(map.MapId);
                transforms.SetCoordinates(grid, new EntityCoordinates(map.MapUid, x, 0));
                maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
                return grid.Owner;
            }

            var wreck = Deck(3);
            var blue = Deck(6);
            var pile = Deck(9);
            var asteroid = Deck(12);
            e.EnsureComponent<WorldgenWreckComponent>(wreck);
            e.EnsureComponent<SpaceBlueWreckComponent>(blue);
            e.EnsureComponent<SpaceScrapPileComponent>(pile);
            e.EnsureComponent<WorldgenAsteroidComponent>(asteroid);

            var station = Deck(15);
            var claimed = Deck(18);
            var owned = Deck(21);
            e.EnsureComponent<WorldgenWreckComponent>(station);
            e.EnsureComponent<StationMemberComponent>(station).Station = e.SpawnEntity(null, map.MapCoords);
            e.EnsureComponent<SpaceBlueWreckComponent>(claimed);
            e.EnsureComponent<ClaimableGridComponent>(claimed).ClaimedBy.Add(e.SpawnEntity(null, map.MapCoords));
            e.EnsureComponent<SpaceScrapPileComponent>(owned);
            e.EnsureComponent<ShipOwnershipComponent>(owned).OwnerUserId = new NetUserId(Guid.NewGuid());

            EntityUid Spawn(string id, EntityUid grid) =>
                e.SpawnEntity(id, new EntityCoordinates(grid, .5f, .5f));

            var box = Spawn("OreBox", wreck);
            e.GetComponent<MagnetPickupComponent>(box).MagnetEnabled = false;
            var boxed = Spawn("ScrapOre4", wreck);
            Assert.That(e.System<SharedStorageSystem>().Insert(box, boxed, out _), Is.True);

            var protectedOre = new List<(EntityUid Grid, EntityUid Iron, EntityUid Scrap)>();
            foreach (var grid in new[] { wreck, blue, pile, asteroid, station, claimed, owned })
            {
                var iron = Spawn("SteelOre1", grid);
                var scrap = Spawn("ScrapOre4", grid);
                Assert.That(e.GetComponent<TransformComponent>(iron).GridUid, Is.EqualTo(grid));
                Assert.That(e.GetComponent<TransformComponent>(scrap).GridUid, Is.EqualTo(grid));
                if (grid == station || grid == claimed || grid == owned)
                    protectedOre.Add((grid, iron, scrap));
            }

            int Stored(string type) => e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities
                .Select(id => e.GetComponent<StackComponent>(id))
                .Where(stack => stack.StackTypeId.Id == type)
                .Sum(stack => stack.Count);

            for (var scan = 0; scan < 2; scan++)
            {
                e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
                e.System<MagnetPickupSystem>().Update(0);
                Assert.That(Stored("SteelOre"), Is.EqualTo(4));
                Assert.That(Stored("ScrapOre"), Is.EqualTo(16));
                Assert.That(e.GetComponent<StorageComponent>(box).Container.ContainedEntities, Does.Contain(boxed));
                Assert.That(e.GetComponent<StackComponent>(boxed).Count, Is.EqualTo(4));
                foreach (var (grid, iron, scrap) in protectedOre)
                {
                    Assert.That(e.GetComponent<TransformComponent>(iron).ParentUid, Is.EqualTo(grid));
                    Assert.That(e.GetComponent<TransformComponent>(scrap).ParentUid, Is.EqualTo(grid));
                    Assert.That(e.GetComponent<StackComponent>(iron).Count, Is.EqualTo(1));
                    Assert.That(e.GetComponent<StackComponent>(scrap).Count, Is.EqualTo(4));
                }
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("OreBag")]
    [TestCase("OreBagOfHolding")]
    [TestCase("OreBox")]
    [TestCase("NFMagnetBoxOre")]
    public async Task PortableMagnetStillCollectsAcrossGrids(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var ship = maps.CreateGridEntity(map.MapId);
            e.System<SharedTransformSystem>().SetCoordinates(ship, new EntityCoordinates(map.MapUid, 1, 0));
            maps.SetTile(ship, Vector2i.Zero, map.Tile.Tile);
            var magnet = e.SpawnEntity(prototype, new EntityCoordinates(ship, .5f, .5f));
            var ore = e.SpawnEntity("SteelOre1", new EntityCoordinates(map.Grid, .5f, .5f));
            Assert.That(e.GetComponent<TransformComponent>(magnet).GridUid, Is.EqualTo(ship.Owner));
            Assert.That(e.GetComponent<TransformComponent>(ore).GridUid, Is.EqualTo(map.Grid.Owner));

            var settings = e.GetComponent<MagnetPickupComponent>(magnet);
            if (!settings.MagnetCanBeEnabled)
                Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);

            settings.NextScan = TimeSpan.Zero;
            e.System<MagnetPickupSystem>().Update(0);
            Assert.That(e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities, Does.Contain(ore));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MachineOreMagnet")]
    [TestCase("MachineMaterialSilo")]
    public async Task StationaryMagnetAcceptsGeneratedAsteroidButNotShip(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var transforms = e.System<SharedTransformSystem>();
            // Use the biome's prototype and its generated floor, without adding any mining markers.
            var rock = e.SpawnEntity("NFAsteroidDebrisSmall", new EntityCoordinates(map.MapUid, 50, 0));
            var edge = maps.GetAllTiles(rock, e.GetComponent<MapGridComponent>(rock)).MaxBy(tile => tile.X);
            var x = 50 + edge.X;
            transforms.SetCoordinates(map.Grid, new EntityCoordinates(map.MapUid, x + 1, edge.Y));
            var ship = maps.CreateGridEntity(map.MapId);
            transforms.SetCoordinates(ship, new EntityCoordinates(map.MapUid, x + 2, edge.Y));
            maps.SetTile(ship, Vector2i.Zero, map.Tile.Tile);
            e.EnsureComponent<ShuttleComponent>(ship);

            var machine = e.SpawnEntity(prototype, new EntityCoordinates(map.Grid, .5f, .5f));
            var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
            power.NeedsPower = false;
            power.Powered = true;
            var mined = e.SpawnEntity("SteelOre1", new EntityCoordinates(rock, edge.X + .5f, edge.Y + .5f));
            var cargo = e.SpawnEntity("SteelOre1", new EntityCoordinates(ship, .5f, .5f));
            Assert.That(e.GetComponent<TransformComponent>(mined).GridUid, Is.EqualTo(rock));
            Assert.That(e.GetComponent<TransformComponent>(cargo).GridUid, Is.EqualTo(ship.Owner));

            var oreMagnet = prototype == "MachineOreMagnet";
            if (oreMagnet)
                Assert.That(e.System<ItemToggleSystem>().TryActivate((machine, null)), Is.True);
            else
                e.GetComponent<MaterialStorageMagnetPickupComponent>(machine).MagnetEnabled = true;

            for (var scan = 0; scan < 2; scan++)
            {
                if (oreMagnet)
                {
                    e.GetComponent<MagnetPickupComponent>(machine).NextScan = TimeSpan.Zero;
                    e.System<MagnetPickupSystem>().Update(0);
                    Assert.That(e.GetComponent<StorageComponent>(machine).Container.ContainedEntities, Does.Contain(mined));
                }
                else
                {
                    e.GetComponent<MaterialStorageMagnetPickupComponent>(machine).NextScan = TimeSpan.Zero;
                    e.System<MaterialStorageMagnetPickupSystem>().Update(0);
                    Assert.That(e.System<MaterialStorageSystem>().GetMaterialAmount(machine, "RawIron", localOnly: true), Is.EqualTo(100));
                }

                Assert.That(e.GetComponent<TransformComponent>(cargo).ParentUid, Is.EqualTo(ship.Owner));
                Assert.That(e.GetComponent<StackComponent>(cargo).Count, Is.EqualTo(1));
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MachineMaterialSilo")]
    [TestCase("OreProcessor")]
    [TestCase("MaterialReclaimer")]
    public async Task NeighboringMachineKeepsItsOwnPickup(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var ship = e.System<SharedMapSystem>().CreateGridEntity(map.MapId);
            e.System<SharedTransformSystem>().SetCoordinates(ship, new EntityCoordinates(map.MapUid, 1, 0));
            e.System<SharedMapSystem>().SetTile(ship, Vector2i.Zero, map.Tile.Tile);
            var machine = e.SpawnEntity(prototype, new EntityCoordinates(ship, .5f, .5f));
            var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
            power.NeedsPower = false;
            power.Powered = true;
            var reclaimer = prototype == "MaterialReclaimer";
            var item = reclaimer ? "Screwdriver" : "SteelOre1";
            var foreign = e.SpawnEntity(item, new EntityCoordinates(map.Grid, .95f, .5f));
            Assert.That(e.GetComponent<TransformComponent>(foreign).GridUid, Is.EqualTo(map.Grid.Owner));

            if (reclaimer)
            {
                var powered = new PowerChangedEvent(true, power.Load);
                e.EventBus.RaiseLocalEvent(machine, ref powered);
                var pickup = e.System<MaterialReclaimerMagnetPickupSystem>();
                e.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).NextScan = TimeSpan.Zero;
                pickup.Update(0);
                Assert.That(e.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);
                var local = e.SpawnEntity(item, new EntityCoordinates(ship, .5f, .5f));
                e.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).NextScan = TimeSpan.Zero;
                pickup.Update(0);
                Assert.That(e.GetComponent<TransformComponent>(local).ParentUid, Is.EqualTo(machine));
            }
            else
            {
                var pickup = e.System<MaterialStorageMagnetPickupSystem>();
                e.SpawnEntity(item, new EntityCoordinates(ship, .5f, .5f));
                var settings = e.GetComponent<MaterialStorageMagnetPickupComponent>(machine);
                settings.MagnetEnabled = true;
                settings.NextScan = TimeSpan.Zero;
                pickup.Update(0);
                Assert.That(e.System<MaterialStorageSystem>().GetMaterialAmount(machine, "RawIron", localOnly: true), Is.EqualTo(100));
            }

            Assert.That(e.GetComponent<TransformComponent>(foreign).GridUid, Is.EqualTo(map.Grid.Owner));
        });
        await pair.CleanReturnAsync();
    }
}
