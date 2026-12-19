using System.Linq;
using System.Numerics;
using Content.Client.SurveillanceCamera.UI;
using Content.Client.Viewport;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Power.Components;
using Content.Server.Shuttles.Components;
using Content.Server.SurveillanceCamera;
using Content.Server.Verbs;
using Content.Shared.SurveillanceCamera;
using Content.Shared.SurveillanceCamera.Components;
using Content.Shared.Verbs;
using Robust.Client.UserInterface;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Localization;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CameraNetworkTests : InteractionTest
{
    private const SurveillanceCameraMonitorUiKey Monitor = SurveillanceCameraMonitorUiKey.Key;

    [TestCase("ComputerSurveillanceCameraMonitor", false)]
    [TestCase("WallmountTelescreen", false)]
    [TestCase("ComputerTelevision", true)]
    [TestCase("WallmountTelevision", true)]
    public async Task ConfiguredMonitorDiscoversAndDisplaysCamera(string display, bool wireless)
    {
        var network = wireless ? "SurveillanceCameraEntertainment" : "SurveillanceCameraGeneral";
        var screen = await SpawnTarget(display);
        var coords = SEntMan.GetCoordinates(TargetCoords);
        var side = new EntityCoordinates(MapData.Grid, new Vector2(.5f, 1.5f));
        await SetTile(Floor, SEntMan.GetNetCoordinates(side), grid: MapData.Grid);
        var router = await SpawnEntity(wireless ? "SurveillanceCameraWirelessRouterConstructed"
            : "SurveillanceCameraRouterConstructed", side);
        var camera = await SpawnEntity(wireless ? "SurveillanceWirelessCameraAnchoredConstructed"
            : "SurveillanceCameraConstructed", side);
        await RunTicks(20);
        Assert.That(SEntMan.GetComponent<ApcPowerReceiverComponent>(router).Powered, Is.False);
        await SpawnEntity("APCBasic", coords);
        await SpawnEntity("APCBasic", side);
        await SpawnEntity("SurveillanceCameraMedical", side);

        // A powered camera on another grid must never enter the wired camera list.
        await Server.WaitPost(() =>
        {
            var other = MapMan.CreateGridEntity(MapId);
            Transform.SetLocalPosition(other, new Vector2(10, 0));
            MapMan.SetTile(other, Vector2i.Zero, new Tile(TileMan[Floor].TileId));
            var remote = new EntityCoordinates(other, new Vector2(.5f));
            SEntMan.SpawnEntity("APCBasic", remote);
            SEntMan.SpawnEntity("SurveillanceCameraGeneral", remote);
        });
        await RunTicks(30);

        var monitor = SEntMan.GetComponent<SurveillanceCameraMonitorComponent>(ToServer(screen));
        var route = SEntMan.GetComponent<SurveillanceCameraRouterComponent>(router);
        var source = SEntMan.GetComponent<SurveillanceCameraComponent>(camera);
        Assert.That(SEntMan.GetComponent<ApcPowerReceiverComponent>(ToServer(screen)).Powered, Is.True);
        Assert.That(SEntMan.GetComponent<ApcPowerReceiverComponent>(router).Powered, Is.True);
        Assert.That(source.Active, Is.True);

        await Setup(camera, SurveillanceCameraSetupUiKey.Camera, network);
        await Setup(router, SurveillanceCameraSetupUiKey.Router, network);
        Assert.That(route.SubnetFrequencyId?.Id, Is.EqualTo(network));
        Assert.That(source.NetworkSet, Is.True);
        Target = screen;
        await Activate();
        await SendBui(Monitor, new SurveillanceCameraRefreshSubnetsMessage());
        Assert.That(monitor.KnownSubnets.Keys, Is.EquivalentTo(new[] { network }));
        await SendBui(Monitor, new SurveillanceCameraMonitorSubnetRequestMessage(network));
        await SendBui(Monitor, new SurveillanceCameraRefreshCamerasMessage());
        Assert.That(monitor.KnownCameras.Values, Is.EquivalentTo(new[] { "Test" }));
        var address = monitor.KnownCameras.Keys.Single();
        await SendBui(Monitor, new SurveillanceCameraMonitorSwitchMessage(address));
        Assert.That(monitor.ActiveCamera, Is.EqualTo(camera));
        Assert.That(source.ActiveViewers, Does.Contain(SPlayer));
        await RunSeconds(11);
        await CheckClientView(screen, camera);

        await Server.WaitPost(() =>
        {
            SEntMan.EnsureComponent<ShuttleComponent>(MapData.Grid);
            Transform.SetLocalPosition(MapData.Grid, new Vector2(30, 20));
        });
        await RunTicks(20);
        await SendBui(Monitor, new SurveillanceCameraRefreshCamerasMessage());
        Assert.That(monitor.KnownCameras.Keys, Is.EquivalentTo(new[] { address }));
        Assert.That(route.MonitorRoutes.Count, Is.EqualTo(1));
        await CheckClientView(screen, camera);

        await SendBui(Monitor, new SurveillanceCameraDisconnectMessage());
        Assert.That(source.ActiveViewers, Is.Empty);
        await SendBui(Monitor, new SurveillanceCameraMonitorSwitchMessage(address));
        Assert.That(monitor.ActiveCamera, Is.EqualTo(camera));
        Assert.That(source.ActiveViewers, Is.EquivalentTo(new[] { SPlayer }));
    }

    private async Task Setup(EntityUid uid, SurveillanceCameraSetupUiKey key, string network)
    {
        Target = SEntMan.GetNetEntity(uid);
        await Server.WaitPost(() => SEntMan.System<VerbSystem>()
            .GetLocalVerbs(uid, SPlayer, typeof(AlternativeVerb))
            .Single(verb => verb.Text == Loc.GetString("surveillance-camera-setup")).Act!.Invoke());
        await RunTicks(10);
        Assert.That(CUiSys.TryGetUiState<SurveillanceCameraSetupBoundUiState>(
            CTarget!.Value, key, out var state), Is.True);
        var index = state!.Networks.IndexOf(network);
        Assert.That(index, Is.GreaterThanOrEqualTo(0));
        if (key == SurveillanceCameraSetupUiKey.Camera)
            await SendBui(key, new SurveillanceCameraSetupSetName("Test"));
        await SendBui(key, new SurveillanceCameraSetupSetNetwork(index));
    }

    private async Task CheckClientView(NetEntity screen, EntityUid camera)
    {
        var expected = SEntMan.GetNetEntity(camera);
        await Client.WaitAssertion(() =>
        {
            Assert.That(CUiSys.TryGetUiState<SurveillanceCameraMonitorUiState>(
                CEntMan.GetEntity(screen), Monitor, out var state), Is.True);
            Assert.That(state!.ActiveCamera, Is.EqualTo(expected));
            Assert.That(state.Cameras.Count, Is.EqualTo(1));
            var eye = CEntMan.GetComponent<EyeComponent>(CEntMan.GetEntity(expected)).Eye;
            var window = Client.ResolveDependency<IUserInterfaceManager>().WindowRoot.Children
                .OfType<SurveillanceCameraMonitorWindow>().Single();
            var view = window.FindControl<ScalingViewport>("CameraView");
            Assert.That(view.Eye, Is.SameAs(eye));
            Assert.That(view.Visible, Is.True);
        });
    }
}
