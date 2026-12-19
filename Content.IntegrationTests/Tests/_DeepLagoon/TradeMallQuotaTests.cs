using Content.Server._Crescent.Dispenser;
using Content.Server.Cargo.Components;
using Content.Server.Lathe;
using Content.Server.Lathe.Components;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Stack;
using Content.Server.VendingMachines;
using Content.Shared._Crescent.Dispenser;
using Content.Shared._Mono.Economy;
using Content.Shared._Mono.Economy.Components;
using Content.Shared.Interaction;
using Content.Shared.Lathe;
using Content.Shared.Research.Prototypes;
using Content.Shared.Stacks;
using Content.Shared.VendingMachines;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class TradeMallQuotaTests
{
    [Test]
    public async Task MachinesApplySeparateQuotasToThePlayerAndDiscountOnlyCraftedCrates()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var player = await server.AddDummySession("trade_mall_player");
        var other = await server.AddDummySession("trade_mall_other_player");
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () =>
            preferences.TryGetCachedPreferences(player.UserId, out _) &&
            preferences.TryGetCachedPreferences(other.UserId, out _));

        await server.WaitAssertion(() =>
        {
            var e = server.EntMan;
            var buyer = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            Assert.That(server.PlayerMan.SetAttachedEntity(player, buyer), Is.True);
            var otherBuyer = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            Assert.That(server.PlayerMan.SetAttachedEntity(other, otherBuyer), Is.True);

            var stacks = e.System<StackSystem>();
            var containers = e.System<SharedContainerSystem>();
            var cash = e.System<SharedCreditReceiverSystem>();
            var vending = e.System<VendingMachineSystem>();
            var vendor = e.SpawnEntity("VendingMachineTraderTradeMall", map.GridCoords);
            var secondVendor = e.SpawnEntity("VendingMachineTraderTradeMall", map.GridCoords);

            (VendingMachineComponent Component, ApcPowerReceiverComponent Power) PrepareVendor(EntityUid machine)
            {
                var power = e.GetComponent<ApcPowerReceiverComponent>(machine);
                power.NeedsPower = false;
                power.Powered = true;
                var receiver = e.GetComponent<CreditReceiverComponent>(machine);
                var payment = stacks.Spawn(3000000, "Credit", map.GridCoords);
                Assert.That(containers.Insert(payment, receiver.CashSlot.ContainerSlot!), Is.True);
                return (e.GetComponent<VendingMachineComponent>(machine), power);
            }

            var (vendorComponent, power) = PrepareVendor(vendor);
            var (secondVendorComponent, _) = PrepareVendor(secondVendor);
            const string equipment = "TradeGoodEquipment";

            // A request that cannot eject must leave room for all 50 successful purchases.
            power.NeedsPower = true;
            power.Powered = false;
            vending.AuthorizedVend(vendor, buyer, InventoryType.Regular, equipment, vendorComponent);
            Assert.That(vendorComponent.Ejecting, Is.False);
            power.NeedsPower = false;
            power.Powered = true;

            for (var i = 0; i < 50; i++)
            {
                var item = i % 2 == 0 ? equipment : "TradeGoodWeaponParts";
                vending.AuthorizedVend(vendor, buyer, InventoryType.Regular, item, vendorComponent);
                Assert.That(vendorComponent.NextItemToEject, Is.EqualTo(item));
                vending.Update(vendorComponent.EjectDelay + 0.1f);
            }

            // Changing body or using another copy of the vending machine keeps the same quota.
            var seller = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            Assert.That(server.PlayerMan.SetAttachedEntity(player, seller), Is.True);
            var beforeDenial = cash.GetCashBalance(secondVendor);
            vending.AuthorizedVend(secondVendor, seller, InventoryType.Regular, equipment, secondVendorComponent);
            Assert.That(secondVendorComponent.Ejecting, Is.False);
            Assert.That(cash.GetCashBalance(secondVendor), Is.EqualTo(beforeDenial));

            const string manifest = "PaperWrittenDispenserTradeMallRequesting";
            vending.AuthorizedVend(secondVendor, seller, InventoryType.Regular, manifest, secondVendorComponent);
            Assert.That(secondVendorComponent.NextItemToEject, Is.EqualTo(manifest));
            vending.Update(secondVendorComponent.EjectDelay + 0.1f);
            vending.AuthorizedVend(secondVendor, otherBuyer, InventoryType.Regular, equipment, secondVendorComponent);
            Assert.That(secondVendorComponent.NextItemToEject, Is.EqualTo(equipment));
            vending.Update(secondVendorComponent.EjectDelay + 0.1f);

            var chute = e.SpawnEntity("CargoChuteTradeMall", map.GridCoords);
            var secondChute = e.SpawnEntity("CargoChuteTradeMall", map.GridCoords);
            var dispenser = e.System<DispenserSystem>();
            var chuteComponent = e.GetComponent<DispenserComponent>(chute);
            const string chemicals = "TradeGoodChemicalSupplies";

            void Offer(EntityUid machine, EntityUid user, EntityUid crate)
            {
                e.EventBus.RaiseLocalEvent(machine, new InteractUsingEvent(user, crate, machine, map.GridCoords));
            }

            EntityUid FindOutput<T>(string id) where T : IComponent
            {
                EntityUid? found = null;
                var query = e.EntityQueryEnumerator<T, MetaDataComponent>();
                while (query.MoveNext(out var uid, out _, out var meta))
                {
                    if (meta.EntityPrototype?.ID != id || e.IsQueuedForDeletion(uid))
                        continue;

                    Assert.That(found, Is.Null, $"Expected a single {id}");
                    found = uid;
                }

                Assert.That(found, Is.Not.Null, $"Expected {id} to be dispensed");
                return found!.Value;
            }

            void CheckPayout(string cashPrototype, int amount)
            {
                dispenser.Update(chuteComponent.DispenseTime + 0.1f);
                var payout = FindOutput<StackComponent>(cashPrototype);
                Assert.That(stacks.GetCount(payout), Is.EqualTo(amount));
                e.DeleteEntity(payout);
            }

            for (var i = 0; i < 50; i++)
            {
                var crate = e.SpawnEntity(chemicals, map.GridCoords);
                Offer(chute, seller, crate);
                Assert.That(e.IsQueuedForDeletion(crate), Is.True);
                CheckPayout("SpaceCash5000", 5000);
            }

            var uncrafted = e.SpawnEntity(chemicals, map.GridCoords);
            Offer(secondChute, seller, uncrafted);
            Assert.That(e.IsQueuedForDeletion(uncrafted), Is.False);
            Assert.That(e.GetComponent<DispenserComponent>(secondChute).Dispensing, Is.False);

            var lathe = e.SpawnEntity("Autolathe", map.GridCoords);
            var latheComponent = e.GetComponent<LatheComponent>(lathe);
            var recipe = server.ResolveDependency<IPrototypeManager>().Index<LatheRecipePrototype>(chemicals);
            foreach (var amount in new[] { 2500, 1666, 1250 })
            {
                latheComponent.CurrentRecipe = recipe;
                var producing = e.EnsureComponent<LatheProducingComponent>(lathe);
                producing.Actor = otherBuyer;
                e.System<LatheSystem>().FinishProducing(lathe, latheComponent, producing);
                var crafted = FindOutput<CraftedPriceComponent>(chemicals);
                Offer(chute, seller, crafted);
                Assert.That(e.IsQueuedForDeletion(crafted), Is.True);
                Offer(secondChute, seller, crafted);
                Assert.That(e.GetComponent<DispenserComponent>(secondChute).Dispensing, Is.False);
                CheckPayout("SpaceCash5000", amount);
            }

            Offer(secondChute, otherBuyer, uncrafted);
            Assert.That(e.IsQueuedForDeletion(uncrafted), Is.True);
            CheckPayout("SpaceCash5000", 5000);
        });
        await server.RemoveDummySession(player);
        await server.RemoveDummySession(other);
        await pair.CleanReturnAsync();
    }
}
