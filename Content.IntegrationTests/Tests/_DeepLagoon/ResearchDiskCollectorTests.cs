using System.Linq;
using System.Numerics;
using Content.Server.Power.Components;
using Content.Server.Research.Disk;
using Content.Shared.Research.Components;
using Content.Shared.Verbs;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ResearchDiskCollectorTests
{
    [Test]
    public async Task NearbyServersCreditOneFloorDiskOnlyOnceWhenPoweredAndEnabled()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        EntityUid disk = default, distant = default, empty = default;
        await pair.Server.WaitAssertion(() =>
        {
            var a = e.SpawnEntity("ResearchAndDevelopmentServer", map.GridCoords);
            var b = e.SpawnEntity("ResearchAndDevelopmentServerMMC", map.GridCoords.Offset(Vector2.UnitX));
            var actor = e.SpawnEntity("MobHuman", map.GridCoords.Offset(Vector2.UnitY));
            var collector = e.System<ResearchDiskCollectorSystem>();
            var verbs = e.System<SharedVerbSystem>();
            var location = map.GridCoords.Offset(Vector2.UnitX * 0.5f);
            disk = e.SpawnEntity("ResearchDisk10000", location);
            empty = e.SpawnEntity("DeepLagoonSpaceSurveyDisk", location);
            distant = e.SpawnEntity("ResearchDisk10000", map.GridCoords.Offset(Vector2.UnitY * 5));

            int Points() => e.GetComponent<ResearchServerComponent>(a).Points +
                            e.GetComponent<ResearchServerComponent>(b).Points;
            void Toggle(EntityUid uid, string key) =>
                verbs.GetLocalVerbs(uid, actor, typeof(AlternativeVerb))
                    .Single(v => v.Text == Loc.GetString(key)).Act!();

            var now = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            var before = Points();
            var servers = new[] { a, b };
            foreach (var uid in servers)
            {
                Assert.That(e.GetComponent<ResearchDiskCollectorComponent>(uid).Enabled, Is.False);
                e.GetComponent<ApcPowerReceiverComponent>(uid).Powered = true;
            }
            collector.Update(0);
            Assert.That(Points(), Is.EqualTo(before));
            foreach (var uid in servers)
            {
                Toggle(uid, "magnet-pickup-component-enable-verb");
                Assert.That(e.GetComponent<ResearchDiskCollectorComponent>(uid).DisableAt, Is.EqualTo(now + TimeSpan.FromMinutes(3)));
                e.GetComponent<ApcPowerReceiverComponent>(uid).Powered = false;
            }
            collector.Update(0);
            Assert.That(Points(), Is.EqualTo(before));
            foreach (var uid in servers)
                e.GetComponent<ApcPowerReceiverComponent>(uid).Powered = true;
            collector.Update(0);
            Assert.That(Points(), Is.EqualTo(before + 10000));
            foreach (var uid in servers)
            {
                var magnet = e.GetComponent<ResearchDiskCollectorComponent>(uid);
                magnet.DisableAt = now + TimeSpan.FromTicks(1);
                Toggle(uid, "magnet-pickup-component-disable-verb");
                Assert.That(magnet.Enabled, Is.False);
                Assert.That(magnet.DisableAt, Is.EqualTo(TimeSpan.Zero));
                Toggle(uid, "magnet-pickup-component-enable-verb");
                Assert.That(magnet.Enabled, Is.True);
                Assert.That(magnet.DisableAt, Is.EqualTo(now + TimeSpan.FromMinutes(3)));
                magnet.DisableAt = now + TimeSpan.FromTicks(1);
            }

            e.GetComponent<ApcPowerReceiverComponent>(b).Powered = false;
            collector.Update(0);
            foreach (var uid in servers)
            {
                var magnet = e.GetComponent<ResearchDiskCollectorComponent>(uid);
                Assert.That(magnet.Enabled, Is.True);
                magnet.DisableAt = now;
                magnet.NextScan = now;
            }
            // Expiry wins even when a fresh disk is in range and a scan is due.
            var lateDisk = e.SpawnEntity("ResearchDisk10000", location);
            collector.Update(0);
            Assert.That(e.IsQueuedForDeletion(lateDisk), Is.False);
            foreach (var uid in servers)
                Assert.That(e.GetComponent<ResearchDiskCollectorComponent>(uid).Enabled, Is.False);
            Assert.That(Points(), Is.EqualTo(before + 10000));
        });
        await pair.RunTicksSync(2);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(disk), Is.False);
            Assert.That(e.EntityExists(distant), Is.True);
            Assert.That(e.EntityExists(empty), Is.True);
        });
        await pair.CleanReturnAsync();
    }
}
