using System;
using Content.Server._Mono.Projectiles.TargetSeeking;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class TargetSeekingDelayTests
{
    [Test]
    public async Task VesperaStartsSearchingAfterThreeCompleteTicksAt30Hz()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var seekers = entities.System<TargetSeekingSystem>();
            var origin = new EntityCoordinates(map.MapUid, 100f, 100f);
            var flare = entities.SpawnEntity("SparkFlare", origin.Offset(Angle.Zero.ToWorldVec() * 60f));
            var missile = entities.SpawnEntity("MissileProjectile50mmHE", origin);
            var seeker = entities.GetComponent<TargetSeekingComponent>(missile);

            // Match the engine's whole TimeSpan ticks, not the rounded float 1f / 30f.
            var step = (float) TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30).TotalSeconds;
            for (var i = 0; i < 3; i++)
            {
                seekers.Update(step);
                Assert.That(seeker.CurrentTarget, Is.Null);
            }

            seekers.Update(step);
            Assert.That(seeker.CurrentTarget, Is.EqualTo(flare));
        });
        await pair.CleanReturnAsync();
    }
}
