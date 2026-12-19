using System;
using System.Numerics;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._Mono.Cleanup;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class LooseItemCleanupTests
{
    private static readonly long Lifetime = TimeSpan.FromHours(6).Ticks;

    [Test]
    public async Task OnlyRelativeMovementStartsTheClockAndRepeatedMovementUsesOneWakeup()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var system = em.System<LooseItemCleanupSystem>();
            var transforms = em.System<SharedTransformSystem>();
            var clock = pair.Server.ResolveDependency<IGameTiming>();
            var untouched = em.SpawnEntity("Crowbar", map.GridCoords);
            var item = em.SpawnEntity("Screwdriver", map.GridCoords);
            var before = system.ScheduledCount;
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(map.MapUid, new Vector2(30, 30)));
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(untouched), Is.False);
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(item), Is.False);

            var start = clock.RealTime.Ticks;
            transforms.SetCoordinates(item, new EntityCoordinates(map.Grid.Owner, new Vector2(.25f)));
            var age = em.GetComponent<LooseItemCleanupComponent>(item);
            Assert.That(age.Due, Is.InRange(start + Lifetime, clock.RealTime.Ticks + Lifetime));
            var original = age.Due;
            // Simulate an item that has been lying there for a while, then nudge it.
            age.Due -= TimeSpan.FromHours(2).Ticks;
            for (var i = 0; i < 50; i++)
                transforms.SetCoordinates(item, new EntityCoordinates(map.Grid.Owner, new Vector2(.3f + i / 100f)));
            Assert.That(age.Due, Is.GreaterThanOrEqualTo(original));
            Assert.That(system.ScheduledCount, Is.EqualTo(before + 1));
            var due = age.Due;
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(map.MapUid, new Vector2(60, 60)));
            Assert.That(age.Due, Is.EqualTo(due));
            system.ProcessDue(due - 1);
            Assert.That(em.EntityExists(item), Is.True);
            system.ProcessDue(due);
            Assert.That(em.EntityExists(item), Is.False);
            Assert.That(em.EntityExists(untouched), Is.True);
            Assert.That(system.ScheduledCount, Is.EqualTo(before));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SpaceItemIgnoresLegacyDebrisTimersAndContainerExitStartsSixHours()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var system = em.System<LooseItemCleanupSystem>();
            var space = new EntityCoordinates(map.MapUid, new Vector2(10000));
            var item = em.SpawnEntity("SheetSteel1", space);
            var old = em.EnsureComponent<AgeCleanupComponent>(item);
            old.Kind = AgeCleanupKind.SpaceDebris;
            old.Due = TimeSpan.Zero;
            Assert.That(em.System<SpaceCleanupSystem>().ShouldCleanupSpaceEntity(item), Is.False);
            Assert.That(em.System<AgeCleanupSystem>().IsDue(item), Is.False);
            Assert.That(em.HasComponent<AgeCleanupComponent>(item), Is.False);
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(item), Is.False);
            em.System<SharedTransformSystem>().SetCoordinates(item, new EntityCoordinates(map.MapUid, new Vector2(9999)));
            var first = em.GetComponent<LooseItemCleanupComponent>(item).Due;
            var bag = em.SpawnEntity("ClothingBackpack", map.GridCoords);
            var containers = em.System<SharedContainerSystem>();
            var storage = containers.EnsureContainer<Container>(bag, "cleanup-test");
            Assert.That(containers.Insert(item, storage), Is.True);
            em.System<SharedTransformSystem>().SetCoordinates(bag, new EntityCoordinates(map.Grid.Owner, new Vector2(.4f)));
            var bagDue = em.GetComponent<LooseItemCleanupComponent>(bag).Due;
            system.ProcessDue(Math.Max(first, bagDue));
            Assert.That(em.EntityExists(item), Is.True);
            Assert.That(em.EntityExists(bag), Is.True);
            var clock = pair.Server.ResolveDependency<IGameTiming>();
            var now = clock.RealTime.Ticks;
            Assert.That(containers.Remove(item, storage, destination: space), Is.True);
            var dropped = em.GetComponent<LooseItemCleanupComponent>(item);
            Assert.That(dropped.Due, Is.InRange(now + Lifetime, clock.RealTime.Ticks + Lifetime));
            system.ProcessDue(dropped.Due - 1);
            Assert.That(em.EntityExists(item), Is.True);
            system.ProcessDue(dropped.Due);
            Assert.That(em.EntityExists(item), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ParkingRestartsOnlyMovedItemsAndReservationsAreRecheckedAtExpiry()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var system = em.System<LooseItemCleanupSystem>();
            var transforms = em.System<SharedTransformSystem>();
            var maps = em.System<SharedMapSystem>();
            var untouched = em.SpawnEntity("Crowbar", map.GridCoords);
            var item = em.SpawnEntity("Screwdriver", map.GridCoords);
            transforms.SetCoordinates(item, new EntityCoordinates(map.Grid.Owner, new Vector2(.45f)));
            var age = em.GetComponent<LooseItemCleanupComponent>(item);
            var ship = em.EnsureComponent<ParkingShuttleComponent>(map.Grid);
            var parking = maps.CreateMap(out var id);
            maps.SetPaused(id, true);
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(parking, Vector2.Zero));
            ship.Parked = true;
            system.ProcessDue(age.Due);
            Assert.That(em.EntityExists(item), Is.True);
            age.Due -= TimeSpan.FromHours(5).Ticks;
            transforms.SetCoordinates(map.Grid.Owner, new EntityCoordinates(map.MapUid, Vector2.Zero));
            ship.Parked = false;
            system.OnRecall(map.Grid);
            var next = em.GetComponent<LooseItemRecallComponent>(map.Grid).Earliest;
            system.ProcessDue(next - 1);
            Assert.That(em.EntityExists(item), Is.True);
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(untouched), Is.False);
            em.AddComponent<PersonalStorageReservedComponent>(item);
            system.ProcessDue(next);
            Assert.That(em.EntityExists(item), Is.True);
            em.RemoveComponent<PersonalStorageReservedComponent>(item);
            system.ProcessDue(next + TimeSpan.FromMinutes(1).Ticks);
            Assert.That(em.EntityExists(item), Is.False);
            Assert.That(em.EntityExists(untouched), Is.True);
            em.DeleteEntity(parking);
        });
        await pair.CleanReturnAsync();
    }
}
