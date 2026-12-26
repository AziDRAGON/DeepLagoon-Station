using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Content.Server._DeepLagoon.Performance;
using Content.Server._NF.Bank;
using Content.Server._NF.Shipyard.Systems;
using Content.Server.Mind;
using Content.Server.Salvage.Expeditions;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Server.StationEvents.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
namespace Content.IntegrationTests.Tests._DeepLagoon;

#pragma warning disable RA0002 // Simulate legacy admission after retirement was queued.
[TestFixture, NonParallelizable]
public sealed class SafeMapRetirementTests
{
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task OnlyCommittedSaleOnItsPrivateMapReleasesOwnership(bool committed, bool onPrivateMap)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id, runMapInit: false);
            var grid = maps.CreateGridEntity(onPrivateMap ? id : home.MapId).Owner;
            em.AddComponent<ShipOwnershipComponent>(grid);
            var sale = typeof(ShipyardSystem).GetNestedType("CrashSale", BindingFlags.NonPublic)!;
            var work = Activator.CreateInstance(sale, grid, home.GridCoords, Guid.NewGuid())!;
            sale.GetField("Map")!.SetValue(work, map);
            sale.GetField("Committed")!.SetValue(work, committed);
            typeof(ShipyardSystem).GetMethod("RetireSaleMap", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(em.System<ShipyardSystem>(), new[] { work });
            Assert.That(em.HasComponent<ShipOwnershipComponent>(grid), Is.EqualTo(!committed || !onPrivateMap));
            var removal = em.System<StagedMapDeletionSystem>();
            Assert.That(removal.IsPending(map), Is.True);
            for (var i = 0; i < 10; i++) removal.Update(0);
            Assert.That(em.EntityExists(grid), Is.EqualTo(!committed || !onPrivateMap));
            Assert.That(em.EntityExists(map), Is.EqualTo(!committed && onPrivateMap));
            if (em.EntityExists(map)) em.DeleteEntity(map);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DeferredPrivateMapKeepsDevicesPausedAndDropsOnlyOneShots()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id, runMapInit: false);
            var grid = maps.CreateGridEntity(id).Owner;
            em.AddComponent<ShipOwnershipComponent>(grid);
            var removal = em.System<StagedMapDeletionSystem>();
            removal.Queue(map);
            Assert.That(removal.PendingMapChildren(), Is.EqualTo(1));
            removal.Update(0);
            Assert.That(removal.DeferredCount, Is.EqualTo(1));
            Assert.That(removal.PendingMapChildren(), Is.Zero, "A protected ship must not block automatic dungeons.");
            Assert.That(em.GetComponent<MapComponent>(map).MapPaused, Is.True);
            Assert.That(em.IsPaused(grid), Is.True);
            var audio = em.System<Robust.Server.Audio.AudioSystem>();
            var path = new Robust.Shared.Audio.SoundPathSpecifier("/Audio/Misc/notice1.ogg");
            var once = audio.PlayPvs(path, grid)!.Value.Entity;
            var loop = audio.PlayPvs(path, grid, Robust.Shared.Audio.AudioParams.Default.WithLoop(true))!.Value.Entity;
            Assert.That(em.IsQueuedForDeletion(once), Is.True);
            Assert.That(em.IsQueuedForDeletion(loop), Is.False);
            Assert.That(em.EntityExists(grid), Is.True);
            em.DeleteEntity(map);
            removal.Update(0);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task IndividualCharacterCannotBypassProtectionAndOrdinaryContainerRetiresAtomically()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan;
            var character=em.SpawnEntity("MobHuman",home.GridCoords);
            em.AddComponent<BankCharacterComponent>(character).User=Guid.NewGuid();
            var discarded=em.SpawnEntity(null,home.GridCoords);
            var contents=em.SpawnEntity(null,new EntityCoordinates(discarded,Vector2.Zero));
            var deletion=em.System<StagedMapDeletionSystem>();
            deletion.Queue(character);
            deletion.Queue(discarded);
            deletion.Queue(contents); // Already covered by the retiring parent.
            Assert.That(deletion.PendingCount,Is.EqualTo(2));
            for(var i=0;i<50;i++) deletion.Update(0);
            Assert.That(em.EntityExists(character),Is.True);
            Assert.That(em.EntityExists(discarded),Is.False);
            Assert.That(em.EntityExists(contents),Is.False);
            Assert.That(deletion.PendingCount,Is.EqualTo(1));
            Assert.That(deletion.DeferredCount,Is.EqualTo(1));
            // Withdraw this artificial direct deletion request by deleting the
            // fixture only after its preservation has been established.
            em.DeleteEntity(character);
            deletion.Update(0);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OccupiedNativeSurfaceWaitsWithoutBlockingFollowingMap(bool disconnected)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home = await pair.CreateTestMap();
        EntityUid occupied=default, following=default, body=default;
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; var maps=em.System<SharedMapSystem>();
            occupied=maps.CreateMap(out _); em.EnsureComponent<MapGridComponent>(occupied);
            following=maps.CreateMap(out _);
            body=em.SpawnEntity("MobHuman",new EntityCoordinates(occupied,Vector2.Zero));
            if(disconnected) em.AddComponent<BankCharacterComponent>(body).User=Guid.NewGuid();
            else { var minds=em.System<MindSystem>(); minds.TransferTo(minds.CreateMind(null,"Explorer"),body); }
            var deletion=em.System<StagedMapDeletionSystem>(); deletion.Queue(occupied); deletion.Queue(following);
        });
        await pair.Server.WaitRunTicks(100);
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; var deletion=em.System<StagedMapDeletionSystem>();
            Assert.That(em.EntityExists(occupied),Is.True); Assert.That(em.EntityExists(body),Is.True);
            Assert.That(em.EntityExists(following),Is.False); Assert.That(deletion.PendingCount,Is.EqualTo(1));
            Assert.That(deletion.DeferredCount,Is.EqualTo(1));
            Assert.That(em.GetComponent<MetaDataComponent>(occupied).EntityPaused,Is.False);
            em.System<SharedTransformSystem>().SetCoordinates(body,new EntityCoordinates(home.MapUid,Vector2.Zero));
        });
        await pair.Server.WaitRunTicks(100);
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; var deletion=em.System<StagedMapDeletionSystem>();
            Assert.That(em.EntityExists(occupied),Is.False); Assert.That(em.EntityExists(body),Is.True);
            Assert.That(deletion.PendingCount,Is.Zero); Assert.That(deletion.DeferredCount,Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task IncomingFlightAndEmptyOwnedShipProtectRetiringSurface(bool ownedShip)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home=await pair.CreateTestMap(); EntityUid surface=default, ship=default;
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; var maps=em.System<SharedMapSystem>(); surface=maps.CreateMap(out var id);
            em.EnsureComponent<MapGridComponent>(surface);
            ship=maps.CreateGridEntity(ownedShip?id:home.MapId).Owner;
            if(ownedShip) em.AddComponent<ShipOwnershipComponent>(ship);
            else { var flight=em.AddComponent<FTLComponent>(ship); flight.State=FTLState.Travelling; flight.TargetCoordinates=new EntityCoordinates(surface,Vector2.Zero); }
            em.System<StagedMapDeletionSystem>().Queue(surface);
        });
        await pair.Server.WaitRunTicks(50);
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; Assert.That(em.EntityExists(surface),Is.True); Assert.That(em.EntityExists(ship),Is.True);
            if(ownedShip) em.System<SharedTransformSystem>().SetCoordinates(ship,new EntityCoordinates(home.MapUid,Vector2.Zero));
            else em.RemoveComponent<FTLComponent>(ship);
        });
        await pair.Server.WaitRunTicks(100);
        await pair.Server.WaitAssertion(() => { Assert.That(pair.Server.EntMan.EntityExists(surface),Is.False); Assert.That(pair.Server.EntMan.EntityExists(ship),Is.True); });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LinkedCycleCannotDeleteExternalOwnedShipAndEmptyRetiredOwnedRootStillDrains()
    {
        await using var pair=await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home=await pair.CreateTestMap(); EntityUid master=default, external=default, retired=default;
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; var maps=em.System<SharedMapSystem>();
            master=maps.CreateGridEntity(home.MapId).Owner; external=maps.CreateGridEntity(home.MapId).Owner; retired=maps.CreateGridEntity(home.MapId).Owner;
            em.AddComponent<ShipOwnershipComponent>(external); em.AddComponent<ShipOwnershipComponent>(retired);
            em.AddComponent<LinkedLifecycleGridParentComponent>(master).LinkedEntities.Add(external);
            em.AddComponent<LinkedLifecycleGridParentComponent>(external).LinkedEntities.Add(master);
            var deletion=em.System<StagedMapDeletionSystem>(); deletion.Queue(master); deletion.Queue(retired);
        });
        await pair.Server.WaitRunTicks(60);
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; Assert.That(em.EntityExists(master),Is.True); Assert.That(em.EntityExists(external),Is.True);
            Assert.That(em.EntityExists(retired),Is.False);
            em.GetComponent<LinkedLifecycleGridParentComponent>(master).LinkedEntities.Clear();
            em.GetComponent<LinkedLifecycleGridParentComponent>(external).LinkedEntities.Clear();
        });
        await pair.Server.WaitRunTicks(60);
        await pair.Server.WaitAssertion(() => { Assert.That(pair.Server.EntMan.EntityExists(master),Is.False); Assert.That(pair.Server.EntMan.EntityExists(external),Is.True); });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PlayerArrivingInsideDeletionCallbackIsProtectedBeforeNextBranch(bool expiredDispatch)
    {
        await using var pair=await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true });
        var home=await pair.CreateTestMap(); EntityUid surface=default, arrived=default;
        await pair.Server.WaitAssertion(() =>
        {
            var em=pair.Server.EntMan; surface=em.System<SharedMapSystem>().CreateMap(out _);
            SalvageExpeditionComponent mission=null;
            if(expiredDispatch)
            {
                mission=em.AddComponent<SalvageExpeditionComponent>(surface);
                mission.MissionParams=new SalvageMissionParams { Index=1, MissionType=SalvageMissionType.Elimination };
                mission.Stage=ExpeditionStage.Added;
                mission.DispatchExpiresAt=pair.Server.ResolveDependency<Robust.Shared.Timing.IGameTiming>().CurTime-TimeSpan.FromSeconds(1);
                em.AddComponent<FTLDestinationComponent>(surface);
            }
            for(int i=0;i<256;i++) em.SpawnEntity(null,new EntityCoordinates(surface,Vector2.Zero));
            void Deleted(Entity<MetaDataComponent> entity)
            {
                if(arrived.IsValid() || entity.Owner==surface) return;
                arrived=em.SpawnEntity("MobHuman",home.GridCoords);
                em.System<SharedTransformSystem>().SetCoordinates(arrived,new EntityCoordinates(surface,Vector2.Zero));
                if(mission!=null) mission.DispatchExpiresAt=null;
                em.AddComponent<BankCharacterComponent>(arrived).User=Guid.NewGuid();
            }
            em.EntityDeleted+=Deleted;
            try
            {
                var deletion=em.System<StagedMapDeletionSystem>(); deletion.Queue(surface);
                for(int i=0;i<50;i++) deletion.Update(0);
                Assert.That(arrived.IsValid(),Is.True); Assert.That(em.EntityExists(arrived),Is.True); Assert.That(em.EntityExists(surface),Is.True);
                Assert.That(deletion.DeferredCount,Is.EqualTo(1));
                Assert.That(deletion.IsPending(surface),Is.True,"A partly deleted dispatch must remain fenced off after arrival.");
                if(mission!=null) Assert.That(em.GetComponent<FTLDestinationComponent>(surface).Enabled,Is.False);
            }
            finally { em.EntityDeleted-=Deleted; }
            em.System<SharedTransformSystem>().SetCoordinates(arrived,new EntityCoordinates(home.MapUid,Vector2.Zero));
        });
        await pair.Server.WaitRunTicks(150);
        await pair.Server.WaitAssertion(() => { Assert.That(pair.Server.EntMan.EntityExists(surface),Is.False); Assert.That(pair.Server.EntMan.EntityExists(arrived),Is.True); });
        await pair.CleanReturnAsync();
    }
}
