#nullable enable annotations

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Economy;
using Content.Server._DeepLagoon.Procurement;
using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Database;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Shared.Cargo;
using Content.Shared.Cargo.Events;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Stacks;
using Content.Shared.Station.Components;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class GuaranteedProcurementTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Complete<T>(ITaskManager tasks, Task<T> task)
    { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;

    [TestCase("catalog", 1.25f)]
    [TestCase("catalog", .70f)]
    [TestCase("loose", 1f)]
    [TestCase("nested", 1f)]
    [TestCase("funded", 1f)]
    [TestCase("partial", 1f)]
    [TestCase("changed", 1f)]
    [TestCase("reject-intact", 1f)]
    [TestCase("reject-grid", 1f)]
    [TestCase("reject-queued-box", 1f)]
    [TestCase("reject-queued-outer", 1f)]
    public async Task GuaranteedLootIsPaidOnceAtTheConsolePriceAndUnfundedGoodsArePreserved(string scenario, float modifier)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server; var e = server.EntMan; var map = await pair.CreateTestMap();
        var player = await server.AddDummySession("guaranteed_supplier");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(player.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>(); var tasks = server.ResolveDependency<ITaskManager>();
        var cargo = e.System<CargoSystem>(); var economy = e.System<SectorEconomySystem>();
        var containers = e.System<SharedContainerSystem>();
        EntityUid actor = default, console = default;
        CargoPalletConsoleComponent component = null!;
        var slot = prefs.GetPreferences(player.UserId).SelectedCharacterIndex;
        EconomyAccount before = null!;
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true);
            var station = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.AddComponent<StationDataComponent>(station);
            e.System<StationSystem>().AddGridToStation(station, map.Grid);
            actor = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            server.PlayerMan.SetAttachedEntity(player, actor);
            console = e.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords);
            e.GetComponent<MarketModifierComponent>(console).Mod = modifier;
            component = e.GetComponent<CargoPalletConsoleComponent>(console);
            var power = e.GetComponent<ApcPowerReceiverComponent>(console); power.NeedsPower = false; power.Powered = true;
            var pallet = e.SpawnEntity("CargoPalletSell", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(console); e.System<SharedTransformSystem>().AnchorEntity(pallet);
            e.System<SharedUserInterfaceSystem>().OpenUi(console, CargoPalletConsoleUiKey.Sale, actor);
        });
        await PoolManager.WaitUntil(server, () => economy.Ready);
        await server.WaitAssertion(() =>
        {
            if (scenario is "funded" or "partial")
            {
                if (scenario == "partial") server.CfgMan.SetCVar(SectorEconomyCVars.HourlyPerPlayer, 500);
                var now = SectorEconomySystem.UtcNow + 1000; var epoch = Guid.NewGuid();
                for (var minute = 0; minute <= 60; minute++)
                    Complete(tasks, db.SampleSectorEconomyAsync(epoch, now + minute * 60000L, scenario == "partial" ? 1 : 30, economy.Policy, []));
            }
            before = Complete(tasks, db.ReadEconomyAccountAsync(player.UserId.UserId, slot));
        });
        async Task Request(Guid quote)
        {
            await server.WaitAssertion(() => typeof(CargoSystem).GetMethod("BeginEconomySale", Flags)!
                .Invoke(cargo, [console, component, actor, quote]));
            await PoolManager.WaitUntil(server, () => !Field<HashSet<EntityUid>>(cargo, "_economyConsoles").Contains(console));
        }
        async Task<(Guid Id, long Payment)> Quote()
        {
            await Request(Guid.Empty);
            (Guid, long) result = default;
            await server.WaitAssertion(() =>
            {
                var pending = Field<IDictionary>(cargo, "_saleQuotes").Values.Cast<object>().Single();
                result = ((Guid)pending.GetType().GetProperty("Id")!.GetValue(pending)!,
                    (long)pending.GetType().GetProperty("Payment")!.GetValue(pending)!);
            });
            return result;
        }
        long Cash() => e.EntityQuery<StackComponent>().Where(stack => stack.StackTypeId == "Credit").Sum(stack => (long)stack.Count);
        EconomyAccount Account() => Complete(tasks, db.ReadEconomyAccountAsync(player.UserId.UserId, slot));

        if (scenario == "catalog")
        {
            string[] loot = ["NpcStationAiRammer", "NpcStationAiAttackerSmart", "TreasureDatadiskEncrypted",
                "TreasureHardDiskDrive", "TreasureFlopDiskDrive", "TreasureCDDrive", "TreasureCPUSupercharged", "TreasureSampleTube"];
            foreach (var prototype in loot)
            {
                EntityUid item = default; long expected = 0;
                await server.WaitAssertion(() =>
                {
                    item = e.SpawnEntity(prototype, map.GridCoords);
                    e.System<SharedTransformSystem>().Unanchor(item);
                    Assert.That(e.HasComponent<GuaranteedProcurementComponent>(item), Is.True, prototype);
                    expected = (long)(e.System<PricingSystem>().GetPrice(item) * modifier);
                });
                var quote = await Quote();
                await server.WaitAssertion(() => { Assert.That(quote.Payment, Is.EqualTo(expected), prototype); Assert.That(e.EntityExists(item), Is.True); });
                await Request(quote.Id);
                await Request(quote.Id);
                await server.WaitAssertion(() =>
                {
                    Assert.That(e.EntityExists(item) && !e.IsQueuedForDeletion(item), Is.False);
                    Assert.That(Cash(), Is.EqualTo(expected), prototype);
                    var account = Account();
                    Assert.That(account.Bank, Is.EqualTo(before.Bank));
                    Assert.That(account.Finance.Spent, Is.EqualTo(before.Finance.Spent));
                    Assert.That(account.Finance.ProtectedPayments, Is.Empty);
                    foreach (var cash in e.EntityQuery<StackComponent>().Where(stack => stack.StackTypeId == "Credit").ToArray()) e.DeleteEntity(cash.Owner);
                });
            }
        }
        else
        {
            var reject = scenario.StartsWith("reject-", StringComparison.Ordinal);
            EntityUid loot = default, ordinary = default, disk = default, outer = default, inner = default;
            BaseContainer? box = null;
            await server.WaitAssertion(() =>
            {
                loot = e.SpawnEntity("TreasureDatadiskEncrypted", map.GridCoords);
                ordinary = e.SpawnEntity("SheetPlastitanium1", map.GridCoords);
                disk = e.SpawnEntity("ResearchDisk10000", map.GridCoords);
                Assert.That(e.HasComponent<GuaranteedProcurementComponent>(disk), Is.False);
                if (reject || scenario is "nested" or "funded" or "changed" or "partial")
                {
                    outer = e.SpawnEntity("CrateGenericSteel", map.GridCoords);
                    inner = e.SpawnEntity("CrateGenericSteel", map.GridCoords);
                    var outside = containers.EnsureContainer<Container>(outer, "t38-outer");
                    box = containers.EnsureContainer<Container>(inner, "t38-inner");
                    Assert.That(containers.Insert(inner, outside), Is.True);
                    foreach (var item in new[] { loot, ordinary, disk }) Assert.That(containers.Insert(item, box), Is.True);
                }
            });
            CargoPalletSaleQuote appraisal = null!;
            await server.WaitAssertion(() =>
            {
                var read = typeof(CargoSystem).GetMethod("ReadPalletAppraisal", Flags)!;
                appraisal = Complete(tasks, (Task<CargoPalletSaleQuote>)read.Invoke(cargo, [console, component, actor])!);
                Assert.That(appraisal.Error, Is.Empty);
                Assert.That(appraisal.GuaranteedOnly, Is.EqualTo(scenario != "funded"));
                Assert.That(appraisal.Count, Is.EqualTo(1));
                Assert.That(Account().Finance.Spent, Is.EqualTo(before.Finance.Spent));
                Assert.That(Cash(), Is.Zero);
            });
            var quote = await Quote();
            await server.WaitAssertion(() =>
            {
                Assert.That(quote.Payment, Is.EqualTo(appraisal.Payment));
                Assert.That(quote.Payment, scenario == "funded" ? Is.GreaterThan(500) : Is.EqualTo(500));
            });
            if (reject)
            {
                var field = typeof(CargoSystem).GetField("_economyDb", Flags)!;
                var transforms = e.System<SharedTransformSystem>();
                var salePosition = System.Numerics.Vector2.Zero;
                EntityUid escrow = default;
                var attempts = 0;
                await server.WaitAssertion(() =>
                {
                    salePosition = transforms.GetWorldPosition(console);
                    var proxy = DispatchProxy.Create<IServerDbManager, VoyageMechTests.PaymentHook>();
                    var hook = (VoyageMechTests.PaymentHook)proxy;
                    hook.Database = db;
                    hook.Reject = true;
                    hook.OnPayment = () =>
                    {
                        attempts++;
                        escrow = e.GetComponent<TransformComponent>(loot).ParentUid;
                        if (scenario == "reject-grid")
                        {
                            transforms.SetCoordinates(actor, new EntityCoordinates(map.MapUid, new System.Numerics.Vector2(20, 20)));
                            e.DeleteEntity(map.Grid.Owner);
                        }
                        else if (scenario == "reject-queued-box")
                            e.QueueDeleteEntity(inner);
                        else if (scenario == "reject-queued-outer")
                            e.QueueDeleteEntity(outer);
                    };
                    field.SetValue(cargo, proxy);
                });
                try
                {
                    await Request(quote.Id);
                }
                finally
                {
                    await server.WaitAssertion(() => field.SetValue(cargo, db));
                }
                await server.WaitRunTicks(2);
                await server.WaitAssertion(() =>
                {
                    Assert.That(attempts, Is.EqualTo(1));
                    Assert.That(escrow, Is.Not.EqualTo(default(EntityUid)).And.Not.EqualTo(inner));
                    Assert.That(e.EntityExists(escrow), Is.False);
                    Assert.That(Field<IDictionary>(cargo, "_economySales").Count, Is.Zero);
                    Assert.That(Cash(), Is.Zero);
                    Assert.That(Account().Finance.Spent, Is.EqualTo(before.Finance.Spent));
                    Assert.That(e.EntityExists(loot), Is.True);
                    if (scenario == "reject-intact")
                    {
                        Assert.That(box!.Contains(loot) && box.Contains(ordinary) && box.Contains(disk), Is.True);
                        return;
                    }
                    Assert.That(e.EntityExists(inner), Is.False);
                    Assert.That(containers.IsEntityInContainer(loot), Is.False);
                    var position = e.GetComponent<TransformComponent>(loot);
                    Assert.That(position.ParentUid, Is.EqualTo(scenario == "reject-grid" ? map.MapUid : map.Grid.Owner));
                    Assert.That(System.Numerics.Vector2.Distance(transforms.GetWorldPosition(loot), salePosition), Is.LessThan(0.001f));
                });
            }
            else if (scenario == "changed")
            {
                await server.WaitAssertion(() =>
                {
                    containers.TryRemoveFromContainer(loot, force: true);
                    e.System<SharedTransformSystem>().SetCoordinates(loot, map.GridCoords.Offset(new System.Numerics.Vector2(20, 0)));
                });
                await Request(quote.Id);
                await server.WaitAssertion(() =>
                {
                    Assert.That(Cash(), Is.Zero);
                    Assert.That(e.EntityExists(loot), Is.True);
                    Assert.That(box!.Contains(ordinary) && box.Contains(disk), Is.True);
                    Assert.That(Account().Finance.Spent, Is.EqualTo(before.Finance.Spent));
                });
            }
            else
            {
                await Request(quote.Id);
                await Request(quote.Id);
                await server.WaitAssertion(() =>
                {
                    Assert.That(Cash(), Is.EqualTo(quote.Payment));
                    Assert.That(e.EntityExists(loot) && !e.IsQueuedForDeletion(loot), Is.False);
                    Assert.That(e.EntityExists(ordinary) && !e.IsQueuedForDeletion(ordinary), Is.EqualTo(scenario != "funded"));
                    Assert.That(e.EntityExists(disk) && !e.IsQueuedForDeletion(disk), Is.EqualTo(scenario != "funded"));
                    var after = Account();
                    Assert.That(after.Bank, Is.EqualTo(before.Bank));
                    Assert.That(after.Finance.Spent, scenario == "funded" ? Is.GreaterThan(before.Finance.Spent) : Is.EqualTo(before.Finance.Spent));
                    if (scenario == "funded")
                        Assert.That(after.Finance.Spent - before.Finance.Spent, Is.EqualTo(quote.Payment - 500),
                            "Only the ordinary contents and crate shells consume the procurement budget.");
                    if (scenario is "nested" or "partial")
                    {
                        Assert.That(e.EntityExists(outer) && e.EntityExists(inner), Is.True);
                        Assert.That(box!.Contains(ordinary) && box.Contains(disk), Is.True);
                    }
                });
            }
        }
        await pair.CleanReturnAsync();
    }
}
