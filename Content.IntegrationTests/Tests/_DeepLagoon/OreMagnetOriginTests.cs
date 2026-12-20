using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.GridClaimer;
using Content.Server.Destructible;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Materials.OreSilo;
using Content.Shared.Popups;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Shuttles.Components;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class OreMagnetOriginTests
{
    // The generated wreck has a radius of 12. Keep it clear of the test deck and within magnet range.
    private const int WreckOffset = 20;

    [Test]
    public async Task OreMagnetSummaryWaitsForThreeQuietSecondsAndCountsUnits()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        EntityUid magnet = default, silo = default;
        NetEntity target = default;
        await pair.Server.WaitAssertion(() =>
        {
            var observer = e.SpawnAttachedTo("MobObserver", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), observer);
            e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            magnet = e.SpawnAttachedTo("MachineOreMagnet", map.GridCoords);
            silo = e.SpawnAttachedTo("MachineMaterialSilo", new EntityCoordinates(map.Grid, 1.5f, .5f));
            target = e.GetNetEntity(silo);
            foreach (var machine in new[] { magnet, silo })
            {
                var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
                power.NeedsPower = false;
                power.Powered = true;
            }

            Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
            e.SpawnAttachedTo("SteelOre1", map.GridCoords);
            e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
            e.System<MagnetPickupSystem>().Update(0);
            Assert.That(e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities, Has.Count.EqualTo(1));
        });
        await pair.RunTicksSync(8);

        var network = (IEntityNetworkManager) pair.Client.EntMan;
        var messages = new List<string>();
        var summaries = 0;
        var second = (int) pair.Server.Timing.TickRate;
        void Record(object sender, object message)
        {
            if (message is PopupEntityEvent popup && popup.Uid == target)
            {
                messages.Add(popup.Message);
                if (popup.Type == PopupType.Summary)
                    summaries++;
            }
        }

        void Scan()
        {
            e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
            e.System<MagnetPickupSystem>().Update(0);
            Assert.That(e.GetComponent<OreMagnetSummaryComponent>(silo).ShowAt,
                Is.EqualTo(pair.Server.Timing.CurTime + TimeSpan.FromSeconds(3)));
        }

        await pair.Client.WaitPost(() => network.ReceivedSystemMessage += Record);
        try
        {
            await pair.Server.WaitAssertion(() =>
            {
                e.EventBus.RaiseLocalEvent(silo, new ToggleOreSiloClientMessage(e.GetNetEntity(magnet)));
                e.SpawnAttachedTo("SteelOre1", map.GridCoords);
                Scan();
                Assert.That(e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities, Is.Empty);
            });
            await pair.RunTicksSync(2 * second);
            Assert.That(messages, Is.Empty);

            await pair.Server.WaitAssertion(() =>
            {
                e.SpawnAttachedTo("ScrapOre4", map.GridCoords);
                e.SpawnAttachedTo("ScrapOre3", map.GridCoords);
                Scan();
                var storage = e.System<MaterialStorageSystem>();
                Assert.That(storage.GetMaterialAmount(silo, "RawIron", localOnly: true), Is.EqualTo(200));
                Assert.That(storage.GetMaterialAmount(silo, "RawScrap", localOnly: true), Is.EqualTo(700));
            });
            await pair.RunTicksSync(2 * second);
            Assert.That(messages, Is.Empty, "A new delivery must postpone the first summary.");

            await pair.Server.WaitAssertion(() =>
            {
                // A separate insertion still notifies immediately and cannot extend the magnet's deadline.
                var extra = e.SpawnAttachedTo("SteelOre1", map.GridCoords);
                Assert.That(e.System<MaterialStorageSystem>().TryInsertMaterialEntity(silo, extra, silo), Is.True);
            });
            await pair.RunTicksSync(second + 8);
            Assert.That(messages, Has.Count.EqualTo(2));
            Assert.That(summaries, Is.EqualTo(1));
            await pair.Server.WaitAssertion(() =>
            {
                var loc = pair.Server.ResolveDependency<ILocalizationManager>();
                string Label(string id) => loc.GetString(pair.Server.ProtoMan.Index<StackPrototype>(id).Name);
                TestContext.Out.WriteLine(messages[1]);
                Assert.That(messages[1], Is.EqualTo($"{Label("SteelOre")} × 2  ·  {Label("ScrapOre")} × 7"));
                Assert.That(e.HasComponent<OreMagnetSummaryComponent>(silo), Is.False);
                e.SpawnAttachedTo("SteelOre1", map.GridCoords);
                Scan();
            });
            await pair.RunTicksSync(3 * second + 8);
            Assert.That(messages, Has.Count.EqualTo(3));
            Assert.That(summaries, Is.EqualTo(2));
            await pair.Server.WaitAssertion(() =>
            {
                var loc = pair.Server.ResolveDependency<ILocalizationManager>();
                string Label(string id) => loc.GetString(pair.Server.ProtoMan.Index<StackPrototype>(id).Name);
                Assert.That(messages[2], Is.EqualTo($"{Label("SteelOre")} × 1"));

                // One scan, 14 distinct stacks, 105 units. The display order must not depend on pickup order.
                string[] ores = ["SteelOre", "CopperOre", "GoldOre", "SilverOre", "DiamondOre", "PlasmaOre",
                    "UraniumOre", "BananiumOre", "SpaceQuartz", "Coal", "Salt", "BluespaceOre", "LithiumOre", "ScrapOre"];
                for (var i = 0; i < ores.Length; i++)
                {
                    var ore = e.SpawnAttachedTo(ores[i] + "1", map.GridCoords);
                    e.System<Content.Server.Stack.StackSystem>().SetCount(ore, i + 1);
                }
                Scan();
            });
            await pair.RunTicksSync(3 * second + 8);
            Assert.That(messages, Has.Count.EqualTo(4));
            Assert.That(summaries, Is.EqualTo(3));
            TestContext.Out.WriteLine(messages[3]);
            await pair.Server.WaitAssertion(() =>
            {
                var loc = pair.Server.ResolveDependency<ILocalizationManager>();
                string Item(string id, int count) => $"{loc.GetString(pair.Server.ProtoMan.Index<StackPrototype>(id).Name)} × {count}";
                Assert.That(messages[3].Split('\n'), Is.EqualTo(new[]
                {
                    $"{Item("SteelOre", 1)}  ·  {Item("ScrapOre", 14)}",
                    $"{Item("CopperOre", 2)}  ·  {Item("LithiumOre", 13)}",
                    $"{Item("GoldOre", 3)}  ·  {Item("SilverOre", 4)}",
                    $"{Item("DiamondOre", 5)}  ·  {Item("SpaceQuartz", 9)}",
                    $"{Item("UraniumOre", 7)}  ·  {Item("PlasmaOre", 6)}",
                    $"{Item("BananiumOre", 8)}  ·  {Item("BluespaceOre", 12)}",
                    $"{Item("Coal", 10)}  ·  {Item("SaltOre", 11)}",
                }));
            });
        }
        finally
        {
            await pair.Client.WaitPost(() => network.ReceivedSystemMessage -= Record);
        }

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ExpeditionGroundAndRuinsExcludeVisitingShips()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var home = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var console = e.SpawnEntity("ComputerShuttle", home.GridCoords);
            e.System<SalvageSystem>().BeginSectorPlanet(home.Grid, console, new SalvageMissionParams
            {
                Index = 1, MissionType = SalvageMissionType.Destruction, Difficulty = DifficultyRating.Minimal, Seed = 123,
            });
        });

        EntityUid? planet = null;
        for (var i = 0; i < 100 && planet == null; i++)
        {
            await pair.RunTicksSync(5);
            await pair.Server.WaitAssertion(() =>
            {
                // The departure request immediately hides the generated destination.
                if (!e.HasComponent<FTLComponent>(home.Grid))
                    return;
                var query = e.AllEntityQueryEnumerator<SalvageExpeditionComponent>();
                while (query.MoveNext(out var uid, out var expedition))
                    if (expedition.Station == home.Grid.Owner && expedition.DungeonLocation != Vector2.Zero)
                        planet = uid;
            });
        }

        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(planet, Is.Not.Null);
            var map = planet.Value;
            var maps = e.System<SharedMapSystem>();
            maps.SetPaused(e.GetComponent<MapComponent>(map).MapId, false);
            var center = e.GetComponent<SalvageExpeditionComponent>(map).DungeonLocation;
            var ruin = maps.GetAllTiles(map, e.GetComponent<MapGridComponent>(map))
                .MinBy(t => Vector2.DistanceSquared(t.GridIndices, center));
            var pos = new Vector2(ruin.X + .5f, ruin.Y + .5f);
            Assert.Multiple(() =>
            {
                CheckPickup(e, map, pos, home.Tile.Tile, true);
                CheckPickup(e, map, pos + new Vector2(100, 0), home.Tile.Tile, false);
            });
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(SpaceRegionKind.Debris)]
    [TestCase(SpaceRegionKind.Asteroids)]
    [TestCase(SpaceRegionKind.Plasma)]
    public async Task OrbitalDebrisAcceptsLooseOre(SpaceRegionKind kind)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var home = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var map = maps.CreateMap();
            e.EnsureComponent<SpaceEnvironmentComponent>(map).Definition = new SectorDefinition
            {
                Regions = new() { new SpaceRegion { X = 15000, Radius = 1500, Kind = kind } },
            };
            var debris = e.System<OrbitalDebrisSystem>();
            EntityUid? grid = null;
            for (uint seed = 1; seed <= 12 && grid == null; seed++)
                grid = debris.SpawnPile(map, new Vector2(14500 + seed * 60, 0), new Vector2(15000, 1000), seed);
            Assert.That(grid, Is.Not.Null);
            var uid = grid.Value;
            Assert.That(e.HasComponent<SpaceBlueWreckComponent>(uid), Is.EqualTo(kind == SpaceRegionKind.Asteroids));
            Assert.That(e.HasComponent<SpaceScrapPileComponent>(uid), Is.EqualTo(kind == SpaceRegionKind.Debris));
            Assert.That(e.HasComponent<SpaceChromiteAsteroidComponent>(uid), Is.EqualTo(kind == SpaceRegionKind.Plasma));
            var edge = maps.GetAllTiles(uid, e.GetComponent<MapGridComponent>(uid)).MaxBy(t => t.X);
            CheckPickup(e, uid, new Vector2(edge.X + .5f, edge.Y + .5f), home.Tile.Tile, false);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("AirlockShuttle")]
    [TestCase("ComputerShuttle")]
    [TestCase("BannerCargo")]
    [TestCase("CargoPalletSell")]
    public async Task ConvertedWreckProtectsCargo(string fixture)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var wreck = e.SpawnAttachedTo("NFWreckDebrisSmall", new EntityCoordinates(map.MapUid, WreckOffset, 0));
            var maps = e.System<SharedMapSystem>();
            var edge = maps.GetAllTiles(wreck, e.GetComponent<MapGridComponent>(wreck)).MinBy(t => t.X);
            var pos = new EntityCoordinates(wreck, edge.X + .5f, edge.Y + .5f);
            var device = e.SpawnEntity(fixture, pos);
            if (fixture == "BannerCargo")
                e.System<GridClaimerSystem>().ClaimGrid(wreck, (device, e.GetComponent<GridClaimerComponent>(device)));
            if (fixture == "AirlockShuttle")
            {
                var transforms = e.System<SharedTransformSystem>();
                transforms.SetCoordinates(map.Grid, new EntityCoordinates(map.MapUid, WreckOffset + edge.X - 2, edge.Y));
                maps.SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
                var other = e.SpawnEntity("AirlockShuttle", new EntityCoordinates(map.Grid, 1.5f, .5f));
                transforms.SetLocalRotation(other, Angle.FromDegrees(90));
                transforms.SetLocalRotation(device, Angle.FromDegrees(270));
                var port = e.GetComponent<DockingComponent>(device);
                e.System<DockingSystem>().Dock((device, port), (other, e.GetComponent<DockingComponent>(other)));
                Assert.That(port.DockedWith, Is.EqualTo(other));
            }

            var cargo = e.SpawnEntity("SteelOre1", pos);
            var magnet = e.SpawnEntity("MachineOreMagnet", map.GridCoords);
            var power = e.GetComponent<ApcPowerReceiverComponent>(magnet);
            power.NeedsPower = false;
            power.Powered = true;
            Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
            Assert.That(e.GetComponent<TransformComponent>(cargo).GridUid, Is.EqualTo(wreck));
            var control = e.SpawnEntity("SteelOre1", map.GridCoords);
            Assert.That(e.GetComponent<TransformComponent>(control).GridUid, Is.EqualTo(map.Grid.Owner));
            Assert.That(e.System<EntityLookupSystem>().GetEntitiesInRange(magnet, e.GetComponent<MagnetPickupComponent>(magnet).Range,
                LookupFlags.Dynamic | LookupFlags.Sundries), Does.Contain(cargo));
            for (var scan = 1; scan <= 2; scan++)
            {
                e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
                e.System<MagnetPickupSystem>().Update(0);
                var stored = e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities
                    .Select(id => e.GetComponent<StackComponent>(id)).Where(stack => stack.StackTypeId.Id == "SteelOre")
                    .Sum(stack => stack.Count);
                TestContext.Out.WriteLine($"{fixture} scan={scan} stored={stored}");
                Assert.That(stored, Is.EqualTo(1));
                Assert.That(e.GetComponent<TransformComponent>(control).ParentUid, Is.EqualTo(magnet));
                Assert.That(e.GetComponent<TransformComponent>(cargo).ParentUid, Is.EqualTo(wreck));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OverlappingOreMagnetsRecheckPalletCargoOnNextScan()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var wreck = e.SpawnAttachedTo("NFWreckDebrisSmall", new EntityCoordinates(map.MapUid, WreckOffset, 0));
            var edge = maps.GetAllTiles(wreck, e.GetComponent<MapGridComponent>(wreck)).MinBy(t => t.X).GridIndices;
            maps.SetTile(wreck, e.GetComponent<MapGridComponent>(wreck), edge - new Vector2i(1, 0), map.Tile.Tile);
            var pos = new EntityCoordinates(wreck, edge.X + .5f, edge.Y + .5f);
            var pallet = e.SpawnAttachedTo("CargoPalletSell", pos);
            var cargo = e.SpawnAttachedTo("SteelOre1", pos);
            e.SpawnAttachedTo("SteelOre1", new EntityCoordinates(wreck, edge.X - .5f, edge.Y + .5f));

            maps.SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var magnets = new[]
            {
                e.SpawnAttachedTo("MachineOreMagnet", map.GridCoords),
                e.SpawnAttachedTo("MachineOreMagnet", new EntityCoordinates(map.Grid, 1.5f, .5f)),
            };
            foreach (var magnet in magnets)
            {
                var power = e.GetComponent<ApcPowerReceiverComponent>(magnet);
                power.NeedsPower = false;
                power.Powered = true;
                Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
            }

            int Scan()
            {
                foreach (var magnet in magnets)
                    e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
                e.System<MagnetPickupSystem>().Update(0);
                return magnets.SelectMany(m => e.GetComponent<StorageComponent>(m).Container.ContainedEntities)
                    .Select(id => e.GetComponent<StackComponent>(id)).Where(stack => stack.StackTypeId.Id == "SteelOre")
                    .Sum(stack => stack.Count);
            }

            Assert.That(Scan(), Is.EqualTo(1));
            // Both magnets are now scheduled. Force them due together to exercise the shared cache.
            Assert.That(Scan(), Is.EqualTo(1));
            Assert.That(e.GetComponent<TransformComponent>(cargo).ParentUid, Is.EqualTo(wreck));
            e.DeleteEntity(pallet);
            Assert.That(Scan(), Is.EqualTo(2));
            Assert.That(Scan(), Is.EqualTo(2));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BrokenVeinOnFragmentIsCollectedOnNormalTicks()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        EntityUid magnet = default, vein = default, rock = default, source = default;
        Vector2i bridge = default;
        NetEntity netMagnet = default;
        var mined = 0;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            pair.Server.CfgMan.SetCVar(Robust.Shared.CVars.NetPVS, true);
            var observer = e.SpawnEntity("MobObserver", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), observer);
            magnet = e.SpawnEntity("MachineOreMagnet", map.GridCoords);
            netMagnet = e.GetNetEntity(magnet);
            rock = e.SpawnEntity("NFAsteroidDebrisSmall", new EntityCoordinates(map.MapUid, 500, 0));
            var grid = e.GetComponent<MapGridComponent>(rock);
            var edge = maps.GetAllTiles(rock, grid).MaxBy(t => t.X).GridIndices;
            bridge = edge + new Vector2i(1, 0);
            var tip = edge + new Vector2i(3, 0);
            // Place the connected lobe in one operation. Placing a diagonal tile
            // first could create a second grid before the bridge is even cut.
            var tiles = new System.Collections.Generic.List<(Vector2i, Tile)> { (bridge, map.Tile.Tile) };
            for (var x = -1; x <= 1; x++)
            for (var y = -1; y <= 1; y++)
                tiles.Add((tip + new Vector2i(x, y), map.Tile.Tile));
            maps.SetTiles(rock, grid, tiles);
            vein = e.SpawnEntity("AsteroidRockTin", new EntityCoordinates(rock, tip.X + .5f, tip.Y + .5f));
        });
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
            Assert.That(pair.Client.EntMan.HasComponent<MagnetPickupComponent>(pair.Client.EntMan.GetEntity(netMagnet)), Is.True));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.GetComponent<TransformComponent>(vein).GridUid, Is.EqualTo(rock));
            e.System<SharedMapSystem>().SetTile(rock, e.GetComponent<MapGridComponent>(rock), bridge, Tile.Empty);
            var fragment = e.GetComponent<TransformComponent>(vein).GridUid;
            Assert.That(fragment, Is.Not.Null.And.Not.EqualTo(rock));
            source = fragment.Value;
            e.System<SharedTransformSystem>().SetWorldPosition(source, new Vector2(12, 0));
        });
        await pair.RunTicksSync(10);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.GetComponent<TransformComponent>(vein).GridUid, Is.EqualTo(source));
            e.System<DestructibleSystem>().DestroyEntity(vein);
            mined = e.EntityQuery<StackComponent, TransformComponent>()
                .Where(p => p.Item2.GridUid == source && p.Item1.StackTypeId.Id == "SteelOre")
                .Sum(p => p.Item1.Count);
            Assert.That(mined, Is.Positive);

        });
        await pair.RunTicksSync(10);
        await pair.Server.WaitAssertion(() =>
        {
            var onFragment = e.EntityQuery<StackComponent, TransformComponent>()
                .Where(p => p.Item2.GridUid == source && p.Item1.StackTypeId.Id == "SteelOre")
                .Sum(p => p.Item1.Count);
            TestContext.Out.WriteLine($"mined={mined} onFragment={onFragment} fragment={source} parent={rock} alive={e.EntityExists(source)}");
            Assert.That(onFragment, Is.EqualTo(mined));
            var power = e.GetComponent<ApcPowerReceiverComponent>(magnet);
            power.NeedsPower = false;
            power.Powered = true;
            Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
        });
        for (var scan = 1; scan <= 2; scan++)
        {
            await pair.RunTicksSync(pair.Server.Timing.TickRate + 1);
            await pair.Server.WaitAssertion(() =>
            {
                var stored = e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities
                    .Select(id => e.GetComponent<StackComponent>(id)).Where(stack => stack.StackTypeId.Id == "SteelOre")
                    .Sum(stack => stack.Count);
                TestContext.Out.WriteLine($"ticks scan={scan} mined={mined} stored={stored}");
                Assert.That(stored, Is.EqualTo(mined));
            });
        }
        await pair.Server.WaitAssertion(() =>
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), null));
        await pair.CleanReturnAsync();
    }

    [TestCase("NFAsteroidDebrisSmall")]
    [TestCase("NFWreckDebrisSmall")]
    public async Task SplitOffLatticeRetainsOrigin(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>();
            var rock = e.SpawnEntity(prototype, new EntityCoordinates(map.MapUid, 50, 0));
            var grid = e.GetComponent<MapGridComponent>(rock);
            var edge = maps.GetAllTiles(rock, grid).MaxBy(t => t.X).GridIndices;
            var bridge = edge + new Vector2i(1, 0);
            var tip = edge + new Vector2i(2, 0);
            maps.SetTile(rock, grid, bridge, map.Tile.Tile);
            maps.SetTile(rock, grid, tip, new Tile(pair.Server.ResolveDependency<ITileDefinitionManager>()["Lattice"].TileId));
            var anchor = e.SpawnEntity("SteelOre1", new EntityCoordinates(rock, tip.X + .5f, tip.Y + .5f));
            maps.SetTile(rock, grid, bridge, Tile.Empty);
            var xform = e.GetComponent<TransformComponent>(anchor);
            Assert.That(xform.GridUid, Is.Not.Null.And.Not.EqualTo(rock));
            var fragment = xform.GridUid.Value;
            var position = xform.LocalPosition;
            e.DeleteEntity(anchor);
            CheckPickup(e, fragment, position, map.Tile.Tile, false);
        });
        await pair.CleanReturnAsync();
    }

    private static void CheckPickup(IEntityManager e, EntityUid source, Vector2 position, Tile floor, bool useSilo)
    {
        var maps = e.System<SharedMapSystem>();
        var transforms = e.System<SharedTransformSystem>();
        var coords = new EntityCoordinates(source, position);
        var world = transforms.ToMapCoordinates(coords);
        EntityUid Deck(int offset)
        {
            var deck = maps.CreateGridEntity(world.MapId);
            transforms.SetWorldPosition(deck, world.Position + new Vector2(offset, 0));
            maps.SetTile(deck, Vector2i.Zero, floor);
            maps.SetTile(deck, new Vector2i(1, 0), floor);
            return deck.Owner;
        }

        var receiver = Deck(12);
        var other = Deck(17);
        var pallet = e.SpawnEntity("CargoPalletSell", new EntityCoordinates(other, .5f, .5f));
        var cargo = e.SpawnEntity("SteelOre1", e.GetComponent<TransformComponent>(pallet).Coordinates);
        var iron = e.SpawnEntity("SteelOre1", coords);
        var scrap = e.SpawnEntity("ScrapOre4", coords);
        Assert.That(e.GetComponent<TransformComponent>(iron).GridUid, Is.EqualTo(source));
        Assert.That(e.GetComponent<TransformComponent>(scrap).GridUid, Is.EqualTo(source));
        var magnet = e.SpawnEntity("MachineOreMagnet", new EntityCoordinates(receiver, .5f, .5f));
        var silo = e.SpawnEntity("MachineMaterialSilo", new EntityCoordinates(receiver, 1.5f, .5f));
        foreach (var machine in new[] { magnet, silo })
        {
            var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
            power.NeedsPower = false;
            power.Powered = true;
        }

        if (useSilo)
            e.EventBus.RaiseLocalEvent(silo, new ToggleOreSiloClientMessage(e.GetNetEntity(magnet)));
        Assert.That(e.System<SharedOreSiloSystem>().GetAvailableSilo(magnet) == silo, Is.EqualTo(useSilo));
        Assert.That(e.System<ItemToggleSystem>().TryActivate((magnet, null)), Is.True);
        int Stored(string type) => e.GetComponent<StorageComponent>(magnet).Container.ContainedEntities
            .Select(id => e.GetComponent<StackComponent>(id)).Where(stack => stack.StackTypeId.Id == type)
            .Sum(stack => stack.Count);
        int Stock(string type) => e.System<MaterialStorageSystem>().GetMaterialAmount(silo, type, localOnly: true);
        for (var scan = 1; scan <= 2; scan++)
        {
            e.GetComponent<MagnetPickupComponent>(magnet).NextScan = TimeSpan.Zero;
            e.System<MagnetPickupSystem>().Update(0);
            TestContext.Out.WriteLine($"scan={scan} silo={useSilo} iron/scrap: local={Stored("SteelOre")}/{Stored("ScrapOre")} silo={Stock("RawIron")}/{Stock("RawScrap")} cargo={e.GetComponent<StackComponent>(cargo).Count}");
            Assert.That(e.GetComponent<TransformComponent>(cargo).ParentUid, Is.EqualTo(other));
            Assert.That(e.GetComponent<StackComponent>(cargo).Count, Is.EqualTo(1));
            Assert.That(Stored("SteelOre"), Is.EqualTo(useSilo ? 0 : 1));
            Assert.That(Stored("ScrapOre"), Is.EqualTo(useSilo ? 0 : 4));
            Assert.That(Stock("RawIron"), Is.EqualTo(useSilo ? 100 : 0));
            Assert.That(Stock("RawScrap"), Is.EqualTo(useSilo ? 400 : 0));
        }
    }
}
