using System;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Pair;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Mapping;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._NF.Bank;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.CCVar;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Systems;
using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class AdminCleanupTests
{
    [SetUp]
    public void InitializeSqlite()
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.Batteries_V2.Init();
#endif
    }

    private static void Drive(AdminCleanupSystem system, AdminCleanupSystem.Operation job, IEntityManager entities)
    {
        for (var i = 0; i < 10000 && job.Phase is AdminCleanupSystem.Phase.Scanning or AdminCleanupSystem.Phase.Applying or AdminCleanupSystem.Phase.Undoing; i++)
        {
            // Advance the scheduler deadline without changing the engine's wall clock or the policy checks.
            job.NextSlice = TimeSpan.Zero;
            system.Update(0);
            entities.System<StagedMapDeletionSystem>().Update(0);
        }
        Assert.That(job.Phase, Is.Not.AnyOf(AdminCleanupSystem.Phase.Error, AdminCleanupSystem.Phase.Scanning, AdminCleanupSystem.Phase.Applying, AdminCleanupSystem.Phase.Undoing), job.Detail);
    }

    private static AdminCleanupSystem.Operation Ready(AdminCleanupSystem system, IEntityManager entities, string mode)
    {
        var job = system.Preview(null, AdminCleanupSystem.ParseMode(mode));
        Drive(system, job, entities);
        Assert.That(job.Phase, Is.EqualTo(AdminCleanupSystem.Phase.Ready), job.Detail);
        return job;
    }

    [Test]
    public async Task SpaceAndFloorRespectTilesContainersOfflineBodiesAndChangedPositions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>();
            var transforms = e.System<SharedTransformSystem>();
            var space = new EntityCoordinates(map.MapUid, new Vector2(1000, 1000));
            var thrown = e.SpawnEntity("Paper", space);
            var changing = e.SpawnEntity("Paper", space);
            var floor = e.SpawnEntity("Paper", map.GridCoords);
            var engine = e.SpawnEntity("Thruster", space);
            transforms.Unanchor(engine);
            var crate = e.SpawnEntity("CrateGenericSteel", space);
            var contents = e.SpawnEntity("Paper", space);
            var containers = e.System<SharedContainerSystem>();
            var storage = containers.EnsureContainer<Container>(crate, "cleanup-test-storage");
            Assert.That(containers.Insert(contents, storage), Is.True);
            var body = e.SpawnEntity("MobHuman", space);
            e.EnsureComponent<BankCharacterComponent>(body).User = Guid.NewGuid();
            var equipped = e.SpawnEntity("Paper", new EntityCoordinates(body, Vector2.Zero));
            var protectedItem = e.SpawnEntity("Paper", space);
            e.EnsureComponent<AdminCleanupProtectedComponent>(protectedItem);
            var maps = e.System<MapSystem>();
            var frozenMap = maps.CreateMap(out _);
            maps.SetPaused(e.GetComponent<Robust.Shared.Map.Components.MapComponent>(frozenMap).MapId, true);
            var frozen = e.SpawnEntity("Paper", new EntityCoordinates(frozenMap, Vector2.Zero));

            var job = Ready(cleanup, e, "space");
            Assert.That(e.EntityExists(thrown), Is.True, "Preview cannot delete anything.");
            Assert.That(job.Targets.Any(t => t.Uid == thrown), Is.True);
            Assert.That(job.Targets.Any(t => t.Uid == engine), Is.True, "Detached machinery is part of space junk.");
            foreach (var uid in new[] { floor, crate, contents, body, equipped, protectedItem, frozen })
                Assert.That(job.Targets.Any(t => t.Uid == uid), Is.False, $"Protected entity {uid} was selected.");
            transforms.SetCoordinates(changing, map.GridCoords);
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(e.EntityExists(thrown), Is.False);
            Assert.That(e.EntityExists(engine), Is.False);
            foreach (var uid in new[] { changing, floor, crate, contents, body, equipped, protectedItem, frozen }) Assert.That(e.EntityExists(uid), Is.True);
            Assert.That(job.Skipped, Is.Positive, "An object moved to a floor after preview must be rechecked.");

            var floorJob = Ready(cleanup, e, "floor");
            Assert.That(floorJob.Targets.Any(t => t.Uid == floor), Is.True);
            Assert.That(floorJob.Targets.Any(t => t.Uid == contents), Is.False);
            cleanup.Apply(floorJob); Drive(cleanup, floorJob, e);
            Assert.That(e.EntityExists(floor), Is.False);
            Assert.That(e.EntityExists(crate), Is.True);
            Assert.That(e.EntityExists(contents), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PeacefulDeadAndCleanbotModesKeepPlayersThreatsAndProtectedDescendants()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>();
            var mouse = e.SpawnEntity("MobMouse", map.GridCoords);
            var cat = e.SpawnEntity("MobCat", map.GridCoords);
            var threat = e.SpawnEntity("MobCarp", map.GridCoords);
            var offline = e.SpawnEntity("MobHuman", map.GridCoords);
            e.EnsureComponent<BankCharacterComponent>(offline).User = Guid.NewGuid();
            var unknown = e.SpawnEntity("MobMouse", map.GridCoords);
            e.RemoveComponent<NpcFactionMemberComponent>(unknown);
            var changing = e.SpawnEntity("MobMouse", map.GridCoords);
            var parent = e.SpawnEntity("MobMouse", map.GridCoords);
            var playerInside = e.SpawnEntity("MobMouse", new EntityCoordinates(parent, Vector2.Zero));
            e.EnsureComponent<BankCharacterComponent>(playerInside).User = Guid.NewGuid();
            var job = Ready(cleanup, e, "peaceful-npcs");
            Assert.That(job.Targets.Any(t => t.Uid == mouse), Is.True);
            Assert.That(job.Targets.Any(t => t.Uid == cat), Is.False,
                "A cat hostile to a player-owned mouse must be retained, even if it is normally a pet.");
            foreach (var uid in new[] { threat, offline, unknown, parent, playerInside }) Assert.That(job.Targets.Any(t => t.Uid == uid), Is.False);
            e.EnsureComponent<NpcForcedHostilityComponent>(changing).Group = map.MapUid;
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(e.EntityExists(mouse), Is.False);
            foreach (var uid in new[] { cat, threat, offline, unknown, parent, playerInside, changing }) Assert.That(e.EntityExists(uid), Is.True);

            e.System<MobStateSystem>().ChangeMobState(threat, MobState.Dead);
            e.System<MobStateSystem>().ChangeMobState(offline, MobState.Dead);
            var dead = Ready(cleanup, e, "dead-npcs");
            Assert.That(dead.Targets.Any(t => t.Uid == threat), Is.True, "Dead NPC cleanup is independent of faction.");
            Assert.That(dead.Targets.Any(t => t.Uid == offline), Is.False);
            cleanup.Apply(dead); Drive(cleanup, dead, e);
            Assert.That(e.EntityExists(threat), Is.False);
            Assert.That(e.EntityExists(offline), Is.True);

            var bot = e.SpawnEntity("MobCleanBot", map.GridCoords);
            var playerBot = e.SpawnEntity("MobCleanBot", map.GridCoords);
            e.EnsureComponent<BankCharacterComponent>(playerBot).User = Guid.NewGuid();
            var bots = Ready(cleanup, e, "cleanbots");
            Assert.That(bots.Targets.Any(t => t.Uid == bot), Is.True);
            Assert.That(bots.Targets.Any(t => t.Uid == playerBot), Is.False);
            cleanup.Apply(bots); Drive(cleanup, bots, e);
            Assert.That(e.EntityExists(bot), Is.False);
            Assert.That(e.EntityExists(playerBot), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task GridCleanupPreservesOfflineShipsPostAlphaAndUnknownOriginsAndUsesStagedDeletion()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        var testMap = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>(); var maps = e.System<MapSystem>();
            var victim = testMap.Grid.Owner;
            var source = e.EnsureComponent<GridMapSourceComponent>(victim);
            source.Source = "/Maps/cleanup-runtime-expendable.yml"; source.FromContent = true;
            var ship = maps.CreateGridEntity(testMap.MapId).Owner;
            e.EnsureComponent<ShipOwnershipComponent>(ship).OwnerUserId = new NetUserId(Guid.NewGuid());
            var postAlpha = maps.CreateGridEntity(testMap.MapId).Owner;
            e.System<MetaDataSystem>().SetEntityName(postAlpha, "Post Alpha");
            var unknown = maps.CreateGridEntity(testMap.MapId).Owner;
            var explicitKeep = maps.CreateGridEntity(testMap.MapId).Owner;
            e.EnsureComponent<AdminCleanupProtectedComponent>(explicitKeep);
            var hostileGridEntity = maps.CreateGridEntity(testMap.MapId);
            var hostileGrid = hostileGridEntity.Owner;
            e.System<SharedTransformSystem>().SetCoordinates(hostileGrid, new EntityCoordinates(testMap.MapUid, new Vector2(2000, 2000)));
            maps.SetTile(hostileGridEntity, new Robust.Shared.Maths.Vector2i(0, 0), testMap.Tile.Tile);
            var hostileSource = e.EnsureComponent<GridMapSourceComponent>(hostileGrid);
            hostileSource.Source = "/Maps/cleanup-runtime-hostile.yml"; hostileSource.FromContent = true;
            var hostile = e.SpawnEntity("MobCarp", new EntityCoordinates(hostileGrid, new Vector2(.5f, .5f)));
            Assert.That(e.GetComponent<TransformComponent>(hostile).GridUid, Is.EqualTo(hostileGrid));
            var job = Ready(cleanup, e, "grids");
            Assert.That(job.Targets.Single(t => t.Uid == victim).State, Does.StartWith("READY"));
            foreach (var uid in new[] { ship, postAlpha, explicitKeep }) Assert.That(job.Targets.Single(t => t.Uid == uid).State, Does.StartWith("KEEP"));
            Assert.That(job.Targets.Single(t => t.Uid == unknown).State, Does.StartWith("BLOCKED"));
            Assert.That(job.Targets.Single(t => t.Uid == hostileGrid).State, Does.Contain("hostile_NPC_without_safe_faction_destination"));
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(e.EntityExists(victim), Is.False);
            foreach (var uid in new[] { ship, postAlpha, explicitKeep, unknown, testMap.MapUid, hostileGrid, hostile }) Assert.That(e.EntityExists(uid), Is.True);
            Assert.That(job.Targets.Single(t => t.Uid == victim).Retirement, Is.Not.Null);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PausedPhysicsCanBeUndoneAndSnapshotExpiryIsEnforced()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>(); var maps = e.System<MapSystem>();
            var map = maps.CreateMap(out var id); var item = e.SpawnEntity("Screwdriver", new EntityCoordinates(map, Vector2.Zero));
            var physics = e.System<PhysicsSystem>(); var body = e.GetComponent<PhysicsComponent>(item);
            physics.SetLinearVelocity(item, Vector2.Zero, body: body); physics.SetAngularVelocity(item, 0, body: body);
            physics.SetAwake((item, body), true); maps.SetPaused(id, true);
            var job = Ready(cleanup, e, "sleep-paused");
            Assert.That(job.Targets.Any(t => t.Uid == item), Is.True, cleanup.Status(job));
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(body.Awake, Is.False); Assert.That(e.EntityExists(item), Is.True);
            var unrelatedGrid = maps.CreateGridEntity(id).Owner;
            cleanup.Execute(null, ["keep", e.GetNetEntity(unrelatedGrid).ToString()]);
            cleanup.Execute(null, ["undo", job.Id]); Drive(cleanup, job, e);
            Assert.That(body.Awake, Is.True); Assert.That(job.Restored, Is.EqualTo(1));
            var stale = Ready(cleanup, e, "space");
            stale.PreparedAt -= TimeSpan.FromMinutes(6);
            Assert.Throws<InvalidOperationException>(() => cleanup.Apply(stale));
            Assert.That(e.EntityExists(item), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ParkingNeverFabricatesProvenanceAndAnOfflineOwnerIsNotAnOrphan()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        var testMap = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>();
            var grid = testMap.Grid.Owner;
            e.EnsureComponent<Content.Server.Shuttles.Components.ShuttleComponent>(grid);
            e.EnsureComponent<ShipOwnershipComponent>(grid).OwnerUserId = new NetUserId(Guid.NewGuid());
            var orphan = e.System<MapSystem>().CreateGridEntity(testMap.MapId).Owner;
            e.EnsureComponent<Content.Server.Shuttles.Components.ShuttleComponent>(orphan);
            e.EnsureComponent<ShipOwnershipComponent>(orphan);
            var claimed = e.System<MapSystem>().CreateGridEntity(testMap.MapId).Owner;
            e.EnsureComponent<Content.Server.Shuttles.Components.ShuttleComponent>(claimed);
            var lateOwner = e.EnsureComponent<ShipOwnershipComponent>(claimed);
            var ambiguous = e.System<MapSystem>().CreateGridEntity(testMap.MapId).Owner;
            e.EnsureComponent<Content.Server.Shuttles.Components.ShuttleComponent>(ambiguous);
            e.EnsureComponent<ShipOwnershipComponent>(ambiguous).IsOwnerOnline = true;
            var job = Ready(cleanup, e, "park-ships");
            var target = job.Targets.Single(t => t.Uid == grid);
            Assert.That(target.Owner, Is.Not.EqualTo(Guid.Empty));
            Assert.That(target.DeleteOrphan, Is.False);
            Assert.That(target.State, Does.StartWith("BLOCKED"));
            Assert.That(job.Targets.Single(t => t.Uid == ambiguous).State, Does.StartWith("BLOCKED"));
            Assert.That(job.Targets.Single(t => t.Uid == claimed).DeleteOrphan, Is.True);
            lateOwner.OwnerUserId = new NetUserId(Guid.NewGuid());
            Assert.That(e.HasComponent<ParkingShuttleComponent>(grid), Is.False);
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(e.EntityExists(ambiguous) && e.EntityExists(claimed), Is.True);
            Assert.That(e.GetComponent<ShipOwnershipComponent>(claimed).OwnerUserId.UserId, Is.Not.EqualTo(Guid.Empty));
            Assert.That(e.EntityExists(grid), Is.True);
            Assert.That(e.HasComponent<ParkingShuttleComponent>(grid), Is.False);
            Assert.That(e.EntityExists(orphan), Is.False, "A ship without a recorded owner can be retired without manufacturing parking data.");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AgedCleanupUsesTheNativeQueueAndHonoursDueTimeAndImmunity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, DummyTicker = false });
        EntityUid due = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan; var cleanup = e.System<AdminCleanupSystem>();
            var map = e.System<MapSystem>().CreateMap(out _, runMapInit: true);
            var coordinates = new EntityCoordinates(map, Vector2.Zero);
            var now = pair.Server.ResolveDependency<Robust.Shared.Timing.IGameTiming>().CurTime;
            // An ordinary portable item is no longer governed by the short space-debris timer.
            due = e.SpawnEntity(null, coordinates);
            var age = e.EnsureComponent<AgeCleanupComponent>(due);
            age.Kind = AgeCleanupKind.SpaceDebris; age.Since = now - TimeSpan.FromMinutes(20); age.Due = now - TimeSpan.FromSeconds(1);
            var future = e.SpawnEntity(null, coordinates);
            var futureAge = e.EnsureComponent<AgeCleanupComponent>(future);
            futureAge.Kind = AgeCleanupKind.SpaceDebris; futureAge.Due = now + TimeSpan.FromHours(1);
            var immune = e.SpawnEntity(null, coordinates);
            var immuneAge = e.EnsureComponent<AgeCleanupComponent>(immune);
            immuneAge.Kind = AgeCleanupKind.SpaceDebris; immuneAge.Due = now - TimeSpan.FromSeconds(1);
            e.EnsureComponent<Content.Server._Mono.Cleanup.CleanupImmuneComponent>(immune);
            var job = Ready(cleanup, e, "aged");
            Assert.That(job.Targets.Any(t => t.Uid == due), Is.True, cleanup.Status(job));
            Assert.That(job.Targets.Any(t => t.Uid == future || t.Uid == immune), Is.False);
            cleanup.Apply(job); Drive(cleanup, job, e);
            Assert.That(e.IsQueuedForDeletion(due), Is.True);
            Assert.That(job.Targets.Single(t => t.Uid == due).QueuedForDeletion, Is.True);
            Assert.That(job.Deleted, Is.Zero, "A queued native deletion must not be reported as already deleted.");
            Assert.That(e.EntityExists(future), Is.True); Assert.That(e.EntityExists(immune), Is.True);
        });
        await pair.RunTicksSync(2);
        await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.EntityExists(due), Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NonAdministratorsAndDeadminnedSessionsCannotUseCleanup()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server; var admins = server.ResolveDependency<IAdminManager>();
        var configuration = server.ResolveDependency<IConfigurationManager>();
        var cleanup = server.EntMan.System<AdminCleanupSystem>();
        await server.WaitPost(() => { configuration.SetCVar(CCVars.ConsoleLoginLocal, false); admins.ReloadAdmin(pair.Player!); });
        await PoolManager.WaitUntil(server, () => !cleanup.CanUse(pair.Player));
        await server.WaitAssertion(() => Assert.Throws<InvalidOperationException>(() => cleanup.Execute(pair.Player, ["preview", "space"])));
        await server.ResolveDependency<IServerDbManager>().AddAdminAsync(new Admin { UserId = pair.Player!.UserId.UserId, Flags = new() { new AdminFlag { Flag = "SERVER" } } });
        await server.WaitPost(() => admins.ReloadAdmin(pair.Player!));
        await PoolManager.WaitUntil(server, () => cleanup.CanUse(pair.Player));
        await server.WaitAssertion(() =>
        {
            Assert.That(cleanup.CanUse(pair.Player), Is.True);
            admins.DeAdmin(pair.Player!);
            Assert.That(cleanup.CanUse(pair.Player), Is.False);
            Assert.Throws<InvalidOperationException>(() => cleanup.Execute(pair.Player, ["destinations"]));
            Assert.That(cleanup.CanUse(null), Is.True, "The local server console remains available.");
        });
        await pair.CleanReturnAsync();
    }
}
