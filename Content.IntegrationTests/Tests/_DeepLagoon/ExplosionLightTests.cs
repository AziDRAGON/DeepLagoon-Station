using System.Collections.Generic;
using Content.Client.Explosion;
using Content.Server.Explosion.EntitySystems;
using Content.Shared.Explosion.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ExplosionLightTests
{
    [Test]
    public async Task ExpiredExplosionsReleaseTheirClientLights()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Connected = true,
            Destructive = true,
        });
        var (server, client) = pair;
        var map = await pair.CreateTestMap();
        var lights = new HashSet<EntityUid>();

        for (var i = 0; i < 3; i++)
        {
            var position = new EntityCoordinates(map.MapUid, 5 + i * 4, 0);
            await server.WaitAssertion(() =>
                server.EntMan.System<ExplosionSystem>().QueueExplosion(position, "DefaultShipGun", 45, 4, 10, null));
            await pair.RunTicksSync(8);
            await client.WaitAssertion(() =>
            {
                var em = client.EntMan;
                var query = em.EntityQueryEnumerator<ExplosionVisualsComponent, ExplosionVisualsTexturesComponent>();
                while (query.MoveNext(out var visual, out var textures))
                {
                    if (visual.Epicenter.MapId != map.MapId)
                        continue;

                    var light = textures.LightEntity;
                    Assert.That(em.System<SharedPointLightSystem>().TryGetLight(light, out var point), Is.True);
                    Assert.That(point.Enabled, Is.True);
                    lights.Add(light);
                }
                Assert.That(lights.Count, Is.EqualTo(i + 1));
            });
        }

        await pair.RunTicksSync(90);
        await server.WaitAssertion(() => Assert.That(server.EntMan.Count<ExplosionVisualsComponent>(), Is.Zero));
        await client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.Count<ExplosionVisualsComponent>(), Is.Zero);
            foreach (var light in lights)
                Assert.That(client.EntMan.EntityExists(light), Is.False, $"Orphaned explosion light {light}");
        });
        await pair.CleanReturnAsync();
    }
}
