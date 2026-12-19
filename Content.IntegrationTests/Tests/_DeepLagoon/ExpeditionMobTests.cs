using System;
using System.Linq;
using Content.Server.Nutrition.EntitySystems;
using Content.Shared.Mobs.Components;
using System.Numerics;
using Content.Server._DeepLagoon.Salvage;
using Content.Server.Administration.Managers;
using Content.Server.Body.Systems;
using Content.Server.Cargo.Systems;
using Content.Server.Cloning;
using Content.Server.Construction;
using Content.Server.Lathe;
using Content.Server.Lathe.Components;
using Content.Server.Ghost;
using Content.Server.Ghost.Roles;
using Content.Server.Ghost.Roles.Components;
using Content.Server.Mind;
using Robust.Shared.Spawners;
using Content.Server.Polymorph.Systems;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Server.Spawners.Components;
using Content.Server.Station.Components;
using Content.Server.Station.Systems;
using Content.Server.Storage.Components;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.Cloning;
using Content.Shared.Lathe;
using Content.Shared.Materials;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Polymorph;
using Content.Shared.Preferences;
using Content.Shared.Research.Prototypes;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Silicons.Borgs.Components;
using Content.Shared.Station.Components;
using Robust.Server.Console;
using Robust.Shared.Containers;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Placement;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ExpeditionMobTests
{
    [Test]
    public async Task ContractorJoiningOnExpeditionKeepsAnatomyAcrossBothFtlTrips()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var space = await pair.CreateTestMap();
        var first = await pair.CreateTestMap();
        var second = await pair.CreateTestMap();
        var ftl = await pair.CreateTestMap();
        EntityUid crew = default, late = default, mouse = default;
        EntityUid[] originalCrew = [], originalLate = [];

        EntityUid[] Anatomy(EntityUid uid)
        {
            var body = pair.Server.EntMan.System<BodySystem>();
            return body.GetBodyChildren(uid).Select(p => p.Id)
                .Concat(body.GetBodyOrgans(uid).Select(o => o.Id)).ToArray();
        }

        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var station = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.AddComponent<StationDataComponent>(station);
            e.AddComponent<StationSpawningComponent>(station);
            e.System<StationSystem>().AddGridToStation(station, space.Grid);
            e.SpawnEntity("SpawnPointLatejoin", space.GridCoords);
            var spawning = e.System<StationSpawningSystem>();
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
            crew = spawning.SpawnPlayerMob(space.GridCoords, "Contractor", profile, station);
            originalCrew = Anatomy(crew);

            MarkExpedition(e, first.MapUid);
            MarkExpedition(e, second.MapUid);
            // Spawn points are only discoverable on an active map.
            var maps = e.System<SharedMapSystem>();
            var mapId = e.GetComponent<TransformComponent>(first.MapUid).MapID;
            maps.SetPaused(mapId, false);
            e.System<SharedTransformSystem>().SetCoordinates(space.Grid,
                new EntityCoordinates(first.MapUid, new Vector2(10, 10)));
            var player = pair.Player!;
            late = spawning.SpawnPlayerCharacterOnStation(station, "Contractor", profile,
                spawnPointType: SpawnPointType.LateJoin, session: player)!.Value;
            Assert.That(e.GetComponent<TransformComponent>(late).MapUid, Is.EqualTo(first.MapUid));
            Assert.That(e.GetComponent<TransformComponent>(late).GridUid, Is.EqualTo((EntityUid) space.Grid));
            Assert.That(e.HasComponent<ExpeditionMobComponent>(late), Is.False);
            Assert.That(e.HasComponent<ExpeditionSalvageComponent>(late), Is.False);
            var minds = e.System<MindSystem>();
            minds.TransferTo(minds.GetOrCreateMind(player.UserId).Owner, late);
            originalLate = Anatomy(late);
            Assert.That(originalCrew, Has.Length.EqualTo(17));
            Assert.That(originalLate, Has.Length.EqualTo(17));
            mouse = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", space.GridCoords);
            Assert.That(e.HasComponent<ExpeditionMobComponent>(mouse), Is.True);
            maps.SetPaused(mapId, true);
        });

        foreach (var destination in new[] { ftl.MapUid, space.MapUid, ftl.MapUid, second.MapUid })
        {
            await pair.Server.WaitAssertion(() =>
                pair.Server.EntMan.System<SharedTransformSystem>().SetCoordinates(space.Grid,
                    new EntityCoordinates(destination, new Vector2(10, 10))));
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() =>
            {
                var e = pair.Server.EntMan;
                Assert.That(e.EntityExists(mouse), Is.False);
                Assert.That(pair.Player!.AttachedEntity, Is.EqualTo(late));
                foreach (var (uid, original) in new[] { (crew, originalCrew), (late, originalLate) })
                {
                    Assert.That(e.EntityExists(uid), Is.True);
                    Assert.That(e.GetComponent<TransformComponent>(uid).MapUid, Is.EqualTo(destination));
                    Assert.That(e.System<MobStateSystem>().IsAlive(uid), Is.True);
                    Assert.That(Anatomy(uid), Is.EquivalentTo(original));
                }
            });
        }
        await pair.CleanReturnAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task BuiltBorgKeepsChassisAndContentsAcrossFlights(bool buildOnExpedition)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var space = await pair.CreateTestMap();
        var first = await pair.CreateTestMap();
        var second = await pair.CreateTestMap();
        var ftl = await pair.CreateTestMap();
        EntityUid borg = default, frame = default, brain = default, cell = default;
        EntityUid[] modules = [];
        var joiner = await pair.Server.AddDummySession();
        await PoolManager.WaitUntil(pair.Server, () => joiner.Status == SessionStatus.InGame, 600);
        EntityUid late = default, placed = default, loose = default, nested = default, box = default;
        EntityUid[] passengers = [], anatomy = [], animals = [];

        EntityUid[] Animals()
        {
            var e = pair.Server.EntMan;
            return e.EntityQuery<MobStateComponent>(true).Select(mob => mob.Owner)
                .Where(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID
                    is "MobCow" or "MobBee" or "MobMonkey" or "MobKobold").ToArray();
        }

        EntityUid[] PassengerAnatomy()
        {
            var body = pair.Server.EntMan.System<BodySystem>();
            return passengers.SelectMany(uid => body.GetBodyChildren(uid).Select(p => p.Id)
                .Concat(body.GetBodyOrgans(uid).Select(o => o.Id))).ToArray();
        }

        EntityUid OnlyBorg()
        {
            var query = pair.Server.EntMan.AllEntityQueryEnumerator<BorgChassisComponent, TransformComponent>();
            EntityUid result = default;
            while (query.MoveNext(out var uid, out _, out var transform))
            {
                if (transform.GridUid != space.Grid.Owner)
                    continue;
                Assert.That(result.Valid, Is.False);
                result = uid;
            }
            Assert.That(result.Valid, Is.True);
            return result;
        }

        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            EntityCoordinates At(int x) => new(space.Grid, new Vector2(x + .5f, .5f));
            var maps = e.System<SharedMapSystem>();
            for (var x = 1; x <= 20; x++)
                maps.SetTile(space.Grid, new Vector2i(x, 0), space.Tile.Tile);
            var spawning = e.System<StationSpawningSystem>();
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
            var builder = spawning.SpawnPlayerMob(At(1), "Contractor", profile, null);
            var visitor = e.SpawnEntity("MobMouse", At(2));
            void Hydrate(string cube, int x) => e.System<ReactiveSystem>()
                .DoEntityReaction(e.SpawnEntity(cube, At(x)), new Solution("Water", 1), ReactionMethod.Touch);

            if (buildOnExpedition)
            {
                Hydrate("CowCube", 14);
                Hydrate("CowCube", 15);
                animals = Animals();
                Assert.That(animals, Has.Length.EqualTo(2));
            }
            MarkExpedition(e, first.MapUid);
            MarkExpedition(e, second.MapUid);
            void Land() => e.System<SharedTransformSystem>().SetCoordinates(space.Grid,
                new EntityCoordinates(first.MapUid, new Vector2(10, 10)));
            if (buildOnExpedition)
            {
                e.DeleteEntity(first.Grid);
                var terrain = e.EnsureComponent<Robust.Shared.Map.Components.MapGridComponent>(first.MapUid);
                maps.SetTile(first.MapUid, terrain, Vector2i.Zero, space.Tile.Tile);
                var tile = new EntityCoordinates(first.MapUid, new Vector2(.5f));
                var loot = e.System<ExpeditionLootSystem>();
                var hen = loot.SpawnBiomeEntity("MobChicken", tile);
                var egg = loot.SpawnChild(hen, "FoodEggChickenFertilized", tile);
                var names = e.System<MetaDataSystem>();
                names.SetEntityName(hen, "DL-revisit-hen");
                names.SetEntityName(egg, "DL-revisit-egg");
                // Legacy saves contain the mob's explicit expedition, but no FaunaSource field.
                e.GetComponent<ExpeditionLootOriginComponent>(hen).FaunaSource = false;
                Land();
            }

            frame = e.SpawnEntity("CyborgEndoskeleton", space.GridCoords);
            var construction = e.System<ConstructionSystem>();
            Assert.That(construction.ChangeNode(frame, builder, "finish"), Is.True);
            Assert.That(construction.ChangeNode(frame, builder, "cyborg"), Is.True);
            borg = OnlyBorg();
            Assert.That(e.HasComponent<ExpeditionMobComponent>(borg), Is.False);
            Assert.That(e.HasComponent<ExpeditionSalvageComponent>(borg), Is.False);

            var containers = e.System<SharedContainerSystem>();
            cell = e.SpawnEntity("PowerCellHigh", space.GridCoords);
            var printer = e.SpawnEntity("ExosuitFabricator", At(3));
            var lathe = e.GetComponent<LatheComponent>(printer);
            ProtoId<LatheRecipePrototype> recipe = "PositronicBrain";
            lathe.CurrentRecipe = pair.Server.ResolveDependency<IPrototypeManager>().Index(recipe);
            e.System<LatheSystem>().FinishProducing(printer, lathe, e.EnsureComponent<LatheProducingComponent>(printer));
            var query = e.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var meta, out var transform))
            {
                if (meta.EntityPrototype?.ID != "PositronicBrain" || transform.MapUid != e.GetComponent<TransformComponent>(borg).MapUid)
                    continue;
                Assert.That(brain.Valid, Is.False);
                brain = uid;
            }
            Assert.That(brain.Valid, Is.True);
            Assert.That(e.HasComponent<ExpeditionMobComponent>(brain), Is.False);
            var minds = e.System<MindSystem>();
            minds.TransferTo(minds.GetOrCreateMind(pair.Player!.UserId).Owner, brain);
            Assert.That(containers.Insert(cell, containers.GetContainer(borg, "cell_slot")), Is.True);
            Assert.That(containers.Insert(brain, containers.GetContainer(borg, "borg_brain")), Is.True);
            e.EventBus.RaiseLocalEvent(borg, new BorgSelectTypeMessage("generic", "generic_default")
                { Actor = borg, UiKey = BorgSwitchableTypeUiKey.SelectBorgType });
            modules = containers.GetContainer(borg, "borg_module").ContainedEntities.ToArray();
            Assert.That(modules, Is.Not.Empty);
            if (!buildOnExpedition)
                Land();

            // Same grid and flight for both player sessions, crafted and native passengers.
            late = spawning.SpawnPlayerMob(At(4), "Contractor", profile, null, session: joiner);
            minds.TransferTo(minds.GetOrCreateMind(joiner.UserId).Owner, late);
            var pod = e.SpawnEntity("CloningPod", At(5));
            var component = e.GetComponent<CloningPodComponent>(pod);
            Assert.That(e.System<SharedMaterialStorageSystem>().TrySetMaterialAmount(pod, component.RequiredMaterial, 1000), Is.True);
            Assert.That(e.System<CloningSystem>().TryCloning(pod, late, minds.GetOrCreateMind(joiner.UserId), component), Is.True);
            var clone = component.BodyContainer.ContainedEntity!.Value;
            var bot = e.SpawnEntity("MobCleanBot", At(6));
            var anchor = e.SpawnEntity(null, At(7));
            pair.Server.ResolveDependency<IServerConsoleHost>().ExecuteCommand($"spawn MobMouse {e.GetNetEntity(anchor)}");
            var mice = e.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
            while (mice.MoveNext(out var mouse, out var meta, out var transform))
            {
                if (meta.EntityPrototype?.ID == "MobMouse" && transform.GridUid == space.Grid.Owner && mouse != visitor)
                    placed = mouse;
            }
            Assert.That(placed.Valid, Is.True);
            loose = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", At(8));
            nested = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", At(9));
            var crate = e.SpawnEntity("CrateGenericSteel", At(10));
            box = e.SpawnEntity("BoxCardboard", At(11));
            Assert.That(containers.Insert(nested, containers.EnsureContainer<Container>(box, "test-inner")), Is.True);
            Assert.That(containers.Insert(box, e.GetComponent<EntityStorageComponent>(crate).Contents), Is.True);
            if (buildOnExpedition)
            {
                var husbandry = e.System<AnimalHusbandrySystem>();
                e.GetComponent<Content.Shared.Nutrition.AnimalHusbandry.ReproductiveComponent>(animals[0]).BreedChance = 1;
                Assert.That(husbandry.TryReproduce(animals[0], animals[1]), Is.True);
                husbandry.Birth(animals[0]);
                Hydrate("MonkeyCube", 12);
                Hydrate("KoboldCube", 13);
                var puddles = e.System<Content.Server.Fluids.EntitySystems.PuddleSystem>();
                foreach (var x in new[] { 17, 18 })
                    puddles.TrySpillAt(At(x), new Solution("BuzzochloricBees", 2), out _, sound: false);

                var aboard = Animals();
                Assert.That(aboard, Is.SupersetOf(animals));
                Assert.That(aboard.Select(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID),
                    Is.EquivalentTo(new[] { "MobCow", "MobCow", "MobCow", "MobBee", "MobBee", "MobMonkey", "MobKobold" }));
                animals = aboard;
            }
            passengers = [builder, visitor, late, clone, bot, placed, .. animals];
            anatomy = PassengerAnatomy();
        });

        async Task Fly(EntityUid map)
        {
            await pair.Server.WaitAssertion(() =>
                pair.Server.EntMan.System<SharedTransformSystem>().SetCoordinates(space.Grid,
                    new EntityCoordinates(map, new Vector2(10, 10))));
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() =>
            {
                var e = pair.Server.EntMan;
                var containers = e.System<SharedContainerSystem>();
                Assert.That(e.EntityExists(frame), Is.False);
                Assert.That(joiner.AttachedEntity, Is.EqualTo(late));
                Assert.That(e.EntityExists(loose), Is.False);
                Assert.That(e.EntityExists(nested), Is.False);
                if (buildOnExpedition)
                    Assert.That(Animals(), Is.EquivalentTo(animals));
                foreach (var passenger in passengers)
                {
                    Assert.That(e.EntityExists(passenger), Is.True, $"Lost {passenger} on map {map}");
                    Assert.That(e.GetComponent<TransformComponent>(passenger).MapUid, Is.EqualTo(map));
                    Assert.That(e.HasComponent<ExpeditionMobComponent>(passenger), Is.False);
                }
                foreach (var passenger in animals)
                    Assert.That(e.HasComponent<ExpeditionSalvageComponent>(passenger), Is.False);
                Assert.That(PassengerAnatomy(), Is.EquivalentTo(anatomy));
                Assert.That(e.EntityExists(borg), Is.True);
                Assert.That(e.GetComponent<TransformComponent>(borg).GridUid, Is.EqualTo(space.Grid.Owner));
                Assert.That(OnlyBorg(), Is.EqualTo(borg));
                Assert.That(pair.Player!.AttachedEntity, Is.EqualTo(borg));
                Assert.That(e.GetComponent<TransformComponent>(borg).MapUid, Is.EqualTo(map));
                Assert.That(containers.GetContainer(borg, "cell_slot").ContainedEntities, Is.EqualTo(new[] { cell }));
                Assert.That(containers.GetContainer(borg, "borg_brain").ContainedEntities, Is.EqualTo(new[] { brain }));
                Assert.That(containers.GetContainer(borg, "borg_module").ContainedEntities, Is.EquivalentTo(modules));
                foreach (var item in modules.Append(brain).Append(cell))
                    Assert.That(e.GetComponent<TransformComponent>(item).ParentUid, Is.EqualTo(borg));
            });
        }
        foreach (var map in new[] { ftl.MapUid, space.MapUid, ftl.MapUid, second.MapUid, ftl.MapUid, space.MapUid })
            await Fly(map);

        if (buildOnExpedition)
        {
            var e = pair.Server.EntMan;
            await pair.Server.WaitAssertion(() => e.System<SharedMapSystem>().SetPaused(space.MapId, true));
            var restored = await SpaceChunkPersistenceTests.RoundTripForRevisit(pair.Server, first.MapUid);
            await Fly(ftl.MapUid);
            await Fly(restored);
            EntityUid child = default, changed = default, manual = default;
            await pair.Server.WaitAssertion(() =>
            {
                var maps = e.System<SharedMapSystem>();
                maps.SetPaused(space.MapId, false);
                maps.SetPaused(e.GetComponent<TransformComponent>(restored).MapID, false);
                EntityUid Find(string name) => e.EntityQuery<MetaDataComponent>(true).Single(meta => meta.EntityName == name).Owner;
                void CheckNative(EntityUid mob)
                {
                    Assert.That(e.GetComponent<ExpeditionMobComponent>(mob).Expedition, Is.EqualTo(restored));
                    Assert.That(e.HasComponent<ExpeditionSalvageComponent>(mob), Is.True);
                    var body = e.System<BodySystem>();
                    var anatomy = body.GetBodyChildren(mob).Select(p => p.Id).Concat(body.GetBodyOrgans(mob).Select(o => o.Id));
                    foreach (var part in anatomy.Append(mob))
                    {
                        Assert.That(e.HasComponent<ExpeditionSalvageComponent>(part), Is.True);
                        Assert.That(e.System<PricingSystem>().GetPrice(part), Is.Zero);
                    }
                }
                var hen = Find("DL-revisit-hen");
                CheckNative(hen);
                Assert.That(e.GetComponent<ExpeditionLootOriginComponent>(hen).FaunaSource, Is.True);
                var egg = Find("DL-revisit-egg");
                var origin = e.GetComponent<ExpeditionLootOriginComponent>(egg);
                Assert.That(origin.Expedition, Is.EqualTo(restored));
                Assert.That(origin.FaunaSource, Is.True);
                e.System<SharedTransformSystem>().SetCoordinates(egg, space.GridCoords);
                e.GetComponent<TimedSpawnerComponent>(egg).NextFire = TimeSpan.Zero;
                e.System<Content.Server.Spawners.EntitySystems.SpawnerSystem>().Update(0f);
                child = e.EntityQuery<ExpeditionMobComponent>(true).Single(m =>
                    e.GetComponent<TransformComponent>(m.Owner).GridUid == space.Grid.Owner).Owner;
                CheckNative(child);
                changed = e.System<PolymorphSystem>().PolymorphEntity(hen,
                    new PolymorphConfiguration { Entity = "MobMouse" })!.Value;
                CheckNative(changed);
                var containers = e.System<SharedContainerSystem>();
                Assert.That(containers.Insert(child, containers.GetContainer(box, "test-inner")), Is.True);
                e.System<SharedTransformSystem>().SetCoordinates(changed, space.GridCoords);
                manual = e.SpawnEntity("MobMouse", new EntityCoordinates(restored, new Vector2(.5f)));
                Assert.That(e.HasComponent<ExpeditionMobComponent>(manual), Is.False);
                Assert.That(e.HasComponent<ExpeditionSalvageComponent>(manual), Is.False);
                e.System<SharedTransformSystem>().SetCoordinates(manual, space.GridCoords);
            });
            await Fly(ftl.MapUid);
            await Fly(space.MapUid);
            await pair.Server.WaitAssertion(() =>
            {
                Assert.That(e.EntityExists(child), Is.False);
                Assert.That(e.EntityExists(changed), Is.False);
                Assert.That(e.EntityExists(manual), Is.True);
                Assert.That(e.EntityExists(box), Is.True);
            });
        }
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PlacementAndDirectSpawnsAreDistinctFromGeneratedMobs()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid placed = default, raw = default, native = default;
        var request = new RequestPlaceEntitiesEvent { Prototype = "MobHuman" };
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var player = pair.Player!;
            var visitor = e.SpawnEntity("MobHuman", home.GridCoords);
            e.System<MindSystem>().TransferTo(e.System<MindSystem>().GetOrCreateMind(player.UserId).Owner, visitor);
            pair.Server.ResolveDependency<IAdminManager>().PromoteHost(player);
            MarkExpedition(e, expedition.MapUid);
            request.Coordinates.Add(e.GetNetCoordinates(expedition.GridCoords));
        });
        await pair.Client.WaitPost(() => pair.Client.EntMan.EntityNetManager!.SendSystemNetworkMessage(request));
        await pair.RunTicksSync(5);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = expedition.GridCoords;
            var query = e.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var meta, out var transform))
            {
                if (meta.EntityPrototype?.ID != "MobHuman" || transform.MapUid != expedition.MapUid)
                    continue;
                Assert.That(placed.Valid, Is.False);
                placed = uid;
            }
            Assert.That(placed.Valid, Is.True);
            raw = e.SpawnEntity("MobCleanBot", coords);
            native = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobCleanBot", coords);
            e.EventBus.RaiseEvent(EventSource.Local,
                new PlacementEntityEvent([new(native, coords)], PlacementEventAction.Create, pair.Player!.UserId));
            Assert.That(e.HasComponent<ExpeditionMobComponent>(raw), Is.False);
            Assert.That(e.HasComponent<ExpeditionMobComponent>(native), Is.True);
            e.System<SharedTransformSystem>().SetCoordinates(expedition.Grid, new EntityCoordinates(home.MapUid, Vector2.One));
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            Assert.That(e.EntityExists(placed), Is.True);
            Assert.That(e.EntityExists(raw), Is.True);
            Assert.That(e.EntityExists(native), Is.False);
            Assert.That(e.HasComponent<ExpeditionSalvageComponent>(placed), Is.False);
            foreach (var organ in e.System<BodySystem>().GetBodyOrgans(placed))
                Assert.That(e.HasComponent<ExpeditionSalvageComponent>(organ.Id), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PlacementAndReplacementsKeepTheirOwnOrigin()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid placed = default, native = default, changed = default, restored = default;
        EntityUid indirect = default, intermediate = default, rebuilt = default;
        EntityUid monkey = default, chassis = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            MarkExpedition(e, expedition.MapUid);
            var anchor = e.SpawnEntity(null, expedition.GridCoords);
            pair.Server.ResolveDependency<IServerConsoleHost>().ExecuteCommand($"spawn MobMouse {e.GetNetEntity(anchor)}");
            var query = e.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var meta, out var transform))
            {
                if (meta.EntityPrototype?.ID == "MobMouse" && transform.MapUid == expedition.MapUid)
                    placed = uid;
            }
            Assert.That(placed.Valid, Is.True);
            // A command that invokes a real generator must not exempt its output.
            var host = pair.Server.ResolveDependency<IServerConsoleHost>();
            const string command = "test_expedition_indirect_spawn";
            host.RegisterCommand(command, "Test fixture", "", (_, _, _) =>
                indirect = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", expedition.GridCoords));
            try { host.ExecuteCommand(command); }
            finally { host.UnregisterCommand(command); }
            Assert.That(indirect.Valid, Is.True);
            native = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", expedition.GridCoords);
            Assert.That(e.HasComponent<ExpeditionMobComponent>(native), Is.True);
            var origins = e.System<ExpeditionMobSystem>();
            var item = e.SpawnEntity("Pen", expedition.GridCoords);
            Assert.That(e.HasComponent<ExpeditionMobComponent>(item), Is.False);

            restored = e.SpawnEntity("MobMouse", home.GridCoords, origins.Replacement(native));
            Assert.That(e.GetComponent<ExpeditionMobComponent>(restored).Expedition, Is.EqualTo(expedition.MapUid));
            // Neither the intermediate item nor its reconstruction gets a map-change event.
            intermediate = e.SpawnEntity("Pen", home.GridCoords, origins.Replacement(native));
            rebuilt = e.SpawnEntity("MobCleanBot", home.GridCoords,
                origins.Replacement(intermediate));
            var cube = e.SpawnEntity("MonkeyCube", home.GridCoords, origins.Replacement(native));
            e.System<ReactiveSystem>().DoEntityReaction(cube, new Solution("Water", 1), ReactionMethod.Touch);
            monkey = e.EntityQuery<MobStateComponent>(true).Single(mob =>
                e.GetComponent<MetaDataComponent>(mob.Owner).EntityPrototype?.ID == "MobMonkey").Owner;

            var frame = e.SpawnEntity("CyborgEndoskeleton", home.GridCoords, origins.Replacement(native));
            var construction = e.System<ConstructionSystem>();
            Assert.That(construction.ChangeNode(frame, placed, "finish"), Is.True);
            Assert.That(construction.ChangeNode(frame, placed, "cyborg"), Is.True);
            chassis = e.EntityQuery<BorgChassisComponent>(true).Single().Owner;
            foreach (var uid in new[] { intermediate, rebuilt, monkey, chassis })
            {
                Assert.That(e.GetComponent<ExpeditionMobComponent>(uid).Expedition, Is.EqualTo(expedition.MapUid));
                Assert.That(e.HasComponent<ExpeditionSalvageComponent>(uid), Is.True);
            }
            changed = e.System<PolymorphSystem>().PolymorphEntity(native,
                new PolymorphConfiguration { Entity = "MobMouse" })!.Value;
            Assert.That(e.GetComponent<ExpeditionMobComponent>(changed).Expedition, Is.EqualTo(expedition.MapUid));
            e.System<SharedTransformSystem>().SetCoordinates(expedition.Grid, new EntityCoordinates(home.MapUid, Vector2.One));
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            Assert.That(e.EntityExists(placed), Is.True);
            Assert.That(e.HasComponent<ExpeditionSalvageComponent>(placed), Is.False);
            Assert.That(e.EntityExists(restored), Is.False);
            Assert.That(e.EntityExists(intermediate), Is.False);
            Assert.That(e.EntityExists(rebuilt), Is.False);
            Assert.That(e.EntityExists(monkey), Is.False);
            Assert.That(e.EntityExists(chassis), Is.False);
            Assert.That(e.EntityExists(indirect), Is.False);
            Assert.That(e.EntityExists(changed), Is.False);
            Assert.That(e.EntityExists(native), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CloningPreservesCrewAndNativeAnatomyRestrictions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            MarkExpedition(e, expedition.MapUid);
            var visitor = e.SpawnEntity("MobHuman", home.GridCoords);
            e.System<SharedTransformSystem>().SetCoordinates(visitor, expedition.GridCoords);
            var native = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHuman", expedition.GridCoords);
            var mind = e.System<MindSystem>().GetOrCreateMind(pair.Player!.UserId);
            foreach (var source in new[] { visitor, native })
            {
                var pod = e.SpawnEntity("CloningPod", expedition.GridCoords);
                var component = e.GetComponent<CloningPodComponent>(pod);
                Assert.That(e.System<SharedMaterialStorageSystem>().TrySetMaterialAmount(pod, component.RequiredMaterial, 1000), Is.True);
                Assert.That(e.System<CloningSystem>().TryCloning(pod, source, mind, component), Is.True);
                var clone = component.BodyContainer.ContainedEntity!.Value;
                Assert.That(e.HasComponent<ExpeditionMobComponent>(clone), Is.EqualTo(source == native));
                var body = e.System<BodySystem>();
                var anatomy = body.GetBodyChildren(clone).Select(p => p.Id).Concat(body.GetBodyOrgans(clone).Select(o => o.Id)).ToArray();
                Assert.That(anatomy, Has.Length.EqualTo(17));
                foreach (var item in anatomy.Append(clone))
                {
                    Assert.That(e.HasComponent<ExpeditionSalvageComponent>(item), Is.EqualTo(source == native));
                    if (source == native)
                        Assert.That(e.System<PricingSystem>().GetPrice(item), Is.Zero);
                }
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MobMouse", false)]
    [TestCase("MobHuman", true)]
    [TestCase("NFMobXenoQueen", true)]
    [TestCase("MobRogueSiliconBoss", false)]
    [TestCase("MobCleanBot", false)]
    public async Task NativeMobsBurstOnDirectMapExit(string prototype, bool dead)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid mob = default;
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            MarkExpedition(entities, expedition.MapUid);
            mob = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity(prototype, expedition.GridCoords);
            if (dead)
                entities.System<MobStateSystem>().ChangeMobState(mob, MobState.Dead);

            entities.System<SharedTransformSystem>().SetCoordinates(mob, home.GridCoords);
            Assert.That(entities.EntityExists(mob), Is.True, "Gibbing must wait until the transform move finishes.");
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.EntityExists(mob), Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShuttleAndNestedContainerExitBurstsNativesAndPreservesVisitorsAndLoot()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid native = default, lateSpawn = default, visitor = default, crew = default, crate = default, loot = default;
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var transforms = entities.System<SharedTransformSystem>();
            MarkExpedition(entities, expedition.MapUid);
            visitor = entities.SpawnEntity("MobMouse", home.GridCoords);
            crew = entities.SpawnEntity("MobHuman", home.GridCoords);
            transforms.SetCoordinates(home.Grid, new EntityCoordinates(expedition.MapUid, new Vector2(10, 10)));
            native = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("NFMobXeno", expedition.GridCoords);
            entities.System<MobStateSystem>().ChangeMobState(native, MobState.Dead);
            crate = entities.SpawnEntity("CrateGenericSteel", home.GridCoords);
            loot = entities.SpawnEntity("SheetSteel1", home.GridCoords);
            var storage = entities.GetComponent<EntityStorageComponent>(crate).Contents;
            var containers = entities.System<SharedContainerSystem>();
            Assert.That(containers.Insert(native, storage), Is.True);
            Assert.That(containers.Insert(loot, storage), Is.True);
            // Covers later spawns and mobs created aboard the expedition's shuttle.
            lateSpawn = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", home.GridCoords);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            Assert.That(entities.EntityExists(native), Is.True, "Boarding a shuttle within the expedition is allowed.");
            Assert.That(entities.EntityExists(lateSpawn), Is.True);
            entities.System<SharedTransformSystem>().SetCoordinates(home.Grid, new EntityCoordinates(home.MapUid, Vector2.Zero));
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            Assert.Multiple(() =>
            {
                Assert.That(entities.EntityExists(native), Is.False);
                Assert.That(entities.EntityExists(lateSpawn), Is.False);
                Assert.That(entities.EntityExists(visitor), Is.True);
                Assert.That(entities.EntityExists(crew), Is.True);
                Assert.That(entities.EntityExists(crate), Is.True);
                Assert.That(entities.EntityExists(loot), Is.True);
            });
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NativeMobsCannotEscapeThroughAnotherExpeditionOrNullspace(bool nullspace)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var expedition = await pair.CreateTestMap();
        var other = await pair.CreateTestMap();
        EntityUid mob = default;
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            MarkExpedition(entities, expedition.MapUid);
            MarkExpedition(entities, other.MapUid);
            mob = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobMouse", expedition.GridCoords);
            var transforms = entities.System<SharedTransformSystem>();
            if (nullspace)
                transforms.DetachEntity(mob, entities.GetComponent<TransformComponent>(mob));
            else
                transforms.SetCoordinates(mob, other.GridCoords);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.EntityExists(mob), Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NestAndFertilizedEggsKeepOriginWhenMovedBeforeHatching()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid imported = default;
        EntityUid[] young = [];
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var transforms = e.System<SharedTransformSystem>();
            MarkExpedition(e, expedition.MapUid);
            var loot = e.System<ExpeditionLootSystem>();
            var nest = loot.SpawnBiomeEntity("AberrantFleshDigestiveSack", expedition.GridCoords);
            var hen = loot.SpawnBiomeEntity("MobChicken", expedition.GridCoords);
            e.System<AnimalHusbandrySystem>().Birth(hen);
            var eggs = new System.Collections.Generic.List<EntityUid>();
            var timers = e.AllEntityQueryEnumerator<TimedSpawnerComponent, MetaDataComponent>();
            while (timers.MoveNext(out var egg, out _, out var meta))
            {
                if (meta.EntityPrototype?.ID == "FoodEggChickenFertilized")
                    eggs.Add(egg);
            }
            Assert.That(eggs, Is.Not.Empty);
            // The same prototype placed directly on the expedition must not inherit the nest's origin.
            var manual = e.SpawnEntity("FoodEggChickenFertilized", expedition.GridCoords);
            foreach (var source in eggs.Append(nest).Append(manual))
            {
                var timer = e.GetComponent<TimedSpawnerComponent>(source);
                timer.NextFire = TimeSpan.Zero;
                timer.Chance = 1;
                timer.MinimumEntitiesSpawned = timer.MaximumEntitiesSpawned = 1;
                transforms.Unanchor(source);
                transforms.SetCoordinates(source, home.GridCoords);
            }

            e.System<Content.Server.Spawners.EntitySystems.SpawnerSystem>().Update(0f);
            var children = new System.Collections.Generic.List<EntityUid>();
            var mobs = e.AllEntityQueryEnumerator<MobStateComponent, TransformComponent>();
            while (mobs.MoveNext(out var mob, out _, out var xform))
            {
                if (xform.MapUid != home.MapUid)
                    continue;
                if (!e.TryGetComponent<ExpeditionMobComponent>(mob, out var native))
                {
                    Assert.That(imported.Valid, Is.False);
                    imported = mob;
                    Assert.That(e.GetComponent<MetaDataComponent>(mob).EntityPrototype!.ID, Does.StartWith("MobChicken"));
                    continue;
                }
                Assert.That(native.Expedition, Is.EqualTo(expedition.MapUid));
                Assert.That(e.HasComponent<ExpeditionSalvageComponent>(mob), Is.True);
                children.Add(mob);
            }
            Assert.That(imported.Valid, Is.True);
            Assert.That(children, Has.Count.EqualTo(eggs.Count + 1));
            Assert.That(children.Any(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID.StartsWith("MobFlesh")), Is.True);
            young = children.ToArray();
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var child in young)
                Assert.That(pair.Server.EntMan.EntityExists(child), Is.False);
            Assert.That(pair.Server.EntMan.EntityExists(imported), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DragonEggChecksOriginBeforeTakingGhostRole(bool native)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var expedition = await pair.CreateTestMap();
        var home = await pair.CreateTestMap();
        EntityUid child = default, egg = default, shell = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var player = pair.Player!;
            var minds = e.System<MindSystem>();
            var observer = minds.GetOrCreateMind(player.UserId);
            var ghost = e.System<GhostSystem>().SpawnGhost(observer.Owner, home.GridCoords);
            Assert.That(ghost, Is.Not.Null);
            Assert.That(player.AttachedEntity, Is.EqualTo(ghost));
            MarkExpedition(e, expedition.MapUid);
            var maps = e.System<SharedMapSystem>();
            maps.SetPaused(e.GetComponent<TransformComponent>(expedition.MapUid).MapID, false);
            egg = e.SpawnEntity("DragonEgg", expedition.GridCoords);
            if (native)
            {
                var parent = e.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobDragonDungeon", expedition.GridCoords);
                e.System<ExpeditionSalvageSystem>().ProtectButcherProduct(parent, egg);
                e.DeleteEntity(parent);
            }

            var roles = e.System<GhostRoleSystem>();
            var role = e.GetComponent<GhostRoleComponent>(egg);
            var available = roles.GetGhostRoleCount();
            var listed = roles.GetGhostRolesInfo(player).Single(info => info.Identifier == role.Identifier);
            var transforms = e.System<SharedTransformSystem>();
            transforms.SetCoordinates(egg, home.GridCoords);
            if (native)
            {
                // A request from a previously opened menu must not consume the egg or replace the observer.
                var visible = roles.GetGhostRolesInfo(player).Any(info => info.Identifier == listed.Identifier);
                var accepted = roles.Takeover(player, listed.Identifier);
                Assert.That(accepted, Is.False);
                Assert.That(visible, Is.False);
                Assert.That(roles.GetGhostRoleCount(), Is.EqualTo(available - 1));
                Assert.That(e.IsQueuedForDeletion(egg), Is.False);
                Assert.That(role.Taken, Is.False);
                Assert.That(player.AttachedEntity, Is.EqualTo(ghost));
                Assert.That(minds.GetOrCreateMind(player.UserId).Owner, Is.EqualTo(observer.Owner));
                transforms.SetCoordinates(egg, expedition.GridCoords);
            }

            Assert.That(roles.GetGhostRoleCount(), Is.EqualTo(available));
            Assert.That(roles.GetGhostRolesInfo(player).Any(info => info.Identifier == role.Identifier), Is.True);
            Assert.That(roles.Takeover(player, role.Identifier), Is.True);
            Assert.That(roles.Takeover(player, role.Identifier), Is.False);
            Assert.That(e.IsQueuedForDeletion(egg), Is.True);
            shell = player.AttachedEntity!.Value;
            Assert.That(e.GetComponent<MetaDataComponent>(shell).EntityPrototype!.ID, Is.EqualTo("MobSpawnBabyDragon"));
            var mind = minds.GetOrCreateMind(player.UserId).Owner;
            e.GetComponent<TimedDespawnComponent>(shell).Lifetime = 0;
            e.System<Robust.Server.Spawners.TimedDespawnSystem>().Update(0f);
            child = player.AttachedEntity!.Value;
            Assert.That(e.GetComponent<MetaDataComponent>(child).EntityPrototype!.ID, Is.EqualTo("MobDragonPet"));
            Assert.That(minds.GetOrCreateMind(player.UserId).Owner, Is.EqualTo(mind));
            Assert.That(e.HasComponent<ExpeditionMobComponent>(child), Is.EqualTo(native));
            Assert.That(e.HasComponent<ExpeditionSalvageComponent>(child), Is.EqualTo(native));
            if (native)
                Assert.That(e.GetComponent<ExpeditionMobComponent>(child).Expedition, Is.EqualTo(expedition.MapUid));
            maps.SetPaused(e.GetComponent<TransformComponent>(expedition.MapUid).MapID, true);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            Assert.That(e.EntityExists(egg), Is.False);
            Assert.That(e.EntityExists(shell), Is.False);
            Assert.That(e.EntityExists(child), Is.True);
            Assert.That(pair.Player!.AttachedEntity, Is.EqualTo(child));
            if (native)
                e.System<SharedTransformSystem>().SetCoordinates(child, home.GridCoords);
        });
        if (native)
        {
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.EntityExists(child), Is.False));
        }
        await pair.CleanReturnAsync();
    }

    private static void MarkExpedition(IEntityManager entities, EntityUid map)
    {
        var expedition = entities.AddComponent<SalvageExpeditionComponent>(map);
        expedition.Station = entities.SpawnEntity(null, MapCoordinates.Nullspace);
        expedition.MissionParams = new SalvageMissionParams { MissionType = SalvageMissionType.Elimination };
        expedition.Rewards = [];
        entities.System<SharedMapSystem>().SetPaused(entities.GetComponent<TransformComponent>(map).MapID, true);
    }
}
