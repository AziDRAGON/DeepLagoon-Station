using System.Collections;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task TravelDemandFollowsCurrentBodyAcrossSleepAndReplacement()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var space = em.System<SpaceChunkSystem>();
            var physics = em.System<SharedPhysicsSystem>();
            var collect = typeof(SpaceChunkSystem).GetMethod("CollectDemand", Private)!;
            var demand = (IList) typeof(SpaceChunkSystem).GetField("_demand", Private)!.GetValue(space)!;
            var cargo = em.SpawnEntity("SheetSteel1", new EntityCoordinates(map.MapUid, new Vector2(100, 100)));
            var body = em.GetComponent<PhysicsComponent>(cargo);
            physics.SetLinearVelocity(cargo, Vector2.UnitX, body: body);
            em.System<SharedTransformSystem>().SetCoordinates(cargo, new EntityCoordinates(map.MapUid, new Vector2(101, 100)));

            void ExpectDemand(int count)
            {
                collect.Invoke(space, null);
                Assert.That(demand.Count, Is.EqualTo(count));
            }

            for (var i = 0; i < 4; i++)
            {
                physics.SetAwake((cargo, body), false);
                ExpectDemand(0);
                physics.SetLinearVelocity(cargo, new Vector2(.01f, 0), body: body);
                ExpectDemand(0);
                physics.ApplyLinearImpulse(cargo, Vector2.UnitX, body: body);
                ExpectDemand(1);
            }

            physics.SetAwake((cargo, body), false);
            em.RemoveComponent<PhysicsComponent>(cargo);
            ExpectDemand(0);
            var replacement = em.AddComponent<PhysicsComponent>(cargo);
            physics.SetBodyType(cargo, BodyType.Dynamic, body: replacement);
            em.System<FixtureSystem>().TryCreateFixture(cargo, new PhysShapeCircle(.2f), "replacement", body: replacement);
            physics.SetCanCollide(cargo, true, body: replacement);
            physics.SetLinearVelocity(cargo, Vector2.UnitX, body: replacement);
            ExpectDemand(1);
            em.DeleteEntity(cargo);
            ExpectDemand(0);
        });
        await Finish(pair, disk);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SleepingCargoReentersTravelProtectionBeforeItsFirstMove(bool wakeBody)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid original = default;
        EntityUid cargo = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            original = em.SpawnEntity("SheetSteel1", new EntityCoordinates(map.MapUid, new Vector2(500, 500)));
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(original) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() =>
        {
            var space = em.System<SpaceChunkSystem>();
            var physics = em.System<SharedPhysicsSystem>();
            var transform = em.System<SharedTransformSystem>();
            var protect = typeof(SpaceChunkSystem).GetMethod("ProtectTravel", Private)!;
            var collect = typeof(SpaceChunkSystem).GetMethod("CollectDemand", Private)!;
            var demand = (IList) typeof(SpaceChunkSystem).GetField("_demand", Private)!.GetValue(space)!;
            var held = (IDictionary) typeof(SpaceChunkSystem).GetField("_held", Private)!.GetValue(space)!;
            cargo = em.SpawnEntity("SheetSteel1", new EntityCoordinates(map.MapUid, new Vector2(399, 500)));
            var body = em.GetComponent<PhysicsComponent>(cargo);
            physics.SetLinearVelocity(cargo, Vector2.UnitX, body: body);
            transform.SetCoordinates(cargo, new EntityCoordinates(map.MapUid, new Vector2(400, 500)));
            physics.SetAwake((cargo, body), false);
            collect.Invoke(space, null);
            Assert.That(demand.Count, Is.Zero);
            protect.Invoke(space, new object[] { 1f / 30 });
            Assert.That(held.Contains(cargo), Is.False);

            // No MoveEvent between the velocity change and either consumer.
            physics.SetLinearVelocity(cargo, new Vector2(200, 0), wakeBody: wakeBody, body: body);
            Assert.That(body.Awake, Is.EqualTo(wakeBody));
            collect.Invoke(space, null);
            Assert.That(demand.Count, Is.EqualTo(1));
            protect.Invoke(space, new object[] { 1f / 30 });
            Assert.That(held.Contains(cargo), Is.True);
            Assert.That(em.GetComponent<MetaDataComponent>(cargo).EntityPaused, Is.True);
            physics.SetLinearVelocity(cargo, Vector2.Zero, body: body);
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0 &&
            !em.GetComponent<MetaDataComponent>(cargo).EntityPaused);
        await Finish(pair, disk);
    }
}
