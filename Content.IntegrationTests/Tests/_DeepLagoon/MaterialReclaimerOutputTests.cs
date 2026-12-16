using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Server.Cargo.Components;
using Content.Server.Destructible;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Stack;
using Content.Server.Storage.Components;
using Content.Shared.Materials;
using Content.Shared.Stacks;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MaterialReclaimerOutputTests
{
    [Test]
    public async Task MaterialOutputMatchesPrototypeConversionRules()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        await pair.Server.WaitAssertion(() =>
        {
            var storage = em.System<MaterialStorageSystem>();
            var stacks = em.System<StackSystem>();
            var physical = 0;
            var unsupported = new List<string>();
            foreach (var material in prototypes.EnumeratePrototypes<MaterialPrototype>())
            {
                var machine = em.SpawnEntity("MaterialReclaimer", map.GridCoords);
                var id = material.ID;
                if (material.StackEntity is not { } output ||
                    !prototypes.Index(output).TryComp<PhysicalCompositionComponent>(out var composition, em.ComponentFactory) ||
                    !composition.MaterialComposition.TryGetValue(id, out var unit) || unit <= 0)
                {
                    // The original reclaimer neither spawns nor accumulates these materials.
                    Process(em, machine, (id, 1000));
                    Assert.That(storage.GetMaterialAmount(machine, id, localOnly: true), Is.Zero, id);
                    if (material.StackEntity is { } placeholder)
                        Assert.That(Outputs(em, map.MapId, placeholder.Id), Is.Empty, id);
                    em.DeleteEntity(machine);
                    unsupported.Add(id);
                    continue;
                }

                var limit = stacks.GetMaxCount(output);
                Assert.That(limit, Is.Positive, id);
                // Trigger a fractional remainder, then complete it, then repeat at the same drop point.
                var total = 0;
                foreach (var volume in new[] { 2 * unit - 1, 1, unit })
                {
                    Process(em, machine, (id, volume));
                    total += volume;
                    var live = Outputs(em, map.MapId, output.Id);
                    foreach (var uid in live)
                        Assert.That(stacks.GetCount(uid), Is.InRange(1, limit), id);
                    var sheets = live.Sum(uid => stacks.GetCount(uid));
                    var remainder = storage.GetMaterialAmount(machine, id, localOnly: true);
                    Assert.That(remainder, Is.EqualTo(total % unit), id);
                    Assert.That(sheets * unit + remainder, Is.EqualTo(total), id);
                }

                foreach (var uid in Outputs(em, map.MapId, output.Id))
                    em.DeleteEntity(uid);
                em.DeleteEntity(machine);
                physical++;
            }

            Assert.That(physical, Is.Positive);
            TestContext.Progress.WriteLine($"Reclaimer materials: {physical} physical, {unsupported.Count} unsupported ({string.Join(", ", unsupported)}).");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MixedOutputRespectsStackLimitsMovementAndDeletion()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            const string steel = "SheetSteel1";
            var machine = em.SpawnEntity("MaterialReclaimer", map.GridCoords);
            var stacks = em.System<StackSystem>();
            var storage = em.System<MaterialStorageSystem>();
            var limit = stacks.GetMaxCount(steel);
            Process(em, machine, ("Steel", 100));
            var first = Outputs(em, map.MapId, steel).Single();
            int Total() => Outputs(em, map.MapId, steel).Sum(uid => stacks.GetCount(uid));

            Process(em, machine, ("Steel", 150), ("Glass", 50));
            Assert.That(stacks.GetCount(first), Is.EqualTo(2));
            Assert.That(Outputs(em, map.MapId, steel, includeDeleted: true), Has.Count.EqualTo(1),
                "A matching pile must not create even a transient donor.");
            Assert.That(storage.GetMaterialAmount(machine, "Steel"), Is.EqualTo(50));

            em.System<SharedTransformSystem>().SetCoordinates(first, map.GridCoords.Offset(new Vector2(4, 0)));
            Process(em, machine, ("Steel", 50), ("Glass", 50));
            Assert.That(stacks.GetCount(first), Is.EqualTo(2));
            Assert.That(Total(), Is.EqualTo(3));
            Assert.That(Outputs(em, map.MapId, "SheetGlass1").Sum(uid => stacks.GetCount(uid)), Is.EqualTo(1));
            Assert.That(storage.GetMaterialAmount(machine, "Glass"), Is.Zero);

            var second = Outputs(em, map.MapId, steel).Single(uid => uid != first);
            em.QueueDeleteEntity(second);
            Process(em, machine, ("Steel", 100));
            Assert.That(stacks.GetCount(second), Is.EqualTo(1));
            Assert.That(Total(), Is.EqualTo(3));

            var protectedStack = Outputs(em, map.MapId, steel).Single(uid => uid != first);
            em.AddComponent<CraftedPriceComponent>(protectedStack);
            Process(em, machine, ("Steel", 100));
            Assert.That(stacks.GetCount(protectedStack), Is.EqualTo(1));
            Assert.That(Total(), Is.EqualTo(4));

            Process(em, machine, ("Steel", (limit - 2) * 100));
            Process(em, machine, ("Steel", (2 * limit + 3) * 100 + 17));
            Assert.That(Total(), Is.EqualTo(3 * limit + 5));
            Assert.That(storage.GetMaterialAmount(machine, "Steel"), Is.EqualTo(17));
            foreach (var uid in Outputs(em, map.MapId, steel))
                Assert.That(stacks.GetCount(uid), Is.InRange(1, limit));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SimultaneousCompletionsFillTheLastSlotOnlyOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var machines = new EntityUid[2];
        EntityUid original = default;
        await pair.Server.WaitAssertion(() =>
        {
            for (var i = 0; i < machines.Length; i++)
            {
                var machine = em.SpawnEntity("MaterialReclaimer", map.GridCoords);
                machines[i] = machine;
                em.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
                em.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
            }
        });
        await pair.RunSeconds(1);
        await pair.Server.WaitAssertion(() =>
        {
            var point = em.GetComponent<TransformComponent>(machines[0]).Coordinates;
            original = em.SpawnEntity("SheetSteel1", point);
            var stacks = em.System<StackSystem>();
            Assert.That(stacks.GetMaxCount(original), Is.EqualTo(100));
            stacks.SetCount(original, 99);
            foreach (var machine in machines)
            {
                Assert.That(em.GetComponent<TransformComponent>(machine).Coordinates, Is.EqualTo(point));
                var item = em.SpawnEntity("Screwdriver", point);
                Assert.That(em.System<MaterialReclaimerSystem>().TryStartProcessItem(machine, item, predictSound: false), Is.True);
            }

            // Both real operations become due in the same server update.
            Assert.That(em.GetComponent<ActiveMaterialReclaimerComponent>(machines[0]).EndTime,
                Is.EqualTo(em.GetComponent<ActiveMaterialReclaimerComponent>(machines[1]).EndTime));
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(() =>
        {
            var stacks = em.System<StackSystem>();
            var live = Outputs(em, map.MapId, "SheetSteel1");
            Assert.That(stacks.GetCount(original), Is.EqualTo(100));
            Assert.That(live.Select(uid => stacks.GetCount(uid)), Is.EquivalentTo(new[] { 100, 1 }));
            foreach (var machine in machines)
            {
                Assert.That(em.GetComponent<MaterialReclaimerComponent>(machine).ItemsProcessed, Is.EqualTo(1));
                Assert.That(em.System<MaterialStorageSystem>().GetMaterialAmount(machine, "Steel", localOnly: true), Is.Zero);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OverflowOnlyMergesOnTheReclaimerGrid()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = em.System<SharedMapSystem>();
            var xform = em.System<SharedTransformSystem>();
            var stacks = em.System<StackSystem>();
            var center = map.Tile.GridIndices + new Vector2(0.5f, 0.5f);
            var machine = em.SpawnEntity("MaterialReclaimer", new EntityCoordinates(map.Grid, center));
            var point = em.GetComponent<TransformComponent>(machine).Coordinates;
            Assert.That(point.EntityId, Is.EqualTo(map.Grid.Owner));
            var local = em.SpawnEntity("SheetSteel1", point);
            stacks.SetCount(local, 99);

            // Overlap the two grids for this synchronous lookup, before physics separates them.
            var other = maps.CreateGridEntity(map.MapId);
            xform.SetWorldPosition(other, xform.GetWorldPosition(machine) - new Vector2(0.5f, 0.5f));
            maps.SetTile(other, Vector2i.Zero, map.Tile.Tile);
            var foreign = em.SpawnEntity("SheetSteel1", new EntityCoordinates(other, 0.5f, 0.5f));
            Assert.That(em.GetComponent<TransformComponent>(foreign).GridUid, Is.EqualTo(other.Owner));
            Assert.That(em.System<EntityLookupSystem>().GetEntitiesInRange<StackComponent>(point, 0.1f,
                LookupFlags.Dynamic | LookupFlags.Sundries).Any(ent => ent.Owner == foreign), Is.True);

            Process(em, machine, ("Steel", 217));
            Assert.That(stacks.GetCount(foreign), Is.EqualTo(1));
            Assert.That(stacks.GetCount(local), Is.EqualTo(100));
            var outputs = Outputs(em, map.MapId, "SheetSteel1");
            var overflow = outputs.Single(uid => uid != local && uid != foreign);
            Assert.That(em.GetComponent<TransformComponent>(overflow).GridUid, Is.EqualTo(map.Grid.Owner));
            Assert.That(em.GetComponent<TransformComponent>(overflow).GridTraversal, Is.True);
            Assert.That(stacks.GetCount(overflow), Is.EqualTo(1));
            Assert.That(em.System<MaterialStorageSystem>().GetMaterialAmount(machine, "Steel", localOnly: true), Is.EqualTo(17));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task UnknownMaterialIsDiscardedWithoutAffectingRegisteredRemainders()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            const string unknown = "RemovedReclaimerTestMaterial";
            var machine = em.SpawnEntity("MaterialReclaimer", map.GridCoords);
            var storage = em.System<MaterialStorageSystem>();
            Assert.That(storage.TryChangeMaterialAmount(machine, unknown, 123, localOnly: true), Is.True);
            var level = pair.ServerLogHandler.FailureLevel;
            try
            {
                // The original conversion reports the missing prototype as an error.
                pair.ServerLogHandler.FailureLevel = LogLevel.Fatal;
                Process(em, machine, ("Steel", 117));
            }
            finally
            {
                pair.ServerLogHandler.FailureLevel = level;
            }

            Assert.That(storage.GetStoredMaterials((machine, null), localOnly: true).ContainsKey(unknown), Is.False);
            Assert.That(storage.GetMaterialAmount(machine, "Steel", localOnly: true), Is.EqualTo(17));
            var output = Outputs(em, map.MapId, "SheetSteel1").Single();
            Assert.That(em.System<StackSystem>().GetCount(output), Is.EqualTo(1));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RepeatedBatchesPreserveOutputAndSpillOnlyTheRemainingVolume()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid machine = default;
        var total = 0;
        var removed = 0;
        await pair.Server.WaitAssertion(() => machine = em.SpawnEntity("MaterialReclaimer", map.GridCoords));
        for (var batch = 1; batch <= 8; batch++)
        {
            await pair.Server.WaitAssertion(() =>
            {
                var stacks = em.System<StackSystem>();
                for (var i = 0; i < 12; i++)
                {
                    var amount = 37 * (i + 1);
                    Process(em, machine, ("Steel", amount));
                    total += amount;
                }

                if (batch % 3 == 0)
                {
                    var taken = Outputs(em, map.MapId, "SheetSteel1").First();
                    removed += stacks.GetCount(taken) * 100;
                    em.QueueDeleteEntity(taken);
                }
            });
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() =>
            {
                var stacks = em.System<StackSystem>();
                var sheets = Outputs(em, map.MapId, "SheetSteel1").Sum(uid => stacks.GetCount(uid));
                var remainder = em.System<MaterialStorageSystem>().GetMaterialAmount(machine, "Steel", localOnly: true);
                Assert.That(remainder, Is.EqualTo(total % 100));
                Assert.That(sheets * 100 + removed + remainder, Is.EqualTo(total));
            });
        }

        await pair.Server.WaitAssertion(() => em.System<DestructibleSystem>().DestroyEntity(machine));
        await pair.RunTicksSync(5);
        await pair.Server.WaitAssertion(() =>
        {
            var residue = 0;
            var query = em.EntityQueryEnumerator<PhysicalCompositionComponent, MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out _, out var composition, out var meta, out var xform))
            {
                if (meta.EntityPrototype?.ID == "MaterialResidue" && xform.MapID == map.MapId)
                    residue += composition.MaterialComposition.GetValueOrDefault("Steel");
            }
            Assert.That(residue, Is.EqualTo(total % 100));
        });
        await pair.CleanReturnAsync();
    }

    private static void Process(IEntityManager em, EntityUid machine, params (string Id, int Amount)[] materials)
    {
        var item = em.SpawnEntity(null, em.GetComponent<TransformComponent>(machine).Coordinates);
        var composition = em.AddComponent<PhysicalCompositionComponent>(item);
        foreach (var (id, volume) in materials)
            composition.MaterialComposition.Add(id, volume);
        em.System<MaterialReclaimerSystem>().Reclaim(machine, item);
        Assert.That(em.IsQueuedForDeletion(item), Is.True);
    }

    private static List<EntityUid> Outputs(IEntityManager em, MapId map, string prototype, bool includeDeleted = false)
    {
        var results = new List<EntityUid>();
        var query = em.EntityQueryEnumerator<StackComponent, MetaDataComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var meta, out var xform))
        {
            // The reclaimer contains five steel and five plastic sheets as machine parts.
            if ((meta.Flags & MetaDataFlags.InContainer) != 0)
                continue;
            if (meta.EntityPrototype?.ID == prototype && xform.MapID == map && (includeDeleted || !em.IsQueuedForDeletion(uid)))
                results.Add(uid);
        }
        return results;
    }
}
