using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using ApartmentShopSystem = Content.Client._DeepLagoon.Apartments.ApartmentShopSystem;
using ApartmentEditorSystem = Content.Client._DeepLagoon.Apartments.ApartmentEditorSystem;
using Content.Server._DeepLagoon.Apartments;
using Content.Server.Atmos.EntitySystems;
using Content.Server.NPC.HTN;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._DeepLagoon.Bitrunning;
using Content.Shared._DeepLagoon.Mapping;
using Content.Shared.Atmos;
using Content.Shared.Buckle.Components;
using Content.Shared.NPC.Components;
using Content.Shared.Tag;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Spawners;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ApartmentCatalogueTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static IApartmentLayoutStore Store(ApartmentSystem system) =>
        (IApartmentLayoutStore) typeof(ApartmentSystem).GetProperty("Store", Private)!.GetValue(system)!;
    private static void Show(ApartmentSystem system, ICommonSession session) =>
        typeof(ApartmentSystem).GetMethod("PublishShop", Private)!.Invoke(system, new object[] { session, "" });
    private static void Select(ApartmentSystem system, ICommonSession session, string template)
    {
        var tokens = (Dictionary<NetUserId, Guid>) typeof(ApartmentSystem).GetField("_shopTokens", Private)!.GetValue(system)!;
        typeof(ApartmentSystem).GetMethod("ShopAction", Private)!.Invoke(system,
            new object[] { new ApartmentShopAction(tokens[session.UserId], "select", template), new EntitySessionEventArgs(session) });
    }
    private static ApartmentShopState ClientState(IEntityManager entities) =>
        (ApartmentShopState) typeof(ApartmentShopSystem).GetField("_state", Private)!.GetValue(entities.System<ApartmentShopSystem>())!;

    [Test]
    public async Task CatalogueMapsLoadWithTheirPricesAndUsableElevatorCabins()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        var expected = new Dictionary<string, int>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var entities = pair.Server.EntMan;
            var system = entities.System<ApartmentSystem>();
            var elevator = entities.System<ApartmentElevatorSystem>();
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            Assert.That(pair.Server.CfgMan.GetCVar(ApartmentCVars.DefaultTemplate), Is.EqualTo("DLApartmentSmall"));
            typeof(ApartmentSystem).GetMethod("EnsureMaps", Private)!.Invoke(system, null);
            foreach (var (id, price) in new[]
            {
                ("DLApartmentSmall", 0), ("DLApartmentNormal", 550),
                ("DLApartmentSilhouette", 1230), ("DLApartmentScrap", 450),
                ("DLApartmentSnowCabin", 1050), ("DLApartmentStrip", 2100),
                ("DLApartmentLizardRoom", 300), ("DLApartmentGadyushnik", 50),
                ("DLApartmentLibrary", 315), ("DLApartmentChemLab", 360),
                ("DLApartmentKennel", 10), ("DLApartmentBeachCabin", 420),
                ("DLApartmentHighRise", 530), ("DLApartmentBlankCanvas", 100),
                ("DLApartmentHotelSPA", 550), ("DLApartmentArtistCabin", 320),
                ("DLApartmentForestCabin", 275), ("DLApartmentOrbitalOasis", 1100),
            })
            {
                expected.Add(id, price);
                TestContext.Progress.WriteLine("Loading apartment template: " + id);
                var template = prototypes.Index<ApartmentTemplatePrototype>(id);
                Assert.That(template.Price, Is.EqualTo(price), id);
                Assert.That(template.FurnitureLimit, Is.EqualTo(id == "DLApartmentOrbitalOasis" ? 800 : 400), id);
                Assert.That(template.Available && !template.ExistingOnly && !template.GrantOnly, Is.True, id);
                var home = (ApartmentSystem.Instance) typeof(ApartmentSystem).GetMethod("CreateFresh", Private)!
                    .Invoke(system, new object[] { new NetUserId(Guid.NewGuid()), id, true })!;
                if (id == "DLApartmentOrbitalOasis")
                {
                    Assert.That(home.MapFurniture.Count, Is.GreaterThan(400));
                    Assert.That(home.MapFurniture.Values.Any(item => item.Prototype == "WallShuttle"), Is.True);
                }
                var panel = (EntityUid) typeof(ApartmentElevatorSystem).GetMethod("PanelOn", Private)!.Invoke(elevator, new object[] { home.Grid })!;
                var body = entities.SpawnEntity("MobHuman", new EntityCoordinates(home.Grid, new Vector2(template.Arrival.X + .5f, template.Arrival.Y + .5f)));
                Assert.That(typeof(ApartmentElevatorSystem).GetMethod("Inside", Private)!.Invoke(elevator, new object[] { body, panel }), Is.True, id);
                Assert.That(typeof(ApartmentElevatorSystem).GetMethod("CabinDoors", Private)!.Invoke(elevator, new object[] { panel }), Is.Not.Null, id);
                var cabin = entities.GetComponent<ApartmentElevatorComponent>(panel);
                var origin = entities.GetComponent<TransformComponent>(panel);
                var tags = entities.System<TagSystem>();
                var scene = (ApartmentRoomScene) typeof(ApartmentSystem).GetMethod("CaptureRoom", Private)!.Invoke(system, new object[] { home })!;
                var wallCount = 0;
                var children = entities.GetComponent<TransformComponent>(home.Grid).ChildEnumerator;
                while (children.MoveNext(out var wall))
                {
                    if (!tags.HasTag(wall, "Wall")) continue;
                    var transform = entities.GetComponent<TransformComponent>(wall);
                    var offset = (-origin.LocalRotation).RotateVec(transform.LocalPosition - origin.LocalPosition);
                    if (offset.X < cabin.CabinMin.X - 1.01f || offset.X > cabin.CabinMax.X + 1.01f ||
                        offset.Y < cabin.CabinMin.Y - 1.01f || offset.Y > cabin.CabinMax.Y + 1.01f) continue;
                    wallCount++;
                    Assert.That(home.Furniture.Values, Does.Not.Contain(wall), id + ": elevator walls must not be selectable.");
                    Assert.That(scene.Objects.Any(item => item.Id == "e:" + entities.GetNetEntity(wall)), Is.True,
                        id + ": elevator walls must remain visible in the fixed scene.");
                }
                Assert.That(wallCount, Is.GreaterThanOrEqualTo(2), id);
                entities.DeleteEntity(body);
                entities.DeleteEntity(home.Grid);
            }
            Show(system, pair.Server.PlayerMan.Sessions.Single());
        });
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
        {
            var entries = ClientState(pair.Client.EntMan).Templates.ToDictionary(entry => entry.Id);
            foreach (var (id, price) in expected)
            {
                Assert.That(entries[id].Price, Is.EqualTo(price), id);
                Assert.That(entries[id].Name, Is.Not.Empty.And.Not.StartWith("dl-apartment-"), id);
                Assert.That(entries[id].Description, Is.Not.Empty.And.Not.StartWith("dl-apartment-"), id);
            }
            typeof(ApartmentShopSystem).GetMethod("Close", Private)!.Invoke(pair.Client.EntMan.System<ApartmentShopSystem>(), null);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OrbitalOasisSavesInteriorWallMovesThroughLobbyEditor()
    {
        const string id = "DLApartmentOrbitalOasis";
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var session = pair.Server.PlayerMan.Sessions.Single();
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            Assert.That(system.GrantTemplate(session.UserId, id, out _), Is.Null);
            Store(system).Select(session.UserId.UserId, pair.Server.ResolveDependency<IPrototypeManager>().Index<ApartmentTemplatePrototype>(id));
            typeof(ApartmentSystem).GetMethod("OpenLobbyEditor", Private)!.Invoke(system, new object[] { session });
        });
        await pair.RunTicksSync(20);
        ApartmentPlacement moved = default!;
        await pair.Client.WaitAssertion(() =>
        {
            var editor = pair.Client.EntMan.System<ApartmentEditorSystem>();
            Assert.That(editor.Template!.FurnitureLimit, Is.EqualTo(800));
            Assert.That(editor.Draft.Count, Is.GreaterThan(400));
            var layout = editor.Draft.Select(p => p.Copy()).ToList();
            // Swap two interior walls so the same cells stay blocked and exit routes remain intact.
            var walls = layout.Where(p => editor.Catalog(p.Furniture)?.Entity == "WallShuttle").Take(2).ToArray();
            Assert.That(walls, Has.Length.EqualTo(2));
            (walls[0].X, walls[1].X) = (walls[1].X, walls[0].X);
            (walls[0].Y, walls[1].Y) = (walls[1].Y, walls[0].Y);
            moved = walls[0];
            var upload = Guid.NewGuid();
            var chunks = layout.Chunk(20).ToArray();
            for (var index = 0; index < chunks.Length; index++)
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    upload, operation = "apply", index, count = chunks.Length,
                    layout = chunks[index].Select(p => new { id = p.Id, furniture = p.Furniture, x = p.X, y = p.Y, rotation = p.Rotation })
                });
                typeof(ApartmentEditorSystem).GetMethod("OnAction", Private)!.Invoke(editor, new object[] { "layoutChunk", payload });
            }
        });
        await pair.RunTicksSync(40);
        await pair.Server.WaitAssertion(() =>
        {
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            var owner = pair.Server.PlayerMan.Sessions.Single().UserId;
            var saved = Store(system).Load(owner.UserId)!;
            Assert.That(saved.Changed.Any(p => p.SameAs(moved)), Is.True);
            var wall = system.Instances[owner].Furniture[moved.Id];
            Assert.That(pair.Server.EntMan.GetComponent<TransformComponent>(wall).LocalPosition,
                Is.EqualTo(new Vector2(moved.X + .5f, moved.Y + .5f)));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LegacyElevatorWallOverridesMovedAndStoredWallsBecomeFixedSceneObjects()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var apartments = entities.System<ApartmentSystem>();
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            typeof(ApartmentSystem).GetMethod("EnsureMaps", Private)!.Invoke(apartments, null);
            var home = (ApartmentSystem.Instance) typeof(ApartmentSystem).GetMethod("CreateFresh", Private)!
                .Invoke(apartments, new object[] { new NetUserId(Guid.NewGuid()), "DLApartmentSmall", true })!;
            var walls = new Dictionary<Vector2i, EntityUid>();
            var children = entities.GetComponent<TransformComponent>(home.Grid).ChildEnumerator;
            var tags = entities.System<TagSystem>();
            while (children.MoveNext(out var entity))
            {
                if (!tags.HasTag(entity, "Wall")) continue;
                var position = entities.GetComponent<TransformComponent>(entity).LocalPosition;
                walls[new Vector2i((int) MathF.Floor(position.X), (int) MathF.Floor(position.Y))] = entity;
            }

            var baselineCell = new Vector2i(1, 5);
            var storedWall = walls[baselineCell];
            var id = "map_" + entities.GetComponent<Robust.Shared.EntitySerialization.Components.YamlUidComponent>(storedWall).Uid;
            var baseline = new ApartmentPlacement { Id = id, Furniture = id, X = baselineCell.X, Y = baselineCell.Y };
            home.MapFurniture.Add(id, new ApartmentMapFurniture { Baseline = baseline, Prototype = "WallPlastitaniumIndestructible" });
            home.Furniture.Add(id, storedWall);
            var identity = entities.AddComponent<ApartmentFurnitureIdentityComponent>(storedWall);
            identity.Id = identity.Furniture = id;
            typeof(ApartmentSystem).GetMethod("StoreFurniture", Private)!.Invoke(apartments, new object[] { home, storedWall });
            home.Delta.Removed.Add(id);
            var otherWall = walls[new Vector2i(3, 5)];
            var changedId = "map_" + entities.GetComponent<Robust.Shared.EntitySerialization.Components.YamlUidComponent>(otherWall).Uid;
            var movedBaseline = new ApartmentPlacement { Id = changedId, Furniture = changedId, X = 3, Y = 5 };
            home.MapFurniture.Add(changedId, new ApartmentMapFurniture { Baseline = movedBaseline, Prototype = "WallPlastitaniumIndestructible" });
            home.Furniture.Add(changedId, otherWall);
            var movedIdentity = entities.AddComponent<ApartmentFurnitureIdentityComponent>(otherWall);
            movedIdentity.Id = movedIdentity.Furniture = changedId;
            var transforms = entities.System<SharedTransformSystem>();
            transforms.Unanchor(otherWall);
            transforms.SetCoordinates(otherWall, new EntityCoordinates(home.Grid, new Vector2(6.5f, 3.5f)));
            transforms.AnchorEntity(otherWall);
            home.Delta.Changed.Add(new ApartmentPlacement { Id = changedId, Furniture = changedId, X = 6, Y = 3 });

            typeof(ApartmentSystem).GetMethod("RegisterMapFurniture", Private)!.Invoke(apartments, new object[] { home });
            Assert.That(home.Furniture.Values, Does.Not.Contain(storedWall));
            Assert.That(home.MapFurniture.ContainsKey(id), Is.False);
            Assert.That(entities.HasComponent<ApartmentFurnitureIdentityComponent>(storedWall), Is.False);
            var transform = entities.GetComponent<TransformComponent>(storedWall);
            Assert.That(transform.ParentUid, Is.EqualTo(home.Grid));
            Assert.That(transform.LocalPosition, Is.EqualTo(new Vector2(1.5f, 5.5f)));
            Assert.That(transform.Anchored, Is.True);
            var movedTransform = entities.GetComponent<TransformComponent>(otherWall);
            Assert.That(movedTransform.LocalPosition, Is.EqualTo(new Vector2(3.5f, 5.5f)));
            Assert.That(movedTransform.Anchored, Is.True);
            Assert.That(home.Furniture.Values, Does.Not.Contain(otherWall));
            Assert.That(home.MapFurniture.ContainsKey(changedId), Is.False);
            Assert.That(entities.HasComponent<ApartmentFurnitureIdentityComponent>(otherWall), Is.False);
            var scene = (ApartmentRoomScene) typeof(ApartmentSystem).GetMethod("CaptureRoom", Private)!.Invoke(apartments, new object[] { home })!;
            Assert.That(scene.Objects.Any(item => item.Id == "e:" + entities.GetNetEntity(storedWall)), Is.True);
            Assert.That(scene.Objects.Any(item => item.Id == "e:" + entities.GetNetEntity(otherWall)), Is.True);
            Assert.That(home.Delta.Changed.Any(item => item.Id == changedId), Is.False);
            // The same stale override can arrive without snapshot furniture metadata.
            home.Delta.Changed.Add(new ApartmentPlacement { Id = changedId, Furniture = changedId, X = 6, Y = 3 });
            typeof(ApartmentSystem).GetMethod("RegisterMapFurniture", Private)!.Invoke(apartments, new object[] { home });
            Assert.That(home.Furniture.Values, Does.Not.Contain(otherWall), "Reopening the editor must not register the moved wall again.");
            Assert.That(home.Delta.Removed, Does.Not.Contain(id));
            Assert.That(home.Delta.Changed.Any(item => item.Id == changedId), Is.False);
            Assert.DoesNotThrow(() => ApartmentLayout.Resolve(home.Template, home.Delta, home.MapFurniture.Values.Select(item => item.Baseline)));
            entities.DeleteEntity(home.Grid);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BitrunRewardApartmentLoadsAndRequiresAGrant()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var entities = pair.Server.EntMan;
            var system = entities.System<ApartmentSystem>();
            var elevator = entities.System<ApartmentElevatorSystem>();
            var owner = new NetUserId(Guid.NewGuid());
            const string id = "DLApartmentBitrun";
            var template = pair.Server.ResolveDependency<IPrototypeManager>().Index<ApartmentTemplatePrototype>(id);
            var canSelect = typeof(ApartmentSystem).GetMethod("CanSelectTemplate", Private)!;
            Assert.That(canSelect.Invoke(system, new object[] { owner, template }), Is.False);
            Assert.That(system.GrantTemplate(owner, id, out var owned), Is.Null);
            Assert.That(owned, Is.False);
            Assert.That(canSelect.Invoke(system, new object[] { owner, template }), Is.True);
            Assert.That(system.GrantTemplate(owner, id, out owned), Is.Null);
            Assert.That(owned, Is.True);

            var home = (ApartmentSystem.Instance) typeof(ApartmentSystem).GetMethod("CreateFresh", Private)!
                .Invoke(system, new object[] { owner, id, false })!;
            AssertBitrunEnvironment(entities, home.Grid, 21);
            var panel = (EntityUid) typeof(ApartmentElevatorSystem).GetMethod("PanelOn", Private)!.Invoke(elevator, new object[] { home.Grid })!;
            var arrival = new EntityCoordinates(home.Grid, new Vector2(template.Arrival.X + .5f, template.Arrival.Y + .5f));
            var body = entities.SpawnEntity("MobHuman", arrival);
            Assert.That(typeof(ApartmentElevatorSystem).GetMethod("Inside", Private)!.Invoke(elevator, new object[] { body, panel }), Is.True);
            Assert.That(typeof(ApartmentElevatorSystem).GetMethod("CabinDoors", Private)!.Invoke(elevator, new object[] { panel }), Is.Not.Null);

            var windows = 0;
            var beds = 0;
            var hierophants = 0;
            var innerWalls = 0;
            var outerWalls = 0;
            var children = entities.GetComponent<TransformComponent>(home.Grid).ChildEnumerator;
            while (children.MoveNext(out var uid))
            {
                switch (entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID)
                {
                    case "ReinforcedWindow":
                    case "ReinforcedWindowDiagonal":
                        Assert.That(entities.GetComponent<TransformComponent>(uid).Anchored, Is.True);
                        windows++;
                        break;
                    case "DLApartmentBitrunInteriorWall":
                        Assert.That(entities.GetComponent<OccluderComponent>(uid).Enabled, Is.False);
                        innerWalls++;
                        break;
                    case "BitrunVirtualWall":
                        Assert.That(entities.GetComponent<OccluderComponent>(uid).Enabled, Is.True);
                        outerWalls++;
                        break;
                    case "DLApartmentBitrunBed":
                        Assert.That(entities.HasComponent<StrapComponent>(uid), Is.True);
                        Assert.That(entities.HasComponent<BitrunPodComponent>(uid), Is.False);
                        beds++;
                        break;
                    case "DLApartmentBitrunHierophant":
                        Assert.That(entities.HasComponent<GunComponent>(uid), Is.False);
                        Assert.That(entities.HasComponent<MeleeWeaponComponent>(uid), Is.False);
                        Assert.That(entities.HasComponent<HTNComponent>(uid), Is.False);
                        Assert.That(entities.GetComponent<NpcFactionMemberComponent>(uid).Factions.Select(f => f.Id), Is.EqualTo(new[] { "Passive" }));
                        hierophants++;
                        break;
                }
            }
            Assert.That(windows, Is.EqualTo(28));
            Assert.That(beds, Is.EqualTo(2));
            Assert.That(hierophants, Is.EqualTo(2));
            Assert.That(innerWalls, Is.EqualTo(62));
            Assert.That(outerWalls, Is.EqualTo(59));
            entities.DeleteEntity(body);
            entities.DeleteEntity(home.Grid);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BitrunBarriersAndAirSurviveManualLoadAndLegacySnapshotRestore()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        EntityUid manual = default, restored = default;
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var maps = entities.System<SharedMapSystem>();
            maps.CreateMap(out var mapId, runMapInit: true);
            var loader = entities.System<MapLoaderSystem>();
            Assert.That(loader.TryLoadGrid(mapId, new ResPath("/Maps/_DeepLagoon/Apartments/bitrun.yml"), out var loaded), Is.True);
            manual = loaded!.Value.Owner;
            Assert.That(entities.HasComponent<ApartmentGridComponent>(manual), Is.False);
            AssertBitrunEnvironment(entities, manual, 21);

            var apartments = entities.System<ApartmentSystem>();
            var owner = new NetUserId(Guid.NewGuid());
            Assert.That(apartments.GrantTemplate(owner, "DLApartmentBitrun", out _), Is.Null);
            var store = Store(apartments);
            var template = server.ResolveDependency<IPrototypeManager>().Index<ApartmentTemplatePrototype>("DLApartmentBitrun");
            store.Select(owner.UserId, template);
            var legacy = (ApartmentSystem.Instance) typeof(ApartmentSystem).GetMethod("CreateFresh", Private)!
                .Invoke(apartments, [owner, template.ID, false])!;
            legacy.Delta.OxygenPercent = 35;
            entities.GetComponent<GridEnvironmentComponent>(legacy.Grid).SafeAtmosphere = false;
            var barriers = BitrunBarriers(entities, legacy.Grid);
            var coords = entities.GetComponent<TransformComponent>(barriers[0]).Coordinates;
            entities.DeleteEntity(barriers[0]);
            entities.SpawnEntity("WallForce", coords);
            entities.DeleteEntity(barriers[1]);
            Assert.That(apartments.SaveApartment(legacy), Is.True);
            entities.DeleteEntity(legacy.Grid);

            var home = apartments.PrepareElevatorApartment(owner);
            restored = home.Grid;
            AssertBitrunEnvironment(entities, restored, 35);
            Assert.That(home.MapFurniture.Values.Any(furniture => furniture.Prototype == "DLApartmentBitrunBarrier"), Is.False);

            var selected = store.Load(owner.UserId)!;
            var revision = selected.Revision++;
            selected.OxygenPercent = 40;
            Assert.That(store.Save(owner.UserId, selected, revision), Is.True);
            typeof(ApartmentSystem).GetMethod("Cleanup", Private)!.Invoke(apartments, null);
            restored = apartments.PrepareElevatorApartment(owner).Grid;
            AssertBitrunEnvironment(entities, restored, 40);
        });

        await server.WaitRunTicks(13 * server.Timing.TickRate);
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            AssertBitrunEnvironment(entities, manual, 21);
            AssertBitrunEnvironment(entities, restored, 40);
        });
        await pair.CleanReturnAsync();
    }

    private static EntityUid[] BitrunBarriers(IEntityManager entities, EntityUid grid)
    {
        var barriers = new List<EntityUid>();
        var children = entities.GetComponent<TransformComponent>(grid).ChildEnumerator;
        while (children.MoveNext(out var uid))
        {
            var prototype = entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID;
            Assert.That(prototype, Is.Not.EqualTo("WallForce"));
            if (prototype == "DLApartmentBitrunBarrier")
                barriers.Add(uid);
        }
        return barriers.ToArray();
    }

    private static void AssertBitrunEnvironment(IEntityManager entities, EntityUid grid, int oxygenPercent)
    {
        var barriers = BitrunBarriers(entities, grid);
        Assert.That(barriers, Has.Length.EqualTo(8));
        foreach (var barrier in barriers)
        {
            Assert.That(entities.HasComponent<TimedDespawnComponent>(barrier), Is.False);
            Assert.That(entities.GetComponent<TransformComponent>(barrier).Anchored, Is.True);
        }

        var atmosphere = entities.System<AtmosphereSystem>();
        var map = entities.GetComponent<TransformComponent>(grid).MapUid;
        foreach (var position in new[] { new Vector2i(8, 12), new Vector2i(9, 5), new Vector2i(8, 2) })
        {
            var air = atmosphere.GetTileMixture(grid, map, position)!;
            Assert.That(air.Pressure, Is.EqualTo(Atmospherics.OneAtmosphere).Within(.01f));
            Assert.That(air.GetMoles(Gas.Oxygen) / air.TotalMoles * 100f, Is.EqualTo(oxygenPercent).Within(.01f));
        }
        var outside = new Vector2i(-1, 5);
        Assert.That(atmosphere.GetTileMixture(grid, map, outside)!.Pressure,
            Is.EqualTo(atmosphere.GetTileMixture(null, map, outside)!.Pressure).Within(.01f));
    }

    [Test]
    public async Task RetiredBasicIsHiddenAndCannotBeSelectedOrGrantedToNewOwners()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var session = pair.Server.PlayerMan.Sessions.Single();
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            Assert.That(system.GrantTemplate(session.UserId, "DLApartmentBasic", out var owned), Is.EqualTo("apartment_unavailable"));
            Assert.That(owned, Is.False);
            Show(system, session);
            Select(system, session, "DLApartmentBasic");
            Assert.That(Store(system).Owned(session.UserId.UserId, "DLApartmentBasic"), Is.False);
            Assert.That(Store(system).HasLayout(session.UserId.UserId, "DLApartmentBasic"), Is.False);
            Assert.That(system.PrepareElevatorApartment(session.UserId).Template.ID, Is.EqualTo("DLApartmentSmall"));
        });
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
        {
            var state = ClientState(pair.Client.EntMan);
            Assert.That(state.Templates.Any(p => p.Id == "DLApartmentBasic"), Is.False);
            Assert.That(state.Templates.Single(p => p.Id == "DLApartmentSmall").Owned, Is.True);
            typeof(ApartmentShopSystem).GetMethod("Close", Private)!.Invoke(pair.Client.EntMan.System<ApartmentShopSystem>(), null);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ExistingBasicLayoutRemainsSelectedAndCanBeRestoredAfterSwitching()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var session = pair.Server.PlayerMan.Sessions.Single();
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            var basic = pair.Server.ResolveDependency<IPrototypeManager>().Index<ApartmentTemplatePrototype>("DLApartmentBasic");
            var saved = Store(system).Select(session.UserId.UserId, basic);
            saved.OxygenPercent = 35;
            saved.Revision++;
            Assert.That(Store(system).Save(session.UserId.UserId, saved, saved.Revision - 1), Is.True);
            Assert.That(Store(system).Owned(session.UserId.UserId, basic.ID), Is.False, "Old free apartments can have saves without purchase receipts");
            Assert.That(system.PrepareElevatorApartment(session.UserId).Template.ID, Is.EqualTo(basic.ID));
            Show(system, session);
        });
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
        {
            var state = ClientState(pair.Client.EntMan);
            var basic = state.Templates.Single(p => p.Id == "DLApartmentBasic");
            Assert.That(basic.Owned && basic.Selected, Is.True);
        });
        await pair.Server.WaitAssertion(() => Select(pair.Server.EntMan.System<ApartmentSystem>(), pair.Server.PlayerMan.Sessions.Single(), "DLApartmentSmall"));
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            Assert.That(Store(system).Load(session.UserId.UserId)!.Template, Is.EqualTo("DLApartmentSmall"));
            Assert.That(Store(system).HasLayout(session.UserId.UserId, "DLApartmentBasic"), Is.True);
            Show(system, session);
            Select(system, session, "DLApartmentBasic");
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            var owner = pair.Server.PlayerMan.Sessions.Single().UserId;
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            Assert.That(Store(system).Load(owner.UserId)!.Template, Is.EqualTo("DLApartmentBasic"));
            Assert.That(Store(system).Load(owner.UserId)!.OxygenPercent, Is.EqualTo(35));
            Assert.That(system.PrepareElevatorApartment(owner).Template.ID, Is.EqualTo("DLApartmentBasic"));
        });
        await pair.Client.WaitAssertion(() => typeof(ApartmentShopSystem).GetMethod("Close", Private)!.Invoke(pair.Client.EntMan.System<ApartmentShopSystem>(), null));
        await pair.CleanReturnAsync();
    }
}
