using System.Linq;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Gravity;
using Content.Shared._Goobstation.Autosurgeon;
using Content.Shared._Goobstation.Dash;
using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Atmos;
using Content.Shared.Interaction;
using Content.Shared.Throwing;
using Robust.Client.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MuscleFibersDashTests
{
    [Test]
    public async Task RejectedPredictedDashRestoresMovementAndAllowsNextDash()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Dirty = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid user = default, surgeon = default, localUser = default;
        NetEntity netUser = default, netSurgeon = default, action = default;
        NetCoordinates target = default;
        float surgeryTime = 0;

        await pair.Server.WaitAssertion(() =>
        {
            var air = new float[Atmospherics.AdjustedNumberOfGases];
            air[(int) Gas.Oxygen] = 21.82f;
            air[(int) Gas.Nitrogen] = 82.1f;
            server.System<AtmosphereSystem>().SetMapAtmosphere(map.MapUid, false, new GasMixture(air, Atmospherics.T20C));
            server.System<SharedMapSystem>().SetTiles(map.Grid,
                Enumerable.Range(0, 10).Select(x => (new Vector2i(x, 0), map.Tile.Tile)).ToList());
            server.System<GravitySystem>().EnableGravity(map.Grid);
            var start = new EntityCoordinates(map.Grid.Owner, 0.5f, 0.5f);
            user = server.SpawnEntity("MobHuman", start);
            surgeon = server.SpawnEntity("AutosurgeonMuscleFibersMieyo", start);
            surgeryTime = (float) server.GetComponent<AutoSurgeonComponent>(surgeon).DoAfterTime.TotalSeconds;
            netUser = server.GetNetEntity(user);
            netSurgeon = server.GetNetEntity(surgeon);
            target = server.GetNetCoordinates(new EntityCoordinates(map.Grid.Owner, 7.5f, 0.5f));
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
        });

        await pair.RunTicksSync(18);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(pair.Client.ResolveDependency<IClientGameStateManager>().IsPredictionEnabled, Is.True);
            localUser = client.GetEntity(netUser);
            Assert.That(client.System<SharedInteractionSystem>().InteractionActivate(localUser, client.GetEntity(netSurgeon)), Is.True);
        });
        await pair.Server.WaitAssertion(() =>
            Assert.That(server.System<SharedInteractionSystem>().InteractionActivate(user, surgeon), Is.True));
        await pair.RunSeconds(surgeryTime + 0.6f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(server.GetComponent<AutoSurgeonComponent>(surgeon).Used, Is.True);
            var dash = server.GetComponent<DashActionComponent>(user);
            Assert.That(dash.PreserveMomentum, Is.True);
            action = server.GetNetEntity(dash.ActionUid!.Value);
            server.DeleteEntity(surgeon);
        });
        await pair.RunTicksSync(8);

        // Submit while the action still looks ready locally, before the server cooldown arrives.
        await pair.Server.WaitPost(() =>
            server.System<SharedActionsSystem>().SetCooldown(server.GetEntity(action), TimeSpan.FromSeconds(1)));
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(client.HasComponent<ThrownItemComponent>(localUser), Is.False);
            client.RaisePredictiveEvent(new RequestPerformActionEvent(action, target));
            Assert.That(client.HasComponent<ThrownItemComponent>(localUser), Is.True);
        });

        // Check before the predicted throw could have ended naturally.
        await pair.RunTicksSync(6);
        await pair.Server.WaitAssertion(() => Assert.That(StoppedPosition(server, user), Is.EqualTo(0.5f).Within(0.05f)));
        await pair.Client.WaitAssertion(() => Assert.That(StoppedPosition(client, localUser), Is.EqualTo(0.5f).Within(0.05f)));

        await pair.RunSeconds(1.1f);
        await pair.Client.WaitPost(() => client.RaisePredictiveEvent(new RequestPerformActionEvent(action, target)));
        await pair.RunTicksSync(5);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(server.GetComponent<DashActionComponent>(user).Dashing, Is.True);
            Assert.That(server.System<ActionBlockerSystem>().CanMove(user), Is.False);
        });
        await pair.RunSeconds(0.8f);
        float end = 0;
        await pair.Server.WaitAssertion(() =>
        {
            end = StoppedPosition(server, user);
            Assert.That(end, Is.GreaterThan(3f));
            Assert.That(server.GetComponent<DashActionComponent>(user).Dashing, Is.False);
        });
        await pair.Client.WaitAssertion(() => Assert.That(StoppedPosition(client, localUser), Is.EqualTo(end).Within(0.05f)));

        // Dash back towards the start. The wall is still unknown to the client at prediction time.
        var wallX = (int) MathF.Floor(end) - 2;
        float remaining = 0;
        await pair.Server.WaitAssertion(() =>
        {
            var cooldown = server.GetComponent<WorldTargetActionComponent>(server.GetEntity(action)).Cooldown;
            Assert.That(cooldown, Is.Not.Null);
            remaining = (float) (cooldown.Value.End - pair.Server.Timing.CurTime).TotalSeconds;
            target = server.GetNetCoordinates(new EntityCoordinates(map.Grid.Owner, 0.5f, 0.5f));
        });
        await pair.RunSeconds(remaining + 0.2f);
        await pair.Server.WaitPost(() =>
        {
            server.SpawnEntity("WallSolid", new EntityCoordinates(map.Grid.Owner, wallX + 0.5f, 0.5f));
        });
        await pair.Client.WaitAssertion(() =>
        {
            client.RaisePredictiveEvent(new RequestPerformActionEvent(action, target));
            Assert.That(client.HasComponent<ThrownItemComponent>(localUser), Is.True);
        });

        // Impact must release the movement block before the normal 0.48 s flight expires.
        await pair.RunSeconds(0.35f);
        await pair.Server.WaitAssertion(() =>
        {
            var x = server.GetComponent<TransformComponent>(user).LocalPosition.X;
            Assert.That(x, Is.InRange(wallX + 1f, wallX + 1.6f));
            Assert.That(server.GetComponent<DashActionComponent>(user).Dashing, Is.False);
            Assert.That(server.System<ActionBlockerSystem>().CanMove(user), Is.True);
        });
        await pair.RunSeconds(0.5f);
        await pair.Server.WaitAssertion(() => end = StoppedPosition(server, user));
        await pair.Client.WaitAssertion(() => Assert.That(StoppedPosition(client, localUser), Is.EqualTo(end).Within(0.05f)));
        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), null));
        await pair.CleanReturnAsync();
    }

    private static float StoppedPosition(IEntityManager entities, EntityUid user)
    {
        Assert.That(entities.HasComponent<ThrownItemComponent>(user), Is.False);
        if (entities.TryGetComponent<DashActionComponent>(user, out var dash))
            Assert.That(dash.Dashing, Is.False);
        var blocker = entities.System<ActionBlockerSystem>();
        Assert.That(blocker.CanMove(user), Is.True);
        // A stale local blocker would cancel the next movement refresh despite the corrected mover state.
        Assert.That(blocker.UpdateCanMove(user), Is.True);
        return entities.GetComponent<TransformComponent>(user).LocalPosition.X;
    }
}
