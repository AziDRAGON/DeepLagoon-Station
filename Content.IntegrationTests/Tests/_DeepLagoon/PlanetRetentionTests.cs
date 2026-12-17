using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.Voyages;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Shared._DeepLagoon.Voyages;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PlanetRetentionTests : InteractionTest
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private SectorExpeditionSystem Sectors => SEntMan.System<SectorExpeditionSystem>();
    private object Field(string name) => typeof(SectorExpeditionSystem).GetField(name, Flags)!.GetValue(Sectors)!;
    private static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Flags)!.SetValue(obj, value);
    private object Call(string name, params object[] args) => typeof(SectorExpeditionSystem).GetMethod(name, Flags)!.Invoke(Sectors, args)!;
    private sealed record Surface(EntityUid Map, EntityUid Grid, (string, int) Key, object Trip);

    private Surface Register(bool local)
    {
        var map = MapSystem.CreateMap(out var id);
        var grid = MapSystem.CreateGridEntity(id);
        MapSystem.SetTile(grid, Vector2i.Zero, new Tile(TileMan[Plating].TileId));
        MapSystem.SetTile(grid, new Vector2i(1, 0), new Tile(TileMan[Plating].TileId));
        SEntMan.EnsureComponent<ShuttleComponent>(MapData.Grid);
        var data = SEntMan.EnsureComponent<SalvageExpeditionDataComponent>(MapData.Grid);
        data.ActiveMission = 1; data.Enabled = true;
        var mission = SEntMan.AddComponent<SalvageExpeditionComponent>(map);
        mission.Station = MapData.Grid; mission.Stage = ExpeditionStage.Running;
        mission.MissionParams = new SalvageMissionParams { Index = 1, MissionType = SalvageMissionType.Elimination };
        mission.ReturnLocations[MapData.Grid] = (MapData.GridCoords, Angle.Zero);
        var sector = local ? VoyageRouteModel.Home : "echo";
        var trip = Activator.CreateInstance(typeof(SectorExpeditionSystem).GetNestedType("Trip", Flags)!, true)!;
        Set(trip, "Id", Guid.NewGuid()); Set(trip, "Cycle", Guid.NewGuid()); Set(trip, "User", ServerSession.UserId.UserId);
        Set(trip, "Sector", sector); Set(trip, "LocalPlanet", local); Set(trip, "Planet", 0); Set(trip, "Ship", MapData.Grid.Owner);
        Set(trip, "HomeMap", MapData.MapUid); Set(trip, "Home", MapData.GridCoords);
        Set(trip, "Phase", Enum.Parse(typeof(SectorExpeditionSystem).GetNestedType("Phase", Flags)!, "Planet"));
        ((IDictionary)Field("_trips")).Add(MapData.Grid.Owner, trip);
        SEntMan.EnsureComponent<SectorExpeditionShipComponent>(MapData.Grid);
        SEntMan.EventBus.RaiseLocalEvent(MapData.Grid, new SectorPlanetGeneratedEvent(MapData.Grid, map, 0));
        Sectors.SectorGenerationResult(MapData.Grid, true);
        return new(map, grid, (local ? VoyageRouteModel.Home + "/" + MapData.MapUid : sector, 0), trip);
    }

    private void Cleanup(Surface surface)
    {
        ((IDictionary)Field("_trips")).Remove(MapData.Grid.Owner);
        Sectors.ForgetRetainedPlanet(surface.Map);
        ((HashSet<(string, int)>)Field("_createdPlanets")).Remove(surface.Key);
        ((IDictionary)Field("_completions")).Remove(surface.Map);
        if (!SEntMan.Deleted(surface.Map)) SEntMan.DeleteEntity(surface.Map);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LastDepartureAndIdleOrbitCleanupPreserveLootDestructionAndTerrain(bool local)
    {
        await Server.WaitAssertion(() =>
        {
            var surface = Register(local);
            var loot = SEntMan.SpawnEntity("Crowbar", new EntityCoordinates(surface.Grid, new Vector2(.5f)));
            SEntMan.System<MetaDataSystem>().SetEntityName(loot, "Already modified loot");
            var wall = SEntMan.SpawnEntity("WallShuttle", new EntityCoordinates(surface.Grid, new Vector2(1.5f, .5f)));
            SEntMan.DeleteEntity(wall);
            MapSystem.SetTile(surface.Grid, SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(surface.Grid), new Vector2i(1, 0), Tile.Empty);
            var departure = new FTLStartedEvent(MapData.Grid, MapData.GridCoords, surface.Map, Matrix3x2.Identity, Angle.Zero);
            SEntMan.EventBus.RaiseLocalEvent(MapData.Grid, ref departure, true);
            Assert.That(SEntMan.GetComponent<SalvageExpeditionDataComponent>(MapData.Grid).Claimed, Is.False,
                "A preserved surface must not keep the departing ship locked to its old native mission");
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(surface.Map).EntityPaused, Is.True);
            ((IDictionary)Field("_trips")).Clear();
            var orbitMap = MapSystem.CreateMap(out _);
            var orbit = Activator.CreateInstance(typeof(SectorExpeditionSystem).GetNestedType("Orbit", Flags)!, true)!;
            Set(orbit, "Map", orbitMap); Set(orbit, "Sector", surface.Key.Item1);
            ((IDictionary)Field("_orbits")).Add(surface.Key.Item1, orbit);
            Call("UnloadEmptyOrbits");
            Assert.That(((IDictionary)Field("_orbits")).Contains(surface.Key.Item1), Is.False);
            Assert.That(SEntMan.System<StagedMapDeletionSystem>().IsPending(surface.Map), Is.False);
            Assert.That(((Dictionary<(string, int), EntityUid>)Field("_planetMaps"))[surface.Key], Is.EqualTo(surface.Map));
            Assert.That(Call("CanJoinPlanet", surface.Map), Is.True);
            Call("WakeSectorPlanet", surface.Map);
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(loot).EntityName, Is.EqualTo("Already modified loot"));
            Assert.That(SEntMan.Deleted(wall), Is.True);
            Assert.That(MapSystem.GetTileRef(surface.Grid, SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(surface.Grid), new Vector2i(1, 0)).Tile.IsEmpty, Is.True);
            Cleanup(surface);
        });
    }

    [Test]
    public async Task APlayerLeftOnTheSurfaceIsNotFrozenAndTheEmptyMapPausesLater()
    {
        Surface surface = null!;
        await Server.WaitAssertion(() =>
        {
            surface = Register(true);
            SEntMan.RemoveComponent<Content.Shared.Ghost.GhostComponent>(SPlayer);
            Transform.SetCoordinates(SPlayer, new EntityCoordinates(surface.Grid, new Vector2(.5f)));
            Assert.That(Sectors.RetainSectorPlanet(surface.Map), Is.True);
            Sectors.PauseEmptySectorPlanet(surface.Map);
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(surface.Map).EntityPaused, Is.False);
            Transform.SetCoordinates(SPlayer, MapData.GridCoords);
        });
        await RunTicks(80);
        await Task.Delay(1100); // Idle checks are deliberately throttled by wall time, not simulation ticks.
        await Server.WaitAssertion(() =>
        {
            Sectors.PauseEmptySectorPlanet(surface.Map);
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(surface.Map).EntityPaused, Is.True);
            Transform.SetCoordinates(SPlayer, new EntityCoordinates(surface.Grid, new Vector2(.5f)));
            Call("WakeOccupiedPlanets");
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(surface.Map).EntityPaused, Is.False,
                "Reconnecting or teleporting onto a paused planet must wake its existing state");
            Transform.SetCoordinates(SPlayer, MapData.GridCoords);
            Cleanup(surface);
        });
    }

    [Test]
    public async Task IdleClocksAdvancePastTheFirstReadyPlanetAndOldestWins()
    {
        await Server.WaitAssertion(() =>
        {
            var maps = (Dictionary<(string, int), EntityUid>)Field("_planetMaps");
            var retained = (HashSet<EntityUid>)Field("_retainedPlanets");
            var idle = (Dictionary<EntityUid, TimeSpan>)Field("_planetIdleSince");
            var origins = (Dictionary<EntityUid, Vector2>)Field("_landingOrigins");
            var added = new List<EntityUid>();
            for (var i = 0; i < 5; i++)
            {
                var map = MapSystem.CreateMap(out var id);
                var mission = SEntMan.AddComponent<SalvageExpeditionComponent>(map);
                mission.MissionParams = new SalvageMissionParams { Index = 1, MissionType = SalvageMissionType.Elimination };
                mission.Stage = ExpeditionStage.Running;
                maps[("test-fairness", i)] = map;
                retained.Add(map);
                origins[map] = Vector2.Zero;
                MapSystem.SetPaused(id, true);
                added.Add(map);
            }
            idle[added[0]] = TimeSpan.FromMinutes(-1);
            idle[added[2]] = TimeSpan.FromMinutes(-2);
            Call("QueueIdlePlanetSnapshots");
            var work = Field("_planetCapture");
            Assert.That(work.GetType().GetField("Map", Flags)!.GetValue(work), Is.EqualTo(added[2]));
            Assert.That(idle.Keys, Is.SupersetOf(added));
            idle.Remove(added[4]);
            Call("QueueIdlePlanetSnapshots");
            Assert.That(idle.ContainsKey(added[4]), Is.True);
            Assert.That(Field("_planetCapture"), Is.SameAs(work));
            Call("FinishPlanetCapture", false);
            foreach (var map in added)
            {
                Sectors.ForgetRetainedPlanet(map);
                SEntMan.DeleteEntity(map);
            }
        });
    }

    [Test]
    public async Task RepeatedFailedVisitsDoNotFillTheCrewLimitAndMissingMapsCannotRegenerateLoot()
    {
        await Server.WaitAssertion(() =>
        {
            var surface = Register(true);
            ((IDictionary)Field("_trips")).Clear();
            ((HashSet<EntityUid>)Field("_finishedPlanets")).Add(surface.Map);
            var visits = (IList)((IDictionary)Field("_visits"))[surface.Map]!;
            var type = visits[0]!.GetType(); visits.Clear();
            for (var i = 0; i < 100; i++)
            {
                visits.Add(Activator.CreateInstance(type, new object[] { Guid.NewGuid(), Guid.NewGuid(), VoyageRouteModel.Home, 0,
                    ServerSession.UserId.UserId, 0, 0, Guid.Empty, MapData.Grid.Owner, true, surface.Key.Item1, true, false })!);
                Assert.That(Call("CanJoinPlanet", surface.Map), Is.True);
            }
            Assert.That(visits.Count, Is.LessThanOrEqualTo(1));
            SEntMan.DeleteEntity(surface.Map);
            Assert.That(((HashSet<(string, int)>)Field("_createdPlanets")).Contains(surface.Key), Is.True);
            Assert.That(Call("SavedPlanetAvailable", surface.Key), Is.False);
            var view = new SectorPlanetView(0, "Planet", "PlanetTypeHabitable", 0, 0, 2, true, false, 0, false);
            Assert.That(Call("PlanetBlockReason", MapData.Grid.Owner, surface.Trip, view).ToString(), Does.Contain("Повторная генерация заблокирована"));
            Cleanup(surface);
        });
    }
}
