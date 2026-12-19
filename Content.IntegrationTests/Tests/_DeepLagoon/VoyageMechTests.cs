using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Server._DeepLagoon.Economy;
using Content.Server.Cargo.Components;
using Content.Server.Database;
using Content.Server.Labels;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Server.Storage.Components;
using Content.Shared.Cargo;
using Content.Shared.Cargo.Events;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Stacks;
using Content.Shared.Station.Components;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Content.Server.Cargo.Systems;
using Content.Server.Mech.Systems;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.Mech.Components;
using Content.Shared._DeepLagoon.Voyages;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class VoyageMechTests
{
    [Test]
    public async Task WholeMechsCountOnceAndNeverTakePeople()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var console = e.SpawnEntity("ComputerCargoBounty", map.GridCoords);
            var pallet = e.SpawnEntity("CargoPalletSell", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(pallet);
            var cargo = e.System<CargoSystem>();
            var prototypes = server.ResolveDependency<IPrototypeManager>();
            var civilian = prototypes.Index(new ProtoId<CargoBountyPrototype>("USSPBountyCivilianMech"));
            var military = prototypes.Index(new ProtoId<CargoBountyPrototype>("USSPBountyMilitaryMech"));
            Assert.That(VoyageOrderPolicy.Entries(civilian).Single().Amount, Is.EqualTo(2));
            Assert.That(VoyageOrderPolicy.Entries(military).Single().Amount, Is.EqualTo(2));

            EntityUid Spawn(string id) => e.SpawnEntity(id, map.GridCoords);
            var mechs = e.System<MechSystem>();
            var first = Spawn("MechRipley");
            var wrongClass = Spawn("MechGygax");
            Assert.That(cargo.TradingPalletItems(console), Does.Contain(first));
            Assert.That(cargo.PlanVoyageCargo(console, civilian, out _), Is.False);
            Assert.That(cargo.PlanVoyageCargo(console, military, out _), Is.False);

            var occupied = Spawn("MechRipley");
            var pilot = Spawn("MobHuman");
            Assert.That(mechs.TryInsert(occupied, pilot), Is.True);
            Assert.That(cargo.TradingPalletItems(console), Does.Not.Contain(occupied));
            var equipped = Spawn("MechRipleyBattery");
            var tool = Spawn("MechEquipmentGrabber");
            mechs.InsertEquipment(equipped, tool);
            Assert.That(e.GetComponent<MechComponent>(equipped).BatterySlot.ContainedEntity, Is.Not.Null);
            Assert.That(e.GetComponent<MechComponent>(equipped).EquipmentContainer.ContainedEntities, Does.Contain(tool));
            var containers = e.System<SharedContainerSystem>();
            var box = Spawn("CrateGenericSteel");
            Assert.That(containers.TryGetContainer(tool, "item-container", out var hold), Is.True);
            Assert.That(containers.Insert(box, hold!), Is.True);
            var contents = e.GetComponent<EntityStorageComponent>(box).Contents;
            var passenger = Spawn("MobHuman");
            Assert.That(containers.Insert(passenger, contents), Is.True);
            Assert.That(cargo.PlanVoyageCargo(console, civilian, out _), Is.False);
            e.System<MobStateSystem>().ChangeMobState(passenger, MobState.Dead);
            Assert.That(cargo.TradingPalletItems(console), Does.Not.Contain(equipped));
            Assert.That(cargo.PlanVoyageCargo(console, civilian, out _), Is.False);
            Assert.That(contents.ContainedEntities, Does.Contain(passenger));
            Assert.That(containers.TryRemoveFromContainer(passenger, force: true), Is.True);
            // Removing a passenger from a nested crate can leave them inside the outer hold.
            e.System<SharedTransformSystem>().SetCoordinates(passenger,
                new EntityCoordinates(map.MapUid, new System.Numerics.Vector2(30, 30)));
            var cargoItem = Spawn("MechGygax");
            Assert.That(containers.Insert(cargoItem, contents), Is.True);
            Assert.That(cargo.PlanVoyageCargo(console, military, out _), Is.False);
            Assert.That(containers.TryRemoveFromContainer(cargoItem, force: true), Is.True);
            e.DeleteEntity(cargoItem);
            Assert.That(containers.Insert(Spawn("SheetSteel1"), contents), Is.True);
            Assert.That(cargo.TradingPalletItems(console), Does.Contain(equipped));
            Assert.That(cargo.PlanVoyageCargo(console, civilian, out var plan), Is.True);
            Assert.That(plan.Keys, Is.EquivalentTo(new[] { first, equipped }));
            Assert.That(plan.Values, Is.All.EqualTo(1));
            Assert.That(cargo.PlanVoyageCargo(console, civilian, out _, plan), Is.False);
            var combat = Spawn("MechGygaxBattery");
            Assert.That(cargo.PlanVoyageCargo(console, military, out var militaryPlan), Is.True);
            Assert.That(militaryPlan.Keys, Is.EquivalentTo(new[] { wrongClass, combat }));
            Assert.That(e.GetComponent<MechComponent>(occupied).PilotSlot.ContainedEntity, Is.EqualTo(pilot));
        });
        await pair.CleanReturnAsync();
    }

    // Forward the real payment, but remove the grid before CargoSystem can observe its result,
    // even when the test database returns an already completed task.
    [Robust.Shared.Analyzers.Virtual]
    public class PaymentHook : DispatchProxy
    {
        public IServerDbManager Database = default!;
        public Action OnPayment = default!;

        public bool Reject;
        public ITaskManager WaitBeforeQueue = null!;

        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (Reject && method.Name == nameof(IServerDbManager.PayProcurementAsync))
            {
                OnPayment();
                return Task.FromResult(new EconomyPayment(((EconomyProcurement)args[0]).Operation, false, false, 0, "sale_quote_changed"));
            }
            var result = method.Invoke(Database, args);
            if (method.Name == nameof(IServerDbManager.PayProcurementAsync))
            {
                // Queue deletion only once the real result can be consumed in this same tick.
                WaitBeforeQueue?.BlockWaitOnTask((Task<EconomyPayment>)result);
                OnPayment();
            }
            return result;
        }
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    [TestCase(true, true, true, true)]
    [TestCase(true, true, true, false, true, TestName = "LabelledMechsAreSoldTogetherForOneReward_queue_paid")]
    [TestCase(true, true, true, true, true, TestName = "LabelledMechsAreSoldTogetherForOneReward_queue_rejected")]
    public async Task LabelledMechsAreSoldTogetherForOneReward(bool personal, bool industrial, bool removeGrid, bool reject = false, bool queue = false)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        var player = await server.AddDummySession("mech_supplier");
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => preferences.TryGetCachedPreferences(player.UserId, out _));
        var cargo = e.System<CargoSystem>();
        var economy = e.System<SectorEconomySystem>();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(CargoSystem).GetField(name, flags)!.GetValue(cargo)!;
        EntityUid actor = default, console = default, station = default, first = default, second = default;
        EntityUid Spawn(string id) => e.SpawnEntity(id, map.GridCoords);
        var payload = new List<EntityUid>();
        var model = industrial ? "MechRipley" : "MechGygax";
        var reward = industrial ? 150000L : 200000L;
        StationCargoBountyDatabaseComponent database = null!;
        CargoBountyData order = default;
        long Credits() => e.EntityQuery<StackComponent, TransformComponent>()
            .Where(s => s.Item1.StackTypeId == "Credit" &&
                (removeGrid ? s.Item2.MapUid == map.MapUid : s.Item2.GridUid == map.Grid.Owner))
            .Sum(s => (long)s.Item1.Count);
        EntityCoordinates Center(int x) => new(map.Grid, x + 0.5f, 0.5f);
        EntityUid Labelled(string id, EntityUid issuer, int pad)
        {
            var mech = e.SpawnEntity(id, Center(pad));
            var label = Spawn("PaperCargoBountyManifest");
            cargo.SetupBountyLabel(label, issuer, order);
            Assert.That(e.System<ItemSlotsSystem>().TryInsert(mech, LabelSystem.ContainerName, label, null), Is.True);
            return mech;
        }

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, personal);
            if (removeGrid)
                e.System<SharedTransformSystem>().SetWorldPosition(map.Grid.Owner, new System.Numerics.Vector2(12, -9));
            station = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.AddComponent<StationDataComponent>(station);
            e.System<StationSystem>().AddGridToStation(station, map.Grid);
            database = e.AddComponent<StationCargoBountyDatabaseComponent>(station);
            Assert.That(cargo.TryAddBounty(station, industrial ? "USSPBountyCivilianMech" : "USSPBountyMilitaryMech", database), Is.True);
            order = database.Bounties.Single();
            database.MaxBounties = 0;
            // The economy can advance physics while loading. Keep the supplier, console and
            // each hull on separate tiles so a collision cannot push a mech off the grid.
            var maps = e.System<SharedMapSystem>();
            foreach (var x in new[] { -1, 1, 2, 3 })
                maps.SetTile(map.Grid, new Robust.Shared.Maths.Vector2i(x, 0), map.Tile.Tile);
            actor = e.SpawnEntity("MobHumanDummy", Center(-1));
            server.PlayerMan.SetAttachedEntity(player, actor);
            console = e.SpawnEntity("ComputerPalletConsoleNFNormalMarket", Center(0));
            var power = e.GetComponent<ApcPowerReceiverComponent>(console);
            power.NeedsPower = false;
            power.Powered = true;
            var transforms = e.System<SharedTransformSystem>();
            transforms.AnchorEntity(console);
            for (var pad = 1; pad <= 3; pad++)
                transforms.AnchorEntity(e.SpawnEntity("CargoPalletSell", Center(pad)));
            e.System<SharedUserInterfaceSystem>().OpenUi(console, CargoPalletConsoleUiKey.Sale, actor);
            first = Labelled(model + "Battery", station, 1);
            var mech = e.GetComponent<MechComponent>(first);
            Assert.That(mech.BatterySlot.ContainedEntity, Is.Not.Null);
            payload.Add(mech.BatterySlot.ContainedEntity!.Value);
            if (!industrial) return;

            var containers = e.System<SharedContainerSystem>();
            for (var i = 0; i < 2; i++)
            {
                var clamp = Spawn("MechEquipmentGrabber");
                e.System<MechSystem>().InsertEquipment(first, clamp);
                Assert.That(mech.EquipmentContainer.ContainedEntities, Does.Contain(clamp));
                var crate = Spawn("CrateGenericSteel");
                var item = Spawn("SheetSteel1");
                Assert.That(containers.TryGetContainer(clamp, "item-container", out var hold), Is.True);
                Assert.That(containers.Insert(crate, hold!), Is.True);
                Assert.That(containers.Insert(item, e.GetComponent<EntityStorageComponent>(crate).Contents), Is.True);
                payload.AddRange([clamp, crate, item]);
            }
        });

        if (personal)
        {
            await PoolManager.WaitUntil(server, () => economy.Ready);
            var db = server.ResolveDependency<IServerDbManager>();
            var tasks = server.ResolveDependency<ITaskManager>();
            await server.WaitAssertion(() =>
            {
                var epoch = Guid.NewGuid();
                var start = SectorEconomySystem.UtcNow + 1000;
                for (var minute = 0; minute <= 60; minute++)
                {
                    var sample = db.SampleSectorEconomyAsync(epoch, start + minute * 60000L, 30, economy.Policy, []);
                    tasks.BlockWaitOnTask(sample);
                    sample.GetAwaiter().GetResult();
                }
            });
        }

        async Task Sell(Guid quote = default)
        {
            await server.WaitAssertion(() => e.EventBus.RaiseLocalEvent(console, new CargoPalletSellMessage(quote) { Actor = actor }));
            if (personal)
                await PoolManager.WaitUntil(server, () => !Field<HashSet<EntityUid>>("_economyConsoles").Contains(console));
        }

        await server.WaitAssertion(() => Assert.That(cargo.TradingPalletItems(console), Does.Contain(first)));
        await Sell();
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(first), Is.True);
            Assert.That(database.History, Is.Empty);
            if (!personal)
            {
                var wrong = Labelled(industrial ? "MechGygax" : "MechRipley", station, 2);
                var foreign = Labelled(model, e.SpawnEntity(null, MapCoordinates.Nullspace), 3);
                e.EventBus.RaiseLocalEvent(console, new CargoPalletSellMessage());
                Assert.That(new[] { first, wrong, foreign }.All(uid => e.EntityExists(uid)), Is.True);
                e.DeleteEntity(wrong);
                e.DeleteEntity(foreign);
            }
            second = Labelled(industrial ? "MechRipleyBattery" : "MechDurandBattery", station, 2);
            Assert.That(cargo.PlanVoyageCargo(console, server.ResolveDependency<IPrototypeManager>().Index(order.Bounty), out _), Is.False);
            if (personal) return;

            var pilot = Spawn("MobHuman");
            var mechs = e.System<MechSystem>();
            Assert.That(mechs.TryInsert(second, pilot), Is.True);
            e.EventBus.RaiseLocalEvent(console, new CargoPalletSellMessage());
            Assert.That(e.GetComponent<MechComponent>(second).PilotSlot.ContainedEntity, Is.EqualTo(pilot));
            Assert.That(e.EntityExists(first), Is.True);
            Assert.That(mechs.TryEject(second), Is.True);
            var excess = Labelled(model, station, 3);
            e.EventBus.RaiseLocalEvent(console, new CargoPalletSellMessage());
            Assert.That(new[] { first, second, excess }.All(uid => e.EntityExists(uid)), Is.True);
            e.DeleteEntity(excess);
            Assert.That(cargo.TakeVoyageBounty(station, order), Is.True);
            e.EventBus.RaiseLocalEvent(console, new CargoPalletSellMessage());
            Assert.That(e.EntityExists(first) && e.EntityExists(second), Is.True);
            cargo.RestoreVoyageBounty(station, order);
        });

        EntityUid passenger = default;
        if (industrial)
        {
            await server.WaitAssertion(() =>
            {
                var crate = payload[2];
                var contents = e.GetComponent<EntityStorageComponent>(crate).Contents;
                passenger = Spawn("MobHuman");
                Assert.That(e.System<SharedContainerSystem>().Insert(passenger, contents), Is.True);
                e.System<MobStateSystem>().ChangeMobState(passenger, MobState.Dead);
            });
            await Sell();
            await server.WaitAssertion(() =>
            {
                Assert.That(e.EntityExists(first) && e.EntityExists(second), Is.True);
                Assert.That(e.GetComponent<EntityStorageComponent>(payload[2]).Contents.ContainedEntities, Does.Contain(passenger));
                Assert.That(database.History, Is.Empty);
                if (personal) Assert.That(Field<IDictionary>("_saleQuotes").Count, Is.Zero);
                var containers = e.System<SharedContainerSystem>();
                Assert.That(containers.TryRemoveFromContainer(passenger, force: true), Is.True);
                e.System<SharedTransformSystem>().SetCoordinates(passenger,
                    new EntityCoordinates(map.MapUid, new System.Numerics.Vector2(30, 30)));
            });
        }

        Guid confirmation = default;
        long expected = reward;
        void ReadQuote()
        {
            var component = e.GetComponent<CargoPalletConsoleComponent>(console);
            var read = typeof(CargoSystem).GetMethod("ReadPalletAppraisal", flags)!;
            var task = (Task<CargoPalletSaleQuote>)read.Invoke(cargo, [console, component, actor])!;
            server.ResolveDependency<ITaskManager>().BlockWaitOnTask(task);
            var appraisal = task.GetAwaiter().GetResult();
            Assert.That(appraisal.Error, Is.Empty);
            Assert.That(appraisal.Count, Is.EqualTo(2));
            confirmation = appraisal.Quote;
            Assert.That(confirmation, Is.Not.EqualTo(Guid.Empty));
            expected = appraisal.Payment;
            Assert.That(expected, Is.InRange(1L, reward));
            Assert.That(e.EntityExists(first) && e.EntityExists(second), Is.True);
        }
        if (personal)
        {
            await server.WaitAssertion(() => ReadQuote());
            if (industrial)
            {
                // Both changes keep the order price identical. Neither may reuse the old approval.
                await server.WaitAssertion(() =>
                {
                    var item = Spawn("SheetSteel1");
                    var containers = e.System<SharedContainerSystem>();
                    Assert.That(containers.TryGetContainer(payload[1], "item-container", out var hold), Is.True);
                    Assert.That(containers.Insert(item, hold!), Is.True);
                    payload.Add(item);
                });
                await Sell(confirmation);
                await server.WaitAssertion(() =>
                {
                    Assert.That(e.EntityExists(payload[^1]), Is.True);
                    Assert.That(database.History, Is.Empty);
                    Assert.That(Credits(), Is.Zero);
                    ReadQuote();
                    e.System<Content.Server.Stack.StackSystem>().SetCount(payload[^1], 2);
                });
                await Sell(confirmation);
                await server.WaitAssertion(() =>
                {
                    Assert.That(e.EntityExists(payload[^1]), Is.True);
                    Assert.That(database.History, Is.Empty);
                    Assert.That(Credits(), Is.Zero);
                    ReadQuote();
                });
            }
            // A changed shipment must invalidate confirmation without consuming the other hull.
            EntityUid pilot = default;
            await server.WaitAssertion(() =>
            {
                pilot = Spawn("MobHuman");
                Assert.That(e.System<MechSystem>().TryInsert(second, pilot), Is.True);
            });
            await Sell(confirmation);
            await server.WaitAssertion(() =>
            {
                Assert.That(e.GetComponent<MechComponent>(second).PilotSlot.ContainedEntity, Is.EqualTo(pilot));
                Assert.That(e.EntityExists(first), Is.True);
                Assert.That(database.History, Is.Empty);
                Assert.That(Credits(), Is.Zero);
                Assert.That(e.System<MechSystem>().TryEject(second), Is.True);
                if (removeGrid)
                    e.System<SharedTransformSystem>().SetCoordinates(pilot,
                        new EntityCoordinates(map.MapUid, new System.Numerics.Vector2(25, 25)));
            });
            await server.WaitAssertion(() => ReadQuote());
        }
        EntityUid escrow = default;
        var salePosition = System.Numerics.Vector2.Zero;
        var payments = 0;
        if (removeGrid)
        {
            var dbField = typeof(CargoSystem).GetField("_economyDb", flags)!;
            var original = Field<IServerDbManager>("_economyDb");
            await server.WaitAssertion(() =>
            {
                var transforms = e.System<SharedTransformSystem>();
                salePosition = transforms.GetWorldPosition(console);
                var proxy = DispatchProxy.Create<IServerDbManager, PaymentHook>();
                var hook = (PaymentHook)proxy;
                hook.Database = original;
                hook.Reject = reject;
                if (queue)
                    hook.WaitBeforeQueue = server.ResolveDependency<ITaskManager>();
                hook.OnPayment = () =>
                {
                    if (++payments != 1) return;
                    var parent = e.GetComponent<TransformComponent>(first).ParentUid;
                    if (parent == map.Grid.Owner || parent != e.GetComponent<TransformComponent>(second).ParentUid)
                        return;
                    escrow = parent;
                    transforms.SetCoordinates(actor, new EntityCoordinates(map.MapUid, new System.Numerics.Vector2(20, 20)));
                    if (queue)
                        e.QueueDeleteEntity(map.Grid.Owner);
                    else
                        e.DeleteEntity(map.Grid.Owner);
                };
                dbField.SetValue(cargo, proxy);
            });
            try
            {
                await Sell(confirmation);
            }
            finally
            {
                await server.WaitAssertion(() => dbField.SetValue(cargo, original));
            }
            await server.WaitRunTicks(2);
            await server.WaitAssertion(() =>
            {
                Assert.That(payments, Is.EqualTo(1));
                Assert.That(escrow, Is.Not.EqualTo(default(EntityUid)));
                Assert.That(e.EntityExists(escrow) || e.EntityExists(console) || e.EntityExists(map.Grid.Owner), Is.False);
                Assert.That(Field<IDictionary>("_economySales").Count, Is.Zero);
                Assert.That(Field<HashSet<(EntityUid, string)>>("_economyBounties"), Does.Not.Contain((station, order.Id)));
                if (reject)
                {
                    foreach (var mech in new[] { first, second })
                    {
                        var restored = e.GetComponent<TransformComponent>(mech);
                        Assert.That(restored.ParentUid, Is.EqualTo(map.MapUid));
                        Assert.That(System.Numerics.Vector2.Distance(restored.LocalPosition, salePosition), Is.LessThan(0.001f));
                    }
                    Assert.That(payload.All(uid => e.EntityExists(uid)), Is.True);
                    Assert.That(e.EntityExists(passenger), Is.True);
                    Assert.That(database.History, Is.Empty);
                    Assert.That(Credits(), Is.Zero);
                    return;
                }
                var payout = e.EntityQuery<StackComponent, TransformComponent>()
                    .Single(s => s.Item1.StackTypeId == "Credit" && s.Item2.MapUid == map.MapUid);
                Assert.That(payout.Item2.ParentUid, Is.EqualTo(map.MapUid));
                Assert.That(System.Numerics.Vector2.Distance(payout.Item2.LocalPosition, salePosition), Is.LessThan(0.001f));
            });
        }
        else
            await Sell(confirmation);
        if (reject)
        {
            await pair.CleanReturnAsync();
            return;
        }
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(first) || e.EntityExists(second), Is.False);
            if (industrial) Assert.That(e.EntityExists(passenger), Is.True);
            foreach (var uid in payload)
                Assert.That(e.EntityExists(uid), Is.False, $"Delivered payload {uid} must not fall onto the floor");
            Assert.That(database.Bounties, Is.Empty);
            Assert.That(database.History, Has.Count.EqualTo(1));
            Assert.That(Credits(), Is.EqualTo(expected));
            Assert.That(cargo.TakeVoyageBounty(station, order), Is.False);
        });
        if (removeGrid)
            await server.WaitAssertion(() =>
            {
                typeof(CargoSystem).GetField("_nextEconomyRetry", flags)!.SetValue(cargo, TimeSpan.Zero);
                typeof(CargoSystem).GetMethod("UpdateEconomySales", flags)!.Invoke(cargo, null);
            });
        else
            await Sell(confirmation);
        await server.WaitAssertion(() =>
        {
            Assert.That(database.History, Has.Count.EqualTo(1));
            Assert.That(Credits(), Is.EqualTo(expected));
        });
        await pair.CleanReturnAsync();
    }
}
