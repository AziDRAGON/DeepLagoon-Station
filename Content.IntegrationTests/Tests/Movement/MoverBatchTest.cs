using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server.Physics.Controllers;
using Content.Shared._Exodus.CCVar;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests.Movement;

[TestFixture, NonParallelizable]
public sealed class MoverBatchTest
{
    [Test]
    public async Task IndependentMoversKeepTheirVelocityAcrossBatchSizes()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var physics = em.System<SharedPhysicsSystem>();
            var fixtures = em.System<FixtureSystem>();
            var controller = em.System<MoverController>();
            var config = pair.Server.ResolveDependency<IConfigurationManager>();
            config.SetCVar(EXCVars.ParallelMoverUpdate, true);
            var bodies = new List<Entity<PhysicsComponent>>();
            var expected = new Vector2[2];
            const float dt = 1f / 30f;

            foreach (var count in new[] { 2, 128, 1023, 1024 })
            {
                while (bodies.Count < count)
                {
                    var uid = em.SpawnEntity(null, map.GridCoords);
                    var body = em.AddComponent<PhysicsComponent>(uid);
                    physics.SetBodyType(uid, BodyType.KinematicController, body: body);
                    Assert.That(fixtures.TryCreateFixture(uid, new PhysShapeCircle(.1f),
                        "body", hard: false, collisionLayer: 1, body: body), Is.True);
                    var mover = em.AddComponent<InputMoverComponent>(uid);
                    mover.HeldMoveButtons = bodies.Count % 2 == 0 ? MoveButtons.Right : MoveButtons.Left;
                    bodies.Add((uid, body));
                }

                foreach (var (uid, body) in bodies)
                    physics.SetLinearVelocity(uid, Vector2.Zero, body: body);

                controller.UpdateBeforeSolve(false, dt);
                if (count == 2)
                {
                    expected[0] = bodies[0].Comp.LinearVelocity;
                    expected[1] = bodies[1].Comp.LinearVelocity;
                    Assert.That(expected[0].X, Is.Positive);
                    Assert.That(expected[1].X, Is.Negative);
                }

                for (var i = 0; i < count; i++)
                {
                    Assert.That(controller.UseMobMovement(bodies[i].Owner), Is.True);
                    Assert.That(bodies[i].Comp.LinearVelocity, Is.EqualTo(expected[i % 2]));
                }

                controller.UpdateAfterSolve(false, dt);
            }
        });
        await pair.CleanReturnAsync();
    }
}
