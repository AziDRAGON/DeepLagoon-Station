using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.Performance;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class AdaptiveLoadTests
{
    [Test]
    public void PolicyUsesServerFpsAndPreservesTheTpsThreshold()
    {
        var fpsPolicy = new AdaptiveLoadPolicy();
        Assert.That(fpsPolicy.Observe(0, 29.9, 30, 20, 1, -1, 1, 1, 30, 20), Is.Zero);
        Assert.That(fpsPolicy.Observe(1, 29.9, 30, 20, 1, -1, 1, 1, 30, 20), Is.EqualTo(1));
        Assert.That(fpsPolicy.Reason, Is.EqualTo("fps_below_target"));

        Assert.That(fpsPolicy.Observe(3, 29.9, 30, 20, 1, -1, 1, 1, 30, 20), Is.EqualTo(1));
        Assert.That(fpsPolicy.Observe(4, 30, 30, 20, 1, -1, 1, 1, 30, 20), Is.EqualTo(1));
        Assert.That(fpsPolicy.Observe(5, 30, 30, 20, 1, -1, 1, 1, 30, 20), Is.Zero);

        var tpsPolicy = new AdaptiveLoadPolicy();
        Assert.That(tpsPolicy.Observe(0, 30, 27.9, 20, 5, -1, 1, 1), Is.Zero);
        Assert.That(tpsPolicy.Observe(1, 30, 27.9, 20, 5, -1, 1, 1), Is.EqualTo(1));
        Assert.That(tpsPolicy.Reason, Is.EqualTo("tps_below_target"));
    }

    [Test]
    public async Task DisabledByDefaultForcedLevelsAndAdministratorBaselineAreRestored()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var cfg = pair.Server.ResolveDependency<IConfigurationManager>();
            var adaptive = pair.Server.EntMan.System<AdaptiveLoadSystem>();
            Assert.That(adaptive.Enabled, Is.False);
            var originalVelocity = cfg.GetCVar(Robust.Shared.CVars.VelocityIterations);
            var originalTickrate = cfg.GetCVar(Robust.Shared.CVars.NetTickrate);
            var originalUpdates = cfg.GetCVar(Robust.Server.GameStates.PvsUpdateCVars.Limit);
            var physics = pair.Server.EntMan.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>();
            var originalDormancy = physics.DormantBodyPredicate;
            cfg.SetCVar(Robust.Shared.CVars.PositionIterations, 4);
            cfg.SetCVar(AdaptiveLoadCVars.ForcedLevel, 5);
            cfg.SetCVar(AdaptiveLoadCVars.Enabled, true);
            adaptive.Update(0);
            Assert.That(adaptive.Level, Is.EqualTo(5));
            Assert.That(cfg.GetCVar(Robust.Server.GameStates.PvsUpdateCVars.Limit), Is.GreaterThan(0));
            Assert.That(physics.DormantBodyPredicate, Is.Not.Null);
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.NetTickrate), Is.EqualTo(30));
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.PositionIterations), Is.EqualTo(1));
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.VelocityIterations), Is.LessThan(originalVelocity));
            cfg.SetCVar(Robust.Shared.CVars.PositionIterations, 6);
            adaptive.Update(0);
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.PositionIterations), Is.EqualTo(1));
            cfg.SetCVar(AdaptiveLoadCVars.ForcedLevel, 0);
            adaptive.Update(0);
            Assert.That(adaptive.Level, Is.Zero);
            Assert.That(cfg.GetCVar(Robust.Server.GameStates.PvsUpdateCVars.Limit), Is.EqualTo(originalUpdates));
            Assert.That(physics.DormantBodyPredicate, Is.EqualTo(originalDormancy));
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.PositionIterations), Is.EqualTo(6));
            cfg.SetCVar(AdaptiveLoadCVars.Enabled, false);
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.PositionIterations), Is.EqualTo(6));
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.VelocityIterations), Is.EqualTo(originalVelocity));
            Assert.That(cfg.GetCVar(Robust.Shared.CVars.NetTickrate), Is.EqualTo(originalTickrate));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ObserverKeepsOccupiedGridActiveAndClientPhysicsRestoresOnDisable()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        EntityUid distant = default;
        int velocity = 0;
        await pair.Client.WaitAssertion(() => velocity = pair.Client.ResolveDependency<IConfigurationManager>()
            .GetCVar(Robust.Shared.CVars.VelocityIterations));
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var cfg = pair.Server.ResolveDependency<IConfigurationManager>();
            var maps = e.System<SharedMapSystem>();
            var mapId = e.GetComponent<TransformComponent>(map.Grid).MapID;
            distant = maps.CreateGridEntity(mapId).Owner;
            e.System<SharedTransformSystem>().SetWorldPosition(distant, new Vector2(5000, 0));
            var body = e.SpawnEntity("MobHuman", map.GridCoords);
            var session = pair.Server.PlayerMan.Sessions.Single();
            pair.Server.PlayerMan.SetAttachedEntity(session, body);
            pair.Server.PlayerMan.JoinGame(session);
            cfg.SetCVar(AdaptiveLoadCVars.ForcedLevel, 5);
            cfg.SetCVar(AdaptiveLoadCVars.Enabled, true);
            var adaptive = e.System<AdaptiveLoadSystem>();
            adaptive.Update(0);
            Assert.That(adaptive.IsDormant(map.Grid), Is.False);
            Assert.That(adaptive.IsDormant(distant), Is.True);
            // Policy decisions made during physics must survive the next tick's
            // publication boundary, when monitor/update code reads the counter.
            var sample = e.SpawnEntity(null, new EntityCoordinates(distant, Vector2.Zero));
            var physicsBody = e.AddComponent<Robust.Shared.Physics.Components.PhysicsComponent>(sample);
            var physics = e.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>();
            adaptive.BeginTick();
            Assert.That(physics.DormantBodyPredicate!(new Entity<Robust.Shared.Physics.Components.PhysicsComponent, TransformComponent>(
                sample, physicsBody, e.GetComponent<TransformComponent>(sample))), Is.True);
            adaptive.BeginTick();
            Assert.That(adaptive.DormantBodyChecks, Is.GreaterThan(0));
        });
        await pair.RunTicksSync(5);
        await pair.Client.WaitAssertion(() => Assert.That(pair.Client.ResolveDependency<IConfigurationManager>()
            .GetCVar(Robust.Shared.CVars.VelocityIterations), Is.LessThan(velocity)));
        await pair.Server.WaitAssertion(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(AdaptiveLoadCVars.Enabled, false));
        await pair.RunTicksSync(5);
        await pair.Client.WaitAssertion(() => Assert.That(pair.Client.ResolveDependency<IConfigurationManager>()
            .GetCVar(Robust.Shared.CVars.VelocityIterations), Is.EqualTo(velocity)));
        await pair.CleanReturnAsync();
    }
}
