using System.Numerics;
using System.Threading.Tasks;
using Content.Shared.Friction;
using Content.Shared.Movement.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests.Movement;

[TestFixture, NonParallelizable]
public sealed class TileFrictionTest
{
    [Test]
    public async Task FrictionResumesForRotationOnlyWhenMoverReleasesControl()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var friction = em.System<TileFrictionController>();
            var physics = em.System<SharedPhysicsSystem>();
            var mover = em.System<SharedMoverController>();
            var uid = em.SpawnEntity(null, map.GridCoords);
            var body = em.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            Assert.That(em.System<FixtureSystem>().TryCreateFixture(uid, new PhysShapeCircle(.1f),
                "body", collisionLayer: 1, body: body), Is.True);
            physics.SetFixedRotation(uid, false, body: body);
            physics.SetAngularDamping(uid, body, 123f);
            Assert.That(physics.WakeBody(uid, body: body), Is.True);
            Assert.That(body.AngularVelocity, Is.Zero);
            friction.UpdateBeforeSolve(false, 1f / 30);
            Assert.That(body.AngularDamping, Is.EqualTo(123f));

            Assert.That(physics.SetAngularVelocity(uid, 1f, body: body), Is.True);
            mover.UsedMobMovement[uid] = true;
            friction.UpdateBeforeSolve(false, 1f / 30);
            Assert.That(body.AngularDamping, Is.EqualTo(123f));
            mover.UpdateAfterSolve(false, 1f / 30);
            friction.UpdateBeforeSolve(false, 1f / 30);
            Assert.That(body.LinearVelocity, Is.EqualTo(Vector2.Zero));
            Assert.That(body.AngularDamping, Is.Not.EqualTo(123f));
            Assert.That(body.AngularDamping, Is.EqualTo(body.LinearDamping));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ChangesToAnchoredFrictionApplyOnTheNextSubstep()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var friction = em.System<TileFrictionController>();
            var physics = em.System<SharedPhysicsSystem>();
            var uid = em.SpawnEntity(null, map.GridCoords);
            var body = em.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            Assert.That(em.System<FixtureSystem>().TryCreateFixture(uid, new PhysShapeCircle(.1f),
                "body", collisionLayer: 1, body: body), Is.True);
            physics.SetBodyStatus(uid, body, BodyStatus.OnGround);
            physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
            friction.UpdateBeforeSolve(false, 1f / 60);
            var baseline = body.LinearDamping;
            Assert.That(baseline, Is.Positive);

            var surface = em.SpawnEntity(null, map.GridCoords);
            Assert.That(em.System<SharedTransformSystem>().AnchorEntity(surface, map.GridCoords), Is.True);
            em.AddComponent<TileFrictionModifierComponent>(surface);
            foreach (var factor in new[] { .5f, 2f, 1f })
            {
                friction.SetModifier(surface, factor);
                friction.UpdateBeforeSolve(false, 1f / 60);
                Assert.That(body.LinearDamping, Is.EqualTo(baseline * factor).Within(1e-5f));
                Assert.That(body.AngularDamping, Is.EqualTo(body.LinearDamping));
            }
        });
        await pair.CleanReturnAsync();
    }
}
