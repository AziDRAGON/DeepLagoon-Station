using System;
using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Chemistry.Components;
using Content.Server.Construction;
using Content.Server.Construction.Components;
using Content.Server.Power.Components;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ParkingDispenserTests
{
    [TestCase("BoozeDispenser", "DrinkWineBottleFull", "DrinkGlass", 12)]
    [TestCase("SodaDispenser", "DrinkColaBottleFull", "DrinkGlass", 19)]
    [TestCase("BoozeDispenserEmpty", "DrinkWineBottleFull", "DrinkGlass", 0)]
    [TestCase("SodaDispenserEmpty", "DrinkColaBottleFull", "DrinkGlass", 0)]
    [TestCase("ChemDispenserEmpty", "JugCopper", "Beaker", 0)]
    public async Task ReloadAndDispenseAfterRedemption(string prototype, string source, string output, int stock)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var parking = em.System<ParkingSystem>();
        var slots = em.System<ItemSlotsSystem>();
        var hands = em.System<SharedHandsSystem>();
        var solutions = em.System<SharedSolutionContainerSystem>();
        var grid = map.Grid.Owner;
        EntityUid machine = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.RunMapInit(grid, em.GetComponent<MetaDataComponent>(grid));
            em.SpawnAttachedTo("APCBasic", map.GridCoords);
            em.SpawnAttachedTo("CableApcExtension", map.GridCoords);
            // Filled dispensers came with the ship. Empty units were built after purchase.
            if (stock != 0)
                machine = em.SpawnAttachedTo(prototype, map.GridCoords);
            parking.RegisterPurchasedShip(grid, Guid.NewGuid(), 1000, "", "Captain");
            if (stock == 0)
                machine = em.SpawnAttachedTo(prototype, map.GridCoords);
        });

        for (var cycle = 0; cycle <= 2; cycle++)
        {
            await pair.RunTicksSync(30);
            await pair.Server.WaitAssertion(() =>
            {
                var coords = em.GetComponent<TransformComponent>(machine).Coordinates;
                Assert.That(em.GetComponent<ApcPowerReceiverComponent>(machine).Powered, Is.True);
                var user = em.SpawnAttachedTo("MobHuman", coords);
                var bottle = em.SpawnAttachedTo(source, coords);
                var glass = em.SpawnAttachedTo(output, coords);
                const string beaker = SharedReagentDispenser.OutputSlotName;
                const ReagentDispenserUiKey key = ReagentDispenserUiKey.Key;
                var interaction = em.System<SharedInteractionSystem>();
                Assert.That(hands.TryPickupAnyHand(user, bottle), Is.True);
                Assert.That(interaction.InteractUsing(user, bottle, machine, coords), Is.True, $"Bottle, cycle {cycle}");
                Assert.That(hands.TryPickupAnyHand(user, glass), Is.True);
                Assert.That(interaction.InteractUsing(user, glass, machine, coords), Is.True, $"Glass, cycle {cycle}");
                Assert.That(slots.GetItemOrNull(machine, beaker), Is.EqualTo(glass));
                Assert.That(em.System<SharedUserInterfaceSystem>()
                    .TryGetUiState<ReagentDispenserBoundUserInterfaceState>(machine, key, out var state), Is.True);
                Assert.That(state.Inventory, Has.Count.EqualTo(stock + 1), "Only original stock and the new bottle.");
                var slot = state.Inventory.Single(i => slots.GetItemOrNull(machine, i.StorageSlotId) == bottle).StorageSlotId;
                Assert.That(solutions.TryGetDrainableSolution(bottle, out _, out var from), Is.True);
                Assert.That(solutions.TryGetFitsInDispenser(glass, out _, out var to), Is.True);
                var initial = from.Volume;
                em.EventBus.RaiseLocalEvent(machine, new ReagentDispenserDispenseReagentMessage(slot) { Actor = user, UiKey = key });
                Assert.That(to.Volume.Float(), Is.EqualTo(10));
                Assert.That(from.Volume + to.Volume, Is.EqualTo(initial));

                foreach (var id in new[] { beaker, slot })
                    em.EventBus.RaiseLocalEvent(machine, new ItemSlotButtonPressedEvent(id) { Actor = user, UiKey = key });
                Assert.That(hands.IsHolding(user, glass), Is.True);
                Assert.That(hands.IsHolding(user, bottle), Is.True);
                Assert.That(interaction.InteractUsing(user, bottle, machine, coords), Is.True);
                Assert.That(parking.ExcludedEntities(grid), Does.Contain(bottle));
                em.DeleteEntity(glass);
                em.DeleteEntity(user);

                if (cycle == 2)
                    return;

                var snapshot = parking.FilteredSnapshot(grid, preserveUpgrades: true);
                em.DeleteEntity(grid);
                grid = parking.LoadSnapshot(snapshot);
                parking.PrepareRedemptionEquipment(grid, preserveUpgrades: cycle == 1);
                em.System<SharedTransformSystem>().SetCoordinates(grid,
                    new EntityCoordinates(map.MapUid, new Vector2(10 * (cycle + 1), 0)));
                machine = em.AllEntities<ReagentDispenserComponent>()
                    .Single(e => em.GetComponent<TransformComponent>(e.Owner).GridUid == grid).Owner;
            });
        }
        await pair.Server.WaitPost(() => em.DeleteEntity(grid));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DowngradeKeepsOriginalBottleFromBonusSlot()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var parking = em.System<ParkingSystem>();
            var slots = em.System<ItemSlotsSystem>();
            em.RunMapInit(map.Grid, em.GetComponent<MetaDataComponent>(map.Grid));
            var uid = em.SpawnAttachedTo("SodaDispenser", map.GridCoords);
            parking.RegisterPurchasedShip(map.Grid, Guid.NewGuid(), 1000, "", "Captain");
            var machine = em.GetComponent<MachineComponent>(uid);
            var construction = em.System<ConstructionSystem>();
            em.DeleteEntity(machine.PartContainer.ContainedEntities.Single(p =>
                em.GetComponent<MetaDataComponent>(p).EntityPrototype?.ID == "MatterBinStockPart"));
            var upgrade = em.SpawnAttachedTo("AdvancedMatterBinStockPart", map.GridCoords);
            Assert.That(em.System<SharedContainerSystem>().Insert(upgrade, machine.PartContainer), Is.True);
            construction.RefreshParts(uid, machine);

            var prefix = ReagentDispenserComponent.BaseStorageSlotId;
            var bottle = slots.GetItemOrNull(uid, prefix + 2)!.Value;
            var identity = em.GetComponent<ParkingOriginalComponent>(bottle).Identity;
            Assert.That(slots.TryEject(uid, prefix + 2, null, out _), Is.True);
            Assert.That(slots.TryInsert(uid, prefix + 25, bottle, null), Is.True);
            var snapshot = parking.FilteredSnapshot(map.Grid, preserveUpgrades: true);
            em.DeleteEntity(map.Grid);
            var grid = parking.LoadSnapshot(snapshot);
            uid = em.AllEntities<ReagentDispenserComponent>()
                .Single(e => em.GetComponent<TransformComponent>(e.Owner).GridUid == grid).Owner;
            Assert.That(slots.GetItemOrNull(uid, prefix + 25), Is.Not.Null);
            parking.PrepareRedemptionEquipment(grid, preserveUpgrades: false);
            Assert.That(slots.TryGetSlot(uid, prefix + 25, out _), Is.False);
            var saved = em.AllEntities<ParkingOriginalComponent>().Single(e => e.Comp.Identity == identity
                && em.GetComponent<TransformComponent>(e.Owner).GridUid == grid);
            Assert.That(em.GetComponent<TransformComponent>(saved.Owner).ParentUid, Is.EqualTo(grid));
            em.DeleteEntity(grid);
        });
        await pair.CleanReturnAsync();
    }
}
