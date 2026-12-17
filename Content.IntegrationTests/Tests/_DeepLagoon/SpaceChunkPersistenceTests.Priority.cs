using System.Collections.Generic;
using System.Numerics;
using Content.Server._DeepLagoon.Performance;
using Content.Server._NF.Bank;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task RetirementRetryKeepsPriorityAndDeadlineAcrossRepeatedRequests(bool urgentBeforeDeferral)
    {
        await using var pair = await StartHarness();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var deletion = em.System<StagedMapDeletionSystem>();
            var clock = (GameTiming) pair.Server.ResolveDependency<IGameTiming>();
            var original = clock.TimeBase;
            var required = maps.CreateMap(out _);
            var safe = maps.CreateMap(out _);
            var body = em.SpawnEntity(null, new EntityCoordinates(required, Vector2.Zero));
            em.AddComponent<BankCharacterComponent>(body).User = Guid.NewGuid();
            var ordinary = maps.CreateMap(out _);
            deletion.Queue(required);
            if (urgentBeforeDeferral) deletion.Prioritize(required);
            deletion.Queue(ordinary);
            for (var i = 0; i < 16; i++) deletion.Queue(maps.CreateMap(out _));

            try
            {
                for (var i = 0; i < 8 && em.EntityExists(ordinary); i++) deletion.Update(0);
                Assert.That(em.EntityExists(ordinary), Is.False, "A protected arrival must yield to ready work.");
                Assert.That(deletion.IsPending(required), Is.True);
                Assert.That(deletion.DeferredCount, Is.GreaterThan(0));
                Assert.That(em.EntityExists(body), Is.True);
                em.System<SharedTransformSystem>().SetCoordinates(body, new EntityCoordinates(safe, Vector2.Zero));
                deletion.Prioritize(required);
                deletion.Prioritize(required);
                deletion.Update(0);
                Assert.That(em.EntityExists(required), Is.True, "An urgent request cannot bypass RetryAt.");

                clock.TimeBase = (original.Item1 + TimeSpan.FromSeconds(2), original.Item2);
                var previous = deletion.DeletedBranches;
                for (var i = 0; i < 8 && em.EntityExists(required); i++) deletion.Update(0);
                Assert.That(em.EntityExists(required), Is.False);
                Assert.That(deletion.DeletedBranches, Is.EqualTo(previous + 1),
                    "The first branch after RetryAt must be the arrival, ahead of the unrelated backlog.");
                Assert.That(em.EntityExists(body), Is.True);
                DrainPriorityTestQueue(deletion);
                em.DeleteEntity(safe);
            }
            finally
            {
                clock.TimeBase = original;
            }
        });
    }

    [Test]
    public async Task RetirementTwoLargeArrivalsShareWorkWithOrdinaryRoots()
    {
        await using var pair = await StartHarness();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var deletion = em.System<StagedMapDeletionSystem>();
            var first = maps.CreateMap(out _);
            var second = maps.CreateMap(out _);
            var ordinary = maps.CreateMap(out _);
            const int size = 384;
            for (var i = 0; i < size; i++)
            {
                em.SpawnEntity(null, new EntityCoordinates(first, Vector2.Zero));
                em.SpawnEntity(null, new EntityCoordinates(second, Vector2.Zero));
            }
            deletion.Queue(ordinary);
            deletion.Queue(first);
            deletion.Queue(second);
            deletion.Prioritize(first);
            deletion.Prioritize(second);
            for (var i = 0; i < 256 && em.EntityExists(ordinary); i++) deletion.Update(0);
            Assert.That(em.EntityExists(ordinary), Is.False, "Continuous arrivals must not starve ordinary work.");
            foreach (var root in new[] { first, second })
            {
                Assert.That(em.EntityExists(root), Is.True);
                Assert.That(em.GetComponent<TransformComponent>(root).ChildCount, Is.InRange(1, size - 1),
                    "Both arrivals must make progress before either monopolizes the lane.");
            }
            DrainPriorityTestQueue(deletion);
        });
    }

    [Test]
    public async Task RetirementPromotionFromLastBranchOfQuantumPreservesBothQueueEntries()
    {
        await using var pair = await StartHarness();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var deletion = em.System<StagedMapDeletionSystem>();
            var source = maps.CreateMap(out _);
            var ordinary = maps.CreateMap(out _);
            var required = maps.CreateMap(out _);
            var leaves = new HashSet<EntityUid>();
            for (var i = 0; i < 96; i++)
                leaves.Add(em.SpawnEntity(null, new EntityCoordinates(source, Vector2.Zero)));
            deletion.Queue(source);
            deletion.Queue(ordinary);
            deletion.Queue(required);
            void Deleted(Entity<MetaDataComponent> entity)
            {
                if (leaves.Remove(entity.Owner) && leaves.Count == 32)
                    deletion.Prioritize(required);
            }
            em.EntityDeleted += Deleted;
            try
            {
                for (var i = 0; i < 96 && em.EntityExists(required); i++) deletion.Update(0);
                Assert.That(em.EntityExists(required), Is.False);
                Assert.That(em.EntityExists(ordinary), Is.True);
                Assert.That(leaves.Count, Is.EqualTo(32));
                DrainPriorityTestQueue(deletion);
                Assert.That(leaves, Is.Empty);
                Assert.That(em.EntityExists(source) || em.EntityExists(ordinary), Is.False);
            }
            finally
            {
                em.EntityDeleted -= Deleted;
            }
        });
    }

    private static void DrainPriorityTestQueue(StagedMapDeletionSystem deletion)
    {
        for (var i = 0; i < 2048 && deletion.PendingCount != 0; i++) deletion.Update(0);
        Assert.That(deletion.PendingCount, Is.Zero);
        Assert.That(deletion.DeferredCount, Is.Zero);
    }
}
