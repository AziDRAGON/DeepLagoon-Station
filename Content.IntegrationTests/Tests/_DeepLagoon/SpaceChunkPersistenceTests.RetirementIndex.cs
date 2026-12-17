using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Server._NF.Bank;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task RetirementChecksLiveSlotsIncomingSubtreesAndFlightsBetweenBranches()
    {
        await using var pair = await StartHarness();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var removal = em.System<StagedMapDeletionSystem>();
            var test = typeof(StagedMapDeletionSystem).GetMethod("BranchProtected", Private)!
                .CreateDelegate<Func<EntityUid, bool>>(removal);
            var map = maps.CreateMap(out _);
            var outside = maps.CreateMap(out _);
            var at = new EntityCoordinates(map, Vector2.Zero);
            var away = new EntityCoordinates(outside, Vector2.Zero);
            var transforms = em.System<SharedTransformSystem>();
            for (var i = 0; i < 128; i++) em.SpawnEntity(null, at);
            var parent = em.SpawnEntity(null, away);
            var passenger = em.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
            em.AddComponent<BankCharacterComponent>(passenger).User = Guid.NewGuid();
            var slot = em.AddComponent<MindContainerComponent>(em.SpawnEntity(null, at));
            var flight = em.AddComponent<FTLComponent>(em.SpawnEntity(null, away));
            Assert.That(test(map), Is.False);
            var checks = removal.IndexedChecks;
            Assert.That(test(map), Is.False);
            Assert.That(removal.IndexedChecks, Is.GreaterThan(checks));
#pragma warning disable RA0002 // Deliberately simulate changes inside synchronous deletion callbacks.
            slot.Mind = passenger;
            Assert.That(test(map), Is.True);
            slot.Mind = null;
            flight.State = FTLState.Travelling;
            flight.TargetCoordinates = at;
            Assert.That(test(map), Is.True);
            flight.TargetCoordinates = away;
#pragma warning restore RA0002
            Assert.That(test(map), Is.False);
            transforms.SetCoordinates(parent, at);
            Assert.That(test(map), Is.True, "An existing offline character can arrive inside a moved container.");
            transforms.SetCoordinates(parent, away);
            Assert.That(test(map), Is.False);
            em.DeleteEntity(outside);
            em.DeleteEntity(map);
        });
    }

    [Test]
    public async Task RetirementLargeRootYieldsToFollowingWorkAndReleasesAllChildren()
    {
        await using var pair = await StartHarness();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var removal = em.System<StagedMapDeletionSystem>();
            var large = maps.CreateMap(out _);
            var small = maps.CreateMap(out _);
            var other = maps.CreateMap(out _);
            for (var i = 0; i < 1024; i++)
            {
                em.SpawnEntity(null, new EntityCoordinates(large, Vector2.Zero));
                em.AddComponent<MindContainerComponent>(em.SpawnEntity(null, new EntityCoordinates(other, Vector2.Zero)));
            }
            var test = typeof(StagedMapDeletionSystem).GetMethod("BranchProtected", Private)!
                .CreateDelegate<Func<EntityUid, bool>>(removal);
            Assert.That(test(large), Is.False);
            Assert.That(removal.IsRetirementProtected(large), Is.False);
            var timer = Stopwatch.StartNew();
            for (var i = 0; i < 128; i++)
                if (removal.IsRetirementProtected(large)) Assert.Fail("Unexpected remote protection.");
            var full = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            for (var i = 0; i < 128; i++)
                if (test(large)) Assert.Fail("Unexpected local protection.");
            TestContext.Out.WriteLine($"Retirement benchmark 128 checks, 1024 remote slots: full={full:F3} ms indexed={timer.Elapsed.TotalMilliseconds:F3} ms");
            removal.Queue(large);
            removal.Queue(small);
            for (var i = 0; i < 256 && em.EntityExists(small); i++) removal.Update(0);
            Assert.That(em.EntityExists(small), Is.False);
            Assert.That(em.EntityExists(large), Is.True);
            for (var i = 0; i < 2048 && em.EntityExists(large); i++) removal.Update(0);
            Assert.That(em.EntityExists(large), Is.False);
            removal.Update(0);
            em.DeleteEntity(other);
        });
    }
}
