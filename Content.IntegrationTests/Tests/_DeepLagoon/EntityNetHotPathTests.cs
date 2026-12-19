#nullable enable annotations

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using System.Text.Json;
using Content.Server._DeepLagoon.Ahelp;
using Content.Server._Mono.Radar;
using Content.Shared._Mono.Radar;
using Content.Shared.Shuttles.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Spawners;
using Robust.Shared.Physics.Components;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class EntityNetHotPathTests
{
    [Test]
    public async Task FailedRadarSendReleasesEveryReportBufferBeforeTheNextRecipient()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=true, Destructive=true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var session = pair.Server.PlayerMan.Sessions.Single();
            var actor = em.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(session, actor);
            var console = em.SpawnEntity("ComputerRadar", map.GridCoords);
            em.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(console);
            em.System<SharedUserInterfaceSystem>().OpenUi(console, Content.Shared.Shuttles.BUIStates.RadarConsoleUiKey.Key, actor);
            var projectile = em.SpawnEntity("20mmBullet", new EntityCoordinates(map.MapUid, Vector2.One));
            em.RemoveComponent<TimedDespawnComponent>(projectile);
            var radar = em.System<RadarBlipSystem>();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var networkField = typeof(RadarBlipSystem).GetField("_net", flags)!;
            var network = networkField.GetValue(radar);
            var send = typeof(RadarBlipSystem).GetMethod("SendReport", flags)!;
            try
            {
                networkField.SetValue(radar, null);
                var failure = Assert.Throws<TargetInvocationException>(() => send.Invoke(radar, [em.GetNetEntity(console), session, true]));
                Assert.That(failure!.InnerException, Is.TypeOf<NullReferenceException>());
            }
            finally { networkField.SetValue(radar, network); }
            foreach (var name in new[] { "_tempBlipsCache", "_tempMissileCache", "_tempHitscansCache", "_tempSourcesCache",
                         "_tempSourcePositions", "_reportGridPoses", "_tempPaletteCache", "_paletteIndex" })
            {
                var collection = (System.Collections.ICollection)typeof(RadarBlipSystem).GetField(name, flags)!.GetValue(radar)!;
                Assert.That(collection.Count, Is.Zero, name + " retained a failed report.");
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RadarMapIndexMatchesGlobalReportsAndMeasuresForeignMapScaling()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true, InLobby=true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var radar = em.System<RadarBlipSystem>();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var assemble = typeof(RadarBlipSystem).GetMethod("AssembleBlipsReport", flags)!;
            var useIndex = typeof(RadarBlipSystem).GetField("IndexBlipsByMap", flags)!;
            var contacts = (List<BlipNetData>)typeof(RadarBlipSystem).GetField("_tempBlipsCache", flags)!.GetValue(radar)!;
            var console = em.SpawnEntity("ComputerRadar", new EntityCoordinates(map.MapUid, Vector2.Zero));
            var config = em.GetComponent<RadarConsoleComponent>(console);
            var observer = em.SpawnEntity("MobObserver", map.GridCoords);
            object?[] parameters = [console, observer, new List<EntityUid> { console }, config];
            for (var m = 0; m < 13; m++)
            {
                var targetMap = m == 0 ? map.MapUid : maps.CreateMap();
                for (var i = 0; i < (m == 0 ? 32 : 256); i++)
                {
                    var uid = em.SpawnEntity(null, new EntityCoordinates(targetMap, new Vector2(i % 16, i / 16)));
                    em.EnsureComponent<PhysicsComponent>(uid);
                    em.EnsureComponent<RadarBlipComponent>(uid).MaxDistance = 10000;
                }
            }
            void Read()
            {
                contacts.Clear();
                assemble.Invoke(radar, parameters);
            }
            useIndex.SetValue(radar, false);
            Read();
            var expected = contacts.ToArray();
            useIndex.SetValue(radar, true);
            Read();
            Assert.That(contacts, Is.EquivalentTo(expected), "Indexing must preserve full contact data, not only count.");
            var samples = new List<object>();
            // Alternating order reduces warm-up/order bias. No timing threshold
            // is asserted: this records evidence, not a fragile CI speed test.
            for (var round = 0; round < 8; round++)
            foreach (var indexed in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                useIndex.SetValue(radar, indexed);
                for (var i = 0; i < 16; i++) Read();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < 128; i++) Read();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                samples.Add(new { round, indexed, reports = 128, elapsedMs = elapsed,
                    allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated, contacts = contacts.Count });
                Assert.That(contacts, Is.EquivalentTo(expected));
            }
            useIndex.SetValue(radar, true);
            File.WriteAllText(Path.Combine(TestContext.CurrentContext.WorkDirectory, "radar-map-index-samples.json"), JsonSerializer.Serialize(samples));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RadarMembershipFollowsMapAndComponentChangesWithoutWaitingForATick()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true, InLobby=true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<SharedTransformSystem>();
            var radar = em.System<RadarBlipSystem>();
            var other = maps.CreateMap(out var otherId);
            var console = em.SpawnEntity("ComputerRadar", new EntityCoordinates(map.MapUid, Vector2.Zero));
            var observer = em.SpawnEntity("MobObserver", map.GridCoords);
            transforms.SetCoordinates(console, new EntityCoordinates(map.MapUid, Vector2.Zero));
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var assemble = typeof(RadarBlipSystem).GetMethod("AssembleBlipsReport", flags)!;
            var contacts = (List<BlipNetData>)typeof(RadarBlipSystem).GetField("_tempBlipsCache", flags)!.GetValue(radar)!;
            var config = em.GetComponent<RadarConsoleComponent>(console);
            // Actual projectiles intentionally detach from their grid during startup.
            // Use a grid-attached contact here to exercise recursive map changes.
            var projectile = em.SpawnEntity(null, map.GridCoords);
            em.EnsureComponent<PhysicsComponent>(projectile);
            var blip = em.EnsureComponent<RadarBlipComponent>(projectile);
            transforms.SetCoordinates(projectile, map.GridCoords);
            blip.RequireNoGrid = false;
            blip.MaxDistance = 10000;
            var target = em.GetNetEntity(projectile);
            bool Visible()
            {
                contacts.Clear();
                assemble.Invoke(radar, [console, observer, new List<EntityUid> { console }, config]);
                return contacts.Any(c => c.Uid == target);
            }
            // Put most contacts on another map to exercise the sparse-map index.
            for (var i = 0; i < 12; i++)
            {
                var foreign = em.SpawnEntity("20mmBullet", new EntityCoordinates(other, new Vector2(i, 0)));
                em.RemoveComponent<TimedDespawnComponent>(foreign);
            }
            Assert.That(Visible(), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(projectile).ParentUid, Is.EqualTo(map.Grid.Owner));
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(other, Vector2.Zero));
            Assert.That(em.GetComponent<TransformComponent>(projectile).MapID, Is.EqualTo(otherId));
            Assert.That(Visible(), Is.False, "Moving a whole grid must update membership of its children immediately.");
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(map.MapUid, Vector2.Zero));
            Assert.That(Visible(), Is.True);
            transforms.SetCoordinates(projectile, new EntityCoordinates(other, Vector2.Zero));
            Assert.That(Visible(), Is.False);
            transforms.SetCoordinates(projectile, new EntityCoordinates(map.MapUid, new Vector2(10, 0)));
            Assert.That(Visible(), Is.True);
            em.System<MetaDataSystem>().SetEntityPaused(projectile, true);
            Assert.That(Visible(), Is.False, "Paused contacts must remain excluded just as in the global query.");
            em.System<MetaDataSystem>().SetEntityPaused(projectile, false);
            Assert.That(Visible(), Is.True);
            blip.Enabled = false;
            Assert.That(Visible(), Is.False);
            blip.Enabled = true;
            Assert.That(Visible(), Is.True);
            em.RemoveComponent<PhysicsComponent>(projectile);
            Assert.That(Visible(), Is.False);
            em.EnsureComponent<PhysicsComponent>(projectile);
            Assert.That(Visible(), Is.True, "Physics can be added after the radar component.");
            em.RemoveComponent<RadarBlipComponent>(projectile);
            Assert.That(Visible(), Is.False);
            em.EnsureComponent<RadarBlipComponent>(projectile).MaxDistance = 10000;
            Assert.That(Visible(), Is.True);
            // The same report path must also work when the current map owns the
            // majority of contacts and the contiguous global-query fallback wins.
            transforms.SetCoordinates(console, new EntityCoordinates(other, Vector2.Zero));
            transforms.SetCoordinates(projectile, new EntityCoordinates(other, Vector2.Zero));
            Assert.That(Visible(), Is.True);
            em.DeleteEntity(projectile);
            Assert.That(Visible(), Is.False);
            var membership = (Dictionary<EntityUid, MapId>)typeof(RadarBlipSystem).GetField("_blipMaps", flags)!.GetValue(radar)!;
            Assert.That(membership.ContainsKey(projectile), Is.False, "Deleted contacts cannot retain map membership.");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AnchoredRadarContactsFollowGridTranslationAndRotationWithinTheSameTick()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true, InLobby=true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var transforms = em.System<SharedTransformSystem>();
            var radar = em.System<RadarBlipSystem>();
            var console = em.SpawnEntity("ComputerRadar", map.GridCoords);
            var observer = em.SpawnEntity("MobObserver", map.GridCoords);
            var contact = em.SpawnEntity("ComputerRadar", map.GridCoords);
            var blip = em.EnsureComponent<RadarBlipComponent>(contact);
            blip.MaxDistance = 10000;
            Assert.That(transforms.AnchorEntity(contact), Is.True);
            var local = em.GetComponent<TransformComponent>(contact).LocalPosition;
            var assemble = typeof(RadarBlipSystem).GetMethod("AssembleBlipsReport", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var contacts = (List<BlipNetData>)typeof(RadarBlipSystem).GetField("_tempBlipsCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(radar)!;
            foreach (var (position, rotation) in new[]
                     {
                         (new Vector2(100, 200), new Angle(.25)),
                         (new Vector2(-500, 300), new Angle(1.7)),
                     })
            {
                transforms.SetLocalPositionRotation(map.Grid.Owner, position, rotation);
                contacts.Clear();
                assemble.Invoke(radar, [console, observer, new List<EntityUid> { console }, em.GetComponent<RadarConsoleComponent>(console)]);
                var sample = contacts.Single(value => value.Uid == em.GetNetEntity(contact));
                var actual = transforms.GetWorldPosition(contact);
                Assert.That(Vector2.Distance(sample.Position.Position, actual), Is.LessThan(.001f));
                Assert.That(sample.Anchor, Is.Not.Null);
                Assert.That(Vector2.Distance(sample.Anchor!.Value.Position.Position, local), Is.LessThan(.001f));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RadarReportsUseFreshSourceAndProjectilePositionsWithinTheSameTick()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true, InLobby=true });
        var map=await pair.CreateTestMap();
        await pair.Server.WaitAssertion(()=>
        {
            var em=pair.Server.EntMan;
            var transforms=em.System<SharedTransformSystem>();
            var radar=em.System<RadarBlipSystem>();
            var console=em.SpawnEntity("ComputerRadar",map.GridCoords);
            var observer=em.SpawnEntity("MobObserver",map.GridCoords);
            var config=em.GetComponent<RadarConsoleComponent>(console);
            var source=em.SpawnEntity(null,new EntityCoordinates(map.MapUid,Vector2.Zero));
            var projectile=em.SpawnEntity("20mmBullet",new EntityCoordinates(map.MapUid,new Vector2(10,20)));
            em.RemoveComponent<TimedDespawnComponent>(projectile);
            var blip=em.GetComponent<RadarBlipComponent>(projectile);
            blip.MaxDistance=100;
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var assemble=typeof(RadarBlipSystem).GetMethod("AssembleBlipsReport",flags)!;
            var contacts=(List<BlipNetData>)typeof(RadarBlipSystem).GetField("_tempBlipsCache",flags)!.GetValue(radar)!;
            BlipNetData? Read(List<EntityUid> sources)
            {
                contacts.Clear();
                assemble.Invoke(radar,[console,observer,sources,config]);
                return contacts.Cast<BlipNetData?>().FirstOrDefault(c=>c!.Value.Uid==em.GetNetEntity(projectile));
            }
            Assert.That(Read([source])!.Value.Position.Position,Is.EqualTo(new Vector2(10,20)));
            transforms.SetCoordinates(source,new EntityCoordinates(map.MapUid,new Vector2(500,500)));
            Assert.That(Read([source]),Is.Null,"Moving a source immediately changes detection; there is no cross-report cache.");
            transforms.SetCoordinates(projectile,new EntityCoordinates(map.MapUid,new Vector2(510,520)));
            Assert.That(Read([source])!.Value.Position.Position,Is.EqualTo(new Vector2(510,520)));
            var removed=em.SpawnEntity(null,map.GridCoords);
            em.DeleteEntity(removed);
            Assert.That(Read([removed,source]),Is.Not.Null,"A deleted source must not hide another live source or cause an exception.");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TeleportAvailabilityAndNearestDestinationAgreeAcrossTileChanges()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected=false, Destructive=true, InLobby=true });
        var map=await pair.CreateTestMap();
        await pair.Server.WaitAssertion(()=>
        {
            var em=pair.Server.EntMan;
            var maps=em.System<SharedMapSystem>();
            var system=em.System<AhelpTeleportSystem>();
            var select=typeof(AhelpTeleportSystem).GetMethod("TryCoordinates",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var tile=maps.GetAllTiles(map.Grid.Owner,map.Grid.Comp).First(t=>!t.Tile.IsEmpty).Tile;
            var oldTiles=maps.GetAllTiles(map.Grid.Owner,map.Grid.Comp).ToArray();
            // Keep a floor throughout the edit: deleting the final tile schedules the grid for deletion.
            maps.SetTile(map.Grid.Owner,map.Grid.Comp,new Vector2i(250,250),tile);
            foreach(var old in oldTiles)
                maps.SetTile(map.Grid.Owner,map.Grid.Comp,old.GridIndices,Tile.Empty);
            EntityCoordinates? Read(bool nearest)
            {
                object?[] args=[map.Grid.Owner,true,null,nearest];
                return (bool)select.Invoke(system,args)! ? (EntityCoordinates)args[2]! : null;
            }
            foreach(var index in new[] {new Vector2i(2,-3),new Vector2i(-1,1)})
                maps.SetTile(map.Grid.Owner,map.Grid.Comp,index,tile);
            Assert.That(Read(false),Is.Not.Null);
            var expected=maps.GetAllTiles(map.Grid.Owner,map.Grid.Comp).Where(t=>!t.Tile.IsEmpty)
                .OrderBy(t=>t.GridIndices.X*(long)t.GridIndices.X+t.GridIndices.Y*(long)t.GridIndices.Y).First();
            Assert.That(Read(true)!.Value.Position,Is.EqualTo((expected.GridIndices+new Vector2(.5f))*map.Grid.Comp.TileSize));
            maps.SetTile(map.Grid.Owner,map.Grid.Comp,Vector2i.Zero,tile);
            Assert.That(Read(true)!.Value.Position,Is.EqualTo(new Vector2(.5f)*map.Grid.Comp.TileSize));
            foreach(var old in maps.GetAllTiles(map.Grid.Owner,map.Grid.Comp).ToArray())
                maps.SetTile(map.Grid.Owner,map.Grid.Comp,old.GridIndices,Tile.Empty);
            Assert.That(Read(false),Is.Null);
            Assert.That(Read(true),Is.Null);
        });
        await pair.CleanReturnAsync();
    }
}
