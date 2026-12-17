using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server.Stack;
using Content.Shared.Stacks;
using Robust.Server.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task SplitKeepsUntouchedLootAndExistingItemAndRecallDeadlines()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = em.System<SharedMapSystem>();
            var tf = em.System<SharedTransformSystem>();
            var grid = map.Grid;
            maps.SetTiles(grid, Enumerable.Range(0, 8).Select(i => (new Vector2i(i, 0), map.Tile.Tile)).ToList());
            var items = new[] { .5f, 6.5f }.Select(x =>
            {
                var pos = new EntityCoordinates(grid, new Vector2(x, .5f));
                var loot = em.SpawnEntity("Crowbar", pos);
                var moved = em.SpawnEntity("Screwdriver", pos);
                tf.SetCoordinates(moved, new EntityCoordinates(grid, new Vector2(x, .3f)));
                var age = em.GetComponent<LooseItemCleanupComponent>(moved);
                age.Due -= TimeSpan.FromHours(2).Ticks;
                return (Loot: loot, Moved: moved, age.Due, World: tf.GetWorldPosition(loot));
            }).ToArray();
            em.System<LooseItemCleanupSystem>().OnRecall(grid);
            var recall = em.GetComponent<LooseItemRecallComponent>(grid);

            maps.SetTiles(grid, new() { (new(3, 0), Tile.Empty) });
            em.System<GridFixtureSystem>().CheckSplits(grid);
            var split = items.Single(i => em.GetComponent<TransformComponent>(i.Loot).GridUid != grid.Owner);
            var fragment = em.GetComponent<TransformComponent>(split.Loot).ParentUid;
            Assert.That(tf.GetWorldPosition(split.Loot), Is.EqualTo(split.World));
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(split.Loot), Is.False);
            Assert.That(em.GetComponent<TransformComponent>(split.Moved).GridUid, Is.EqualTo(fragment));
            Assert.That(em.GetComponent<LooseItemCleanupComponent>(split.Moved).Due, Is.EqualTo(split.Due));
            Assert.That(em.GetComponent<LooseItemRecallComponent>(fragment).Earliest, Is.EqualTo(recall.Earliest));

            // A real relocation across the same grids still starts a timer.
            tf.SetCoordinates(split.Loot, em.GetComponent<TransformComponent>(items.Single(i => i != split).Moved).Coordinates);
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(split.Loot), Is.True);
        });
    }

    [Test]
    public async Task ToppingUpLooseStackRenewsOldDeadlineWithoutAgingUntouchedStacks()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var pos = new EntityCoordinates(map.Grid.Owner, new Vector2(.2f));
        EntityUid stack = default;
        long due = 0;
        await pair.Server.WaitAssertion(() =>
        {
            stack = em.SpawnEntity("SheetSteel1", map.GridCoords);
            em.System<SharedTransformSystem>().SetCoordinates(stack, pos);
            due = em.GetComponent<LooseItemCleanupComponent>(stack).Due;
        });
        // The lifetime uses real time, independent of simulation ticks.
        await Task.Delay(25);
        await pair.Server.WaitAssertion(() =>
        {
            var stacks = em.System<StackSystem>();
            var now = pair.Server.ResolveDependency<IGameTiming>().RealTime.Ticks;
            Assert.That(stacks.TryTopUpMaterialStack(EntityUid.Invalid, "SheetSteel1", 3, pos), Is.True);
            Assert.That(em.GetComponent<StackComponent>(stack).Count, Is.EqualTo(4));
            var age = em.GetComponent<LooseItemCleanupComponent>(stack);
            var renewed = age.Due;
            Assert.That(renewed, Is.GreaterThanOrEqualTo(now + TimeSpan.FromHours(6).Ticks));
            Assert.That(renewed, Is.GreaterThan(due));
            em.System<LooseItemCleanupSystem>().ProcessDue(due);
            Assert.That(em.EntityExists(stack), Is.True);
            Assert.That(age.Scheduled, Is.EqualTo(renewed));

            stacks.SetCount(stack, 2);
            Assert.That(age.Due, Is.EqualTo(renewed));
            var untouched = em.SpawnEntity("SheetSteel1", map.GridCoords);
            stacks.SetCount(untouched, 2);
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(untouched), Is.False);
        });
    }

    [Test]
    public async Task EarlyPersonalStorageReservationProtectsLooseItemUntilReleased()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var item = em.SpawnEntity("Crowbar", map.GridCoords);
            em.System<SharedTransformSystem>().SetCoordinates(item, new EntityCoordinates(map.Grid.Owner, new Vector2(.2f)));
            var age = em.GetComponent<LooseItemCleanupComponent>(item);
            var storage = em.System<PersonalStorageSystem>();
            var reserved = (HashSet<EntityUid>) typeof(PersonalStorageSystem).GetField("_reserved", Private)!.GetValue(storage)!;
            Assert.That(reserved.Add(item), Is.True);
            var cleanup = em.System<LooseItemCleanupSystem>();
            try
            {
                Assert.That(em.HasComponent<PersonalStorageReservedComponent>(item), Is.False);
                cleanup.ProcessDue(age.Due);
                Assert.That(em.EntityExists(item), Is.True);
                Assert.That(age.Scheduled, Is.GreaterThan(age.Due));
            }
            finally
            {
                reserved.Remove(item);
            }

            cleanup.ProcessDue(age.Scheduled);
            Assert.That(em.EntityExists(item), Is.False);
        });
    }
}
