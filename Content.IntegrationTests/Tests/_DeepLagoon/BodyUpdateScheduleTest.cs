using System.Collections.Generic;
using System.Numerics;
using Content.Server.Body.Components;
using Content.Server.Body.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class BodyUpdateScheduleTest
{
    [Test]
    public async Task SimultaneousBodiesSpreadOutButOrgansStayInPhase()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var server = pair.Server;
        var entities = server.EntMan;
        var due = new List<(Func<TimeSpan> Deadline, TimeSpan First, TimeSpan Interval)>();
        await server.WaitAssertion(() =>
        {
            var timing = server.ResolveDependency<IGameTiming>();
            var bodies = entities.System<BodySystem>();
            var maps = entities.System<SharedMapSystem>();
            maps.CreateMap(out var map);
            var offsets = new HashSet<TimeSpan>();
            for (var i = 0; i < 16; i++)
            {
                var mob = entities.Spawn("MobHuman", new MapCoordinates(new Vector2(i * 2, 0), map));
                var breath = entities.GetComponent<RespiratorComponent>(mob);
                var blood = entities.GetComponent<BloodstreamComponent>(mob);
                var offset = breath.NextUpdate - timing.CurTime - breath.UpdateInterval;
                Assert.That(offset, Is.InRange(TimeSpan.Zero, timing.TickPeriod * 2));
                offsets.Add(offset);
                var start = timing.CurTime + offset;
                Assert.That(blood.NextUpdate, Is.EqualTo(start + blood.UpdateInterval));
                due.Add((() => breath.NextUpdate, breath.NextUpdate, breath.UpdateInterval));
                due.Add((() => blood.NextUpdate, blood.NextUpdate, blood.UpdateInterval));
                var count = 0;
                foreach (var (uid, _) in bodies.GetBodyOrgans(mob))
                {
                    if (!entities.TryGetComponent<MetabolizerComponent>(uid, out var organ))
                        continue;

                    count++;
                    Assert.That(organ.NextUpdate, Is.EqualTo(start + organ.UpdateInterval));
                    due.Add((() => organ.NextUpdate, organ.NextUpdate, organ.UpdateInterval));
                }

                Assert.That(count, Is.Positive);
            }

            Assert.That(offsets.Count, Is.GreaterThan(1));
        });

        await server.WaitRunTicks(200);
        await server.WaitAssertion(() =>
        {
            var now = server.ResolveDependency<IGameTiming>().CurTime;
            foreach (var (deadline, first, interval) in due)
            {
                var next = deadline();
                Assert.That(next, Is.InRange(now, now + interval));
                Assert.That((next - first).Ticks % interval.Ticks, Is.Zero);
            }
        });
        await pair.CleanReturnAsync();
    }
}
