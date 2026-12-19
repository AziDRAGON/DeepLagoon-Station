using Content.Server._DeepLagoon.Salvage;
using Content.Shared.Mobs.Components;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Server.Ghost.Roles;
using Content.Server.Ghost.Roles.Components;
using Content.Server.Mech.Systems;
using Content.Server.NPC;
using Content.Server.NPC.Components;
using Content.Server.NPC.Systems;
using Content.Server._NF.Salvage;
using Content.Server.NPC.HTN;
using Content.Server.Salvage.Expeditions;
using Content.Server.Spawners.Components;
using Content.Server.Spawners.EntitySystems;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.CombatMode.Pacification;
using Content.Shared.Mind;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Prototypes;
using Content.Shared.NPC.Systems;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Spawners;
using Robust.Shared.Maths;
using Robust.Server.Player;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class SalvageExpeditionHostilityTests
{
    [Test]
    public async Task DefendersTargetEveryCrewFactionDespiteFriendshipAndIgnoreExceptions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var map = CreateExpedition(entities, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var factions = entities.System<NpcFactionSystem>();
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var crew = entities.SpawnEntity("MobHuman", coords);
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(crew), Is.False);
            var defenders = new[]
            {
                "NFMobXeno", "NFMobXenoQueen", "NFMobCarp", "MobDragonDungeon",
                "MobSyndicateNavalCommanderA", "MobBloodCultistAscended", "MobHorrorExpeditions",
                "MobArgocyteLeviathingExpeditions", "MobDinosaurTrexExpeditions", "MobMercenaryCaptain",
                "MobExplorerBoss", "MobRogueSiliconBoss", "MobPunkGangerLeader",
                "WeaponTurretSyndicate", "WeaponTurretXeno", "BloodCultTurret"
            }.Select(id => entities.System<ExpeditionLootSystem>().SpawnBiomeEntity(id, coords)).ToArray();

            foreach (var defender in defenders)
            {
                Assert.That(entities.GetComponent<NpcForcedHostilityComponent>(defender).Group, Is.EqualTo(map));
                Assert.That(entities.HasComponent<Content.Server.Salvage.ExpeditionSalvageComponent>(defender), Is.True);
                factions.IgnoreEntity(defender, crew);
                Assert.That(factions.IsIgnored(defender, crew), Is.False);
            }

            var crewFactions = prototypes.EnumeratePrototypes<NpcFactionPrototype>().ToArray();
            foreach (var faction in crewFactions)
            {
                factions.ClearFactions(crew);
                factions.AddFaction(crew, faction.ID);
                foreach (var defender in defenders)
                {
                    Assert.That(factions.IsEntityFriendly(defender, crew), Is.False, faction.ID);
                    Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(crew), faction.ID);
                    Assert.That(factions.GetNearbyFriendlies(defender, 8f), Does.Not.Contain(crew), faction.ID);
                }
            }

            factions.ClearFactions(crew);
            foreach (var defender in defenders)
            {
                factions.ClearFactions(defender);
                Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(crew), "Factionless crew and defenders must still be enemies.");
            }
            TestContext.Out.WriteLine($"Checked {defenders.Length} defenders against all {crewFactions.Length} NPC factions and factionless crew.");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AllMissionSpawnsAndTheirPossibleChildrenReceiveHostility()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var map = CreateExpedition(entities, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var visited = new HashSet<EntProtoId>();
            void CheckSpawn(EntProtoId id)
            {
                if (!visited.Add(id))
                    return;
                var prototype = prototypes.Index(id);
                foreach (var registry in prototype.Components.Values)
                {
                    if (registry.Component is RandomSpawnerComponent random)
                        foreach (var child in random.Prototypes.Concat(random.RarePrototypes))
                            CheckSpawn(child);
                    if (registry.Component is TimedSpawnerComponent timed)
                        foreach (var child in timed.Prototypes)
                            CheckSpawn(child);
                }

                var spawned = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity(id, coords);
                if (entities.EntityExists(spawned) && entities.HasComponent<MobStateComponent>(spawned))
                    Assert.That(entities.GetComponent<ExpeditionMobComponent>(spawned).Expedition, Is.EqualTo(map), id.Id);
                if (!entities.EntityExists(spawned) || !entities.HasComponent<HTNComponent>(spawned))
                    return;
                Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(spawned), Is.True, id.Id);
                Assert.That(entities.GetComponent<NpcForcedHostilityComponent>(spawned).Group, Is.EqualTo(map), id.Id);
            }

            foreach (var faction in prototypes.EnumeratePrototypes<SalvageFactionPrototype>())
            {
                foreach (var entry in faction.MobGroups.SelectMany(group => group.Entries))
                    if (entry.PrototypeId is { } id)
                        CheckSpawn(id);
                foreach (var key in new[] { "Megafauna", "DefenseStructure" })
                    if (faction.Configs.TryGetValue(key, out var id))
                        CheckSpawn(id);
            }
            TestContext.Out.WriteLine($"Checked {visited.Count} mission prototypes, including common, rare and timed spawner children.");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NativeNestTimerAndRehydratedCubesRespectOrigin()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var home = await pair.CreateTestMap();
        EntityUid native = default, visitor = default, child = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var map = CreateExpedition(e, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var maps = e.System<SharedMapSystem>();
            var mapId = e.GetComponent<MapComponent>(map).MapId;
            maps.SetPaused(mapId, false);
            var loot = e.System<ExpeditionLootSystem>();
            var nest = loot.SpawnBiomeEntity("AberrantFleshDigestiveSack", coords);
            var timer = e.GetComponent<TimedSpawnerComponent>(nest);
            timer.NextFire = TimeSpan.Zero;
            timer.Chance = 1;
            timer.MinimumEntitiesSpawned = timer.MaximumEntitiesSpawned = 1;
            e.System<SpawnerSystem>().Update(0f);
            child = e.AllComponents<MobStateComponent>().Single(m =>
                e.GetComponent<TransformComponent>(m.Uid).MapUid == map &&
                e.GetComponent<MetaDataComponent>(m.Uid).EntityPrototype!.ID.StartsWith("MobFlesh")).Uid;
            AssertNative(child);

            EntityUid Hydrate(ComponentRegistry overrides = null)
            {
                var cube = e.SpawnEntity("MonkeyCube", coords, overrides);
                e.System<ReactiveSystem>().DoEntityReaction(cube, new Solution("Water", 1), ReactionMethod.Touch);
                Assert.That(e.IsQueuedForDeletion(cube), Is.True);
                return e.AllComponents<MobStateComponent>().Single(m => m.Uid != visitor &&
                    e.GetComponent<TransformComponent>(m.Uid).MapUid == map &&
                    e.GetComponent<MetaDataComponent>(m.Uid).EntityPrototype!.ID == "MobMonkey").Uid;
            }

            visitor = Hydrate();
            Assert.That(e.HasComponent<ExpeditionMobComponent>(visitor), Is.False);
            Assert.That(e.HasComponent<NpcForcedHostilityComponent>(visitor), Is.False);
            native = Hydrate(e.System<ExpeditionMobSystem>().Replacement(child));
            AssertNative(native);

            void AssertNative(EntityUid mob)
            {
                Assert.That(e.GetComponent<ExpeditionMobComponent>(mob).Expedition, Is.EqualTo(map));
                Assert.That(e.HasComponent<Content.Server.Salvage.ExpeditionSalvageComponent>(mob), Is.True);
                Assert.That(e.GetComponent<NpcForcedHostilityComponent>(mob).Group, Is.EqualTo(map));
            }

            maps.SetPaused(mapId, true);
            foreach (var mob in new[] { native, visitor, child })
                e.System<SharedTransformSystem>().SetCoordinates(mob, home.GridCoords);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            Assert.That(e.EntityExists(native), Is.False);
            Assert.That(e.EntityExists(child), Is.False);
            Assert.That(e.EntityExists(visitor), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task VisitingPetsStayFriendlyAndDefendersRemainHostileAfterBoarding()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var xforms = entities.System<SharedTransformSystem>();
            var factions = entities.System<NpcFactionSystem>();
            var map = CreateExpedition(entities, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var home = maps.CreateMap(out var homeId);
            var homeGrid = maps.CreateGridEntity(homeId);
            maps.SetTile(homeGrid, Vector2i.Zero, new Tile(pair.Server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId));
            var homeCoords = new EntityCoordinates(homeGrid, new Vector2(0.5f, 0.5f));
            var crew = entities.SpawnEntity("MobHuman", homeCoords);
            factions.ClearFactions(crew);
            factions.AddFaction(crew, "Chimera");
            var pet = entities.SpawnEntity("MobCarp", homeCoords);
            factions.IgnoreEntity(pet, crew);
            var ordinaryFlesh = entities.SpawnEntity("MobHorrorExpeditions", homeCoords);
            Assert.That(factions.IsEntityFriendly(ordinaryFlesh, crew), Is.True);
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(ordinaryFlesh), Is.False);

            var defender = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", coords);
            var ally = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", coords);
            xforms.SetCoordinates(homeGrid, new EntityCoordinates(map, Vector2.Zero));
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(pet), Is.False);
            Assert.That(factions.IsIgnored(pet, crew), Is.True);
            // Newly spawned crew bodies on the expedition terrain must not become defenders either.
            var manual = entities.SpawnEntity("MobMouse", coords);
            Assert.That(entities.HasComponent<ExpeditionMobComponent>(manual), Is.False);
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(manual), Is.False);
            Assert.That(entities.HasComponent<Content.Server.Salvage.ExpeditionSalvageComponent>(manual), Is.False);
            var replacementBody = entities.SpawnEntity("MobHuman", coords);
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(replacementBody), Is.False);

            var lateDefender = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", coords);
            Assert.That(entities.GetComponent<NpcForcedHostilityComponent>(lateDefender).Group, Is.EqualTo(map));
            Assert.That(entities.GetComponent<NpcForcedHostilityComponent>(defender).Group, Is.EqualTo(map));
            var newPet = entities.SpawnEntity("MobCarp", homeCoords);
            Assert.That(entities.HasComponent<NpcForcedHostilityComponent>(newPet), Is.False);
            Assert.That(factions.IsEntityFriendly(defender, ally), Is.True);
            Assert.That(factions.IsEntityFriendly(defender, crew), Is.False);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(crew));
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(ally));
            var minds = entities.System<SharedMindSystem>();
            minds.TransferTo(minds.CreateMind(null, "Expedition crew"), ally);
            Assert.That(factions.IsEntityFriendly(defender, ally), Is.False, "A crew mind transferred into a defender body remains hostile.");
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(ally));
            xforms.SetCoordinates(defender, homeCoords);
            factions.IgnoreEntity(defender, crew);
            Assert.That(entities.HasComponent<PacifiedComponent>(defender), Is.False);
            Assert.That(entities.HasComponent<TimedDespawnComponent>(defender), Is.True);
            Assert.That(entities.GetComponent<NFSalvageMobRestrictionsComponent>(ordinaryFlesh).AddComponentsLeaveGrid.ContainsKey("Pacified"), Is.True);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(crew));
            xforms.SetCoordinates(homeGrid, new EntityCoordinates(home, Vector2.Zero));
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(crew));
            Assert.That(factions.IsIgnored(pet, crew), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CombatQueriesTargetOccupiedMechsAndFollowPilotChanges()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var map = CreateExpedition(entities, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var factions = entities.System<NpcFactionSystem>();
            var mechs = entities.System<MechSystem>();
            var utility = entities.System<NPCUtilitySystem>();
            var pilot = entities.SpawnEntity("MobHuman", coords);
            var mech = entities.SpawnEntity("MechRipleyBattery", coords.Offset(new Vector2(2f, 0f)));
            var defender = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", coords);
            var ordinary = entities.SpawnEntity("MobHorrorExpeditions", MapCoordinates.Nullspace);
            entities.System<SharedTransformSystem>().SetCoordinates(ordinary, coords);
            var turret = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("WeaponTurretSyndicate", coords);
            var blackboard = new NPCBlackboard();
            factions.ClearFactions(pilot);
            factions.AddFaction(pilot, "Chimera");

            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(mech));
            Assert.That(mechs.TryInsert(mech, pilot), Is.True);
            Assert.That(factions.GetNearbyHostiles(ordinary, 8f), Does.Not.Contain(mech));
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(pilot));

            blackboard.SetValue(NPCBlackboard.Owner, defender);
            Assert.That(utility.GetEntities(blackboard, "NearbyMeleeTargets", bestOnly: false).Entities.Keys, Does.Contain(mech));
            blackboard.SetValue(NPCBlackboard.Owner, turret);
            Assert.That(utility.GetEntities(blackboard, "NearbyGunTargets", bestOnly: false).Entities.Keys, Does.Contain(mech));

            factions.ClearFactions(pilot);
            var retaliation = entities.EnsureComponent<NPCRetaliationComponent>(ordinary);
            Assert.That(entities.System<NPCRetaliationSystem>().TryRetaliate((ordinary, retaliation), mech), Is.True);
            Assert.That(factions.GetNearbyHostiles(ordinary, 8f), Does.Contain(mech));
            Assert.That(factions.GetNearbyHostiles(ordinary, 8f), Does.Not.Contain(pilot));
            factions.DeAggroEntity(ordinary, pilot);

            factions.AddFaction(pilot, "NanoTrasen");
            Assert.That(factions.GetNearbyHostiles(ordinary, 8f), Does.Contain(mech));
            factions.IgnoreEntity(ordinary, pilot);
            Assert.That(factions.GetNearbyHostiles(ordinary, 8f), Does.Not.Contain(mech));
            factions.IgnoreEntity(defender, pilot);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(mech));
            entities.RemoveComponent<NpcFactionMemberComponent>(pilot);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Contain(mech));
            Assert.That(mechs.TryEject(mech), Is.True);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(mech));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NativeGhostRoleRemainsAlliedOnFootAndInMech()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, Connected = true, DummyTicker = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var tiles = pair.Server.ResolveDependency<ITileDefinitionManager>();
            var session = pair.Server.ResolveDependency<IPlayerManager>().Sessions.Single();
            var maps = entities.System<SharedMapSystem>();
            var factions = entities.System<NpcFactionSystem>();
            var map = CreateExpedition(entities, tiles);
            var otherMap = CreateExpedition(entities, tiles);
            var coords = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var defender = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", coords);
            var otherDefender = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobHorrorExpeditions", new EntityCoordinates(otherMap, new Vector2(0.5f, 0.5f)));
            var role = entities.System<ExpeditionLootSystem>().SpawnBiomeEntity("MobExplorerBoss", coords);
            var mech = entities.SpawnEntity("MechRipleyBattery", coords.Offset(new Vector2(2f, 0f)));
            var roleId = entities.GetComponent<GhostRoleComponent>(role).Identifier;

            maps.SetPaused(entities.GetComponent<MapComponent>(map).MapId, false);
            Assert.That(entities.System<GhostRoleSystem>().Takeover(session, roleId), Is.True);
            maps.SetPaused(entities.GetComponent<MapComponent>(map).MapId, true);

            factions.AggroEntity(defender, role);
            Assert.That(factions.IsEntityFriendly(defender, role), Is.True);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(role));
            Assert.That(factions.IsEntityFriendly(otherDefender, role), Is.False);

            Assert.That(entities.System<MechSystem>().TryInsert(mech, role), Is.True);
            factions.AggroEntity(defender, mech);
            Assert.That(factions.IsEntityFriendly(defender, mech), Is.True);
            Assert.That(factions.GetNearbyHostiles(defender, 8f), Does.Not.Contain(mech));
            Assert.That(factions.IsEntityFriendly(otherDefender, mech), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RoomSpawnAndVisitingParentKeepSeparateOriginsAfterDeparture()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var home = await pair.CreateTestMap();
        EntityUid child = default, visitor = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var map = CreateExpedition(e, pair.Server.ResolveDependency<ITileDefinitionManager>());
            var tile = new EntityCoordinates(map, new Vector2(0.5f, 0.5f));
            var loot = e.System<ExpeditionLootSystem>();
            // Same root and spawn path as DungeonSystem.SpawnRoomSteps.
            var native = loot.SpawnLoot(map, "MobCow", tile);
            visitor = e.SpawnEntity("MobCow", tile);
            Assert.That(e.GetComponent<ExpeditionMobComponent>(native).Expedition, Is.EqualTo(map));
            Assert.That(e.HasComponent<ExpeditionMobComponent>(visitor), Is.False);
            var husbandry = e.System<Content.Server.Nutrition.EntitySystems.AnimalHusbandrySystem>();
            e.GetComponent<Content.Shared.Nutrition.AnimalHusbandry.ReproductiveComponent>(visitor).BreedChance = 1;
            Assert.That(husbandry.TryReproduce(visitor, native), Is.True);
            e.DeleteEntity(native);
            e.System<SharedTransformSystem>().SetCoordinates(visitor, home.GridCoords);
            husbandry.Birth(visitor);

            var mobs = e.AllEntityQueryEnumerator<MobStateComponent, TransformComponent>();
            while (mobs.MoveNext(out var mob, out _, out var xform))
            {
                if (mob == visitor || xform.MapUid != home.MapUid)
                    continue;
                Assert.That(child.Valid, Is.False);
                child = mob;
            }
            Assert.That(child.Valid, Is.True);
            Assert.That(e.GetComponent<ExpeditionMobComponent>(child).Expedition, Is.EqualTo(map));
            Assert.That(e.HasComponent<Content.Server.Salvage.ExpeditionSalvageComponent>(visitor), Is.False);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(pair.Server.EntMan.EntityExists(visitor), Is.True);
            Assert.That(pair.Server.EntMan.EntityExists(child), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    private static EntityUid CreateExpedition(IEntityManager entities, ITileDefinitionManager tiles)
    {
        var maps = entities.System<SharedMapSystem>();
        var map = maps.CreateMap(out var mapId, runMapInit: false);
        var grid = entities.EnsureComponent<MapGridComponent>(map);
        maps.SetTile((map, grid), Vector2i.Zero, new Tile(tiles["Plating"].TileId));
        maps.SetTile((map, grid), new Vector2i(1, 0), new Tile(tiles["Plating"].TileId));
        maps.SetTile((map, grid), new Vector2i(2, 0), new Tile(tiles["Plating"].TileId));
        maps.InitializeMap(mapId);
        var expedition = entities.AddComponent<SalvageExpeditionComponent>(map);
        expedition.Station = entities.SpawnEntity(null, MapCoordinates.Nullspace);
        expedition.MissionParams = new SalvageMissionParams { MissionType = SalvageMissionType.Elimination };
        expedition.Rewards = [];
        maps.SetPaused(mapId, true);
        return map;
    }
}
