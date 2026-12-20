using Content.Server._Mono.Projectiles.TargetGuided;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Components;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class TargetGuidedTests
{
    [Test]
    public async Task MissileCapsAccelerationAndCanRetargetAfterTargetDeletion()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var system = entities.System<TargetGuidedSystem>();
            var missile = entities.SpawnEntity("ShipMissileASM220HESACLOS", map.GridCoords);
            var guided = entities.GetComponent<TargetGuidedComponent>(missile);
            var target = entities.SpawnEntity(null, map.GridCoords);
            var position = new Robust.Shared.Map.EntityCoordinates(target, 1, 0);
            system.SetTargetPosition(missile, position);
            entities.DeleteEntity(target);
            guided.CurrentSpeed = guided.MaxSpeed - 0.1f;
            system.Update(0.05f);
            Assert.That(guided.CurrentSpeed, Is.EqualTo(guided.MaxSpeed));
            Assert.That(entities.GetComponent<PhysicsComponent>(missile).LinearVelocity.Length(),
                Is.EqualTo(guided.MaxSpeed).Within(0.001f));
            system.SetTargetPosition(missile, map.GridCoords);
            system.SetTargetPosition(missile, position);
            Assert.That(guided.TargetPosition, Is.EqualTo(map.GridCoords));
            entities.DeleteEntity(missile);
        });
        await pair.CleanReturnAsync();
    }
}
