using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Shuttles.BUI;
using Content.Client.Shuttles.UI;
using Content.Server.Mind;
using Content.Server.Power.Components;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared._Mono.Ships;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Events;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using ClientPopupSystem = Content.Client.Popups.PopupSystem;

namespace Content.IntegrationTests.Tests.Shuttle;

[TestFixture]
public sealed class UndergroundExpeditionReturnTests
{
    [TestCase("return", true)]
    [TestCase("cultist-offboard", true)]
    [TestCase("occupied-origin", true)]
    [TestCase("ordinary-expedition", false)]
    [TestCase("no-origin", false)]
    [TestCase("cooldown", false)]
    [TestCase("unpowered", false)]
    [TestCase("another-map", false)]
    [TestCase("same-map", false)]
    public async Task ConsoleReturnsOnlyToRecordedOrigin(string scenario, bool shouldDepart)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var home = maps.CreateMap(out var homeId);
            var expeditionMap = maps.CreateMap(out var expeditionId);
            var expedition = entities.AddComponent<SalvageExpeditionComponent>(expeditionMap);
            expedition.DispatchedFromOutpost = scenario != "ordinary-expedition";
            var ship = maps.CreateGridEntity(expeditionId);
            var plating = new Tile(pair.Server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
            // An off-center hull catches an accidental second center-of-mass adjustment.
            maps.SetTile(ship, new Vector2i(12, 4), plating);
            var console = entities.SpawnEntity(null, new EntityCoordinates(ship, new Vector2(12.5f, 4.5f)));
            var consoleComp = entities.AddComponent<ShuttleConsoleComponent>(console);
            entities.AddComponent<FTLDriveComponent>(console);
            var origin = new EntityCoordinates(home, new Vector2(15000f, -7000f));
            var heading = new Angle(1.25);
            if (scenario != "no-origin")
                expedition.ReturnLocations[ship] = (origin, heading);
            if (scenario == "cultist-offboard")
            {
                var cultist = entities.SpawnEntity("MobBloodCultistPriest", new EntityCoordinates(expeditionMap, new Vector2(100, 100)));
                entities.System<MobStateSystem>().ChangeMobState(cultist, MobState.Critical);
            }
            if (scenario == "cooldown")
                entities.AddComponent<FTLComponent>(ship).State = FTLState.Cooldown;
            if (scenario == "unpowered")
                entities.AddComponent<ApcPowerReceiverComponent>(console).PowerDisabled = true;

            var shuttles = entities.System<ShuttleSystem>();
            shuttles.TryAddFTLDestination(homeId, true, false, false, out _);
            var targetMap = homeId;
            var target = home;
            if (scenario == "another-map")
            {
                target = maps.CreateMap(out targetMap);
                shuttles.TryAddFTLDestination(targetMap, true, false, false, out _);
            }
            else if (scenario == "same-map")
            {
                target = expeditionMap;
                targetMap = expeditionId;
            }

            // Exercise the common path used by both position and beacon requests.
            var depart = typeof(ShuttleConsoleSystem).GetMethod("ConsoleFTL", BindingFlags.Instance | BindingFlags.NonPublic)!;
            depart.Invoke(entities.System<ShuttleConsoleSystem>(), new object[]
            {
                new Entity<ShuttleConsoleComponent>(console, consoleComp),
                new EntityCoordinates(target, new Vector2(100f, 200f)), Angle.Zero, targetMap,
                EntityUid.Invalid,
            });

            if (scenario == "cooldown")
            {
                Assert.That(entities.GetComponent<FTLComponent>(ship).State, Is.EqualTo(FTLState.Cooldown));
            }
            else
            {
                Assert.That(entities.TryGetComponent<FTLComponent>(ship, out var ftl), Is.EqualTo(shouldDepart));
                if (shouldDepart)
                {
                    Assert.Multiple(() =>
                    {
                        Assert.That(ftl.State, Is.EqualTo(FTLState.Starting));
                        Assert.That(ftl.TargetCoordinates, Is.EqualTo(origin));
                        Assert.That(ftl.TargetAngle, Is.EqualTo(heading));
                        Assert.That(ftl.SafeExpeditionReturn, Is.True);
                    });

                    if (scenario == "occupied-origin")
                    {
                        var obstacle = maps.CreateGridEntity(homeId);
                        maps.SetTile(obstacle, Vector2i.Zero, plating);
                        var hullCenter = origin.Position + heading.RotateVec(new Vector2(12.5f, 4.5f));
                        entities.System<SharedTransformSystem>().SetWorldPosition(obstacle, hullCenter - new Vector2(0.5f));
                    }

                    var arrive = typeof(ShuttleSystem).GetMethod("UpdateFTLArriving", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    arrive.Invoke(shuttles, new object[]
                    {
                        new Entity<FTLComponent, ShuttleComponent>(ship, ftl, entities.GetComponent<ShuttleComponent>(ship)),
                    });
                    var transform = entities.GetComponent<TransformComponent>(ship);
                    Assert.That(transform.MapUid, Is.EqualTo(home));
                    Assert.That(entities.System<SharedTransformSystem>().GetWorldRotation(ship), Is.EqualTo(heading));
                    var position = entities.System<SharedTransformSystem>().GetWorldPosition(ship);
                    if (scenario == "occupied-origin")
                        Assert.That(Vector2.Distance(position, origin.Position), Is.InRange(1f, 2000f));
                    else
                        Assert.That(position, Is.EqualTo(origin.Position));
                }
            }
            entities.DeleteEntity(expeditionMap);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PilotConsoleExplainsDenialsAndCanFinishWithoutExpeditionConsole()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var server = pair.Server;
        var entities = server.EntMan;
        var ship = EntityUid.Invalid;
        var crew = EntityUid.Invalid;
        var console = NetEntity.Invalid;
        MapId homeId = default;
        SalvageExpeditionDataComponent data = default!;
        SalvageExpeditionComponent expedition = default!;
        await server.WaitAssertion(() =>
        {
            var maps = entities.System<SharedMapSystem>();
            var home = maps.CreateMap(out homeId);
            var planet = maps.CreateMap(out var planetId);
            var shipGrid = maps.CreateGridEntity(planetId);
            ship = shipGrid.Owner;
            var plating = new Tile(server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
            maps.SetTile(shipGrid, Vector2i.Zero, plating);
            maps.SetTile(shipGrid, new Vector2i(1, 0), plating);
            var onBoard = new EntityCoordinates(ship, new Vector2(.5f, .5f));
            var onPlanet = new EntityCoordinates(planet, new Vector2(100, 100));

            var dispatchStation = entities.SpawnEntity(null, MapCoordinates.Nullspace);
            data = entities.AddComponent<SalvageExpeditionDataComponent>(dispatchStation);
            data.ActiveMission = 1;
            data.CanFinish = true;
            expedition = entities.AddComponent<SalvageExpeditionComponent>(planet);
            expedition.Station = dispatchStation;
            expedition.MissionParams = new SalvageMissionParams { Index = 1, MissionType = SalvageMissionType.Elimination };
            expedition.DispatchedFromOutpost = true;
            expedition.Stage = ExpeditionStage.Running;
            expedition.ReturnLocations[ship] = (new EntityCoordinates(home, new Vector2(100, 100)), Angle.Zero);
            entities.System<ShuttleSystem>().TryAddFTLDestination(homeId, true, false, false, out _);

            var helm = entities.SpawnEntity("ComputerShuttleAntag", onBoard);
            entities.RemoveComponent<ApcPowerReceiverComponent>(helm);
            console = entities.GetNetEntity(helm);
            var pilot = entities.SpawnEntity("MobHuman", onBoard);
            server.PlayerMan.SetAttachedEntity(server.PlayerMan.Sessions.Single(), pilot);
            crew = entities.SpawnEntity("MobHuman", onPlanet);
            entities.System<MetaDataSystem>().SetEntityName(crew, "Crewmate on the planet");
            var minds = entities.System<MindSystem>();
            minds.TransferTo(minds.CreateMind(null, "Crewmate on the planet"), crew);
            entities.System<MobStateSystem>().ChangeMobState(crew, MobState.Critical);
            entities.SpawnEntity("MobBloodCultistPriest", onPlanet.Offset(new Vector2(30, 0)));
            entities.System<SharedUserInterfaceSystem>().OpenUi(helm, ShuttleConsoleUiKey.Key, pilot);
        });

        await pair.RunTicksSync(20);
        MapScreen screen = default!;
        var client = pair.Client.EntMan;
        await pair.Client.WaitAssertion(() =>
        {
            var clientUi = client.System<Robust.Client.GameObjects.UserInterfaceSystem>();
            var helm = client.GetEntity(console);
            Assert.That(clientUi.TryGetOpenUi(helm, ShuttleConsoleUiKey.Key, out var bui), Is.True);
            var windowField = typeof(ShuttleConsoleBoundUserInterface).GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var window = (ShuttleConsoleWindow) windowField.GetValue(bui)!;
            screen = window.FindControl<MapScreen>("MapContainer");
            Assert.That(screen.TguiState().ToString(), Does.Contain("\"finishExpeditionDisabled\":false"));
            clientUi.ClientSendUiMessage(helm, ShuttleConsoleUiKey.Key, new ShuttleConsoleFTLPositionMessage
            {
                Coordinates = new MapCoordinates(Vector2.Zero, homeId),
            });
        });

        await pair.RunTicksSync(8);
        await server.WaitAssertion(() => Assert.That(entities.HasComponent<FTLComponent>(ship), Is.False));
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(client.System<ClientPopupSystem>().CursorLabels.Any(label => label.Text.Contains("Crewmate on the planet")), Is.True);
            Assert.That(TguiActionData.TryParse("{\"id\":\"finishExpedition\"}", out var action), Is.True);
            screen.TguiAction(action!);
        });

        await pair.RunTicksSync(8);
        await server.WaitAssertion(() =>
        {
            Assert.That(expedition.Stage, Is.EqualTo(ExpeditionStage.Running));
            Assert.That(data.CanFinish, Is.True);
        });
        await pair.Client.WaitAssertion(() => Assert.That(client.System<ClientPopupSystem>().CursorLabels
            .Any(label => label.Text.Contains("Crewmate on the planet") && label.Repeats == 2), Is.True));

        await server.WaitAssertion(() => entities.System<SharedTransformSystem>()
            .SetCoordinates(crew, new EntityCoordinates(ship, new Vector2(1.5f, .5f))));
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(TguiActionData.TryParse("{\"id\":\"finishExpedition\"}", out var action), Is.True);
            screen.TguiAction(action!);
        });
        await pair.RunTicksSync(8);
        await server.WaitAssertion(() =>
        {
            Assert.That(expedition.Stage, Is.EqualTo(ExpeditionStage.FinalCountdown));
            Assert.That(data.CanFinish, Is.False);
            Assert.That(expedition.EndTime - server.ResolveDependency<IGameTiming>().CurTime,
                Is.InRange(TimeSpan.FromSeconds(19), TimeSpan.FromSeconds(20)));
        });
        await pair.Client.WaitAssertion(() => Assert.That(screen.TguiState().ToString(), Does.Contain("\"finishExpeditionDisabled\":true")));

        await server.WaitAssertion(() => expedition.EndTime = server.ResolveDependency<IGameTiming>().CurTime + TimeSpan.FromSeconds(1));
        await pair.RunTicksSync(8);
        await server.WaitAssertion(() =>
        {
            var flight = entities.GetComponent<FTLComponent>(ship);
            Assert.That(flight.SafeExpeditionReturn, Is.True);
            Assert.That(flight.TargetCoordinates, Is.EqualTo(expedition.ReturnLocations[ship].Coordinates));
        });
        await pair.CleanReturnAsync();
    }
}
