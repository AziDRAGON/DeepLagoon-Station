using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.Client.Cargo.BUI;
using Content.Client.Cargo.UI;
using Content.Server._DeepLagoon.Economy;
using Content.Server._DeepLagoon.Exchange;
using Content.Server._NF.Bank;
using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Database;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Events;
using Content.Shared.Cargo;
using Content.Shared._DeepLagoon.Exchange;
using Content.Shared._NF.Bank;
using Content.Shared.Mobs.Components;
using Content.Shared.Stacks;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ProcurementLiquidationRuntimeTests
{
    private static T Complete<T>(ITaskManager tasks, Task<T> task) { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }
    private static T Field<T>(object target, string name) => (T)target.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    [Test]
    public async Task OpeningAndRefreshingPalletShowsOnlyAvailableCashBeforeSell()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        await server.WaitPost(() => server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true));
        await PoolManager.WaitUntil(server, () => e.System<SectorEconomySystem>().Ready);
        EntityUid console = default, ordinary = default;
        await server.WaitAssertion(() =>
        {
            var actor = e.SpawnEntity("MobHuman", map.GridCoords);
            server.PlayerMan.SetAttachedEntity(server.PlayerMan.Sessions.Single(), actor);
            console = e.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords);
            var power = e.GetComponent<ApcPowerReceiverComponent>(console);
            power.NeedsPower = false;
            power.Powered = true;
            var pallet = e.SpawnEntity("CargoPalletSell", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(console);
            e.System<SharedTransformSystem>().AnchorEntity(pallet);
            ordinary = e.SpawnEntity("SheetPlastitanium1", map.GridCoords);
            e.System<SharedUserInterfaceSystem>().OpenUi(console, CargoPalletConsoleUiKey.Sale, actor);
        });
        var netConsole = e.GetNetEntity(console);
        CargoPalletMenu menu = null!;
        async Task Expect(long amount, bool canSell, bool confirmation = false)
        {
            for (var i = 0; i < 80; i++)
            {
                await pair.RunTicksSync(3);
                var ready = false;
                await pair.Client.WaitPost(() =>
                {
                    var client = pair.Client.EntMan;
                    if (!client.System<Robust.Client.GameObjects.UserInterfaceSystem>()
                            .TryGetOpenUi<CargoPalletConsoleBoundUserInterface>(client.GetEntity(netConsole), CargoPalletConsoleUiKey.Sale, out var bui))
                        return;
                    menu = Field<CargoPalletMenu>(bui, "_menu");
                    ready = menu?.FindControl<Label>("AppraisalLabel").Text == BankSystemExtensions.ToSpesoString(amount)
                        && (!confirmation || Field<Guid>(bui, "_quote") != Guid.Empty);
                });
                if (ready) break;
                await Task.Delay(10);
            }
            await pair.Client.WaitAssertion(() =>
            {
                Assert.That(menu, Is.Not.Null);
                Assert.That(menu.FindControl<Label>("AppraisalLabel").Text, Is.EqualTo(BankSystemExtensions.ToSpesoString(amount)));
                Assert.That(menu.FindControl<Button>("SellButton").Disabled, Is.EqualTo(!canSell));
                if (confirmation)
                    Assert.That(menu.FindControl<Button>("SellButton").Text, Does.Contain("500"));
            });
        }

        await Expect(0, false);
        await server.WaitPost(() => e.SpawnEntity("TreasureDatadiskEncrypted", map.GridCoords));
        await pair.Client.WaitPost(() => menu.AppraiseRequested!.Invoke());
        await Expect(500, true);
        await server.WaitAssertion(() =>
        {
            Assert.That(Field<IDictionary>(e.System<CargoSystem>(), "_saleQuotes"), Is.Empty);
            Assert.That(e.EntityExists(ordinary), Is.True);
        });
        await pair.Client.WaitPost(() => menu.SellRequested!.Invoke());
        await Expect(500, true, confirmation: true);

        long legacyPrice = 0;
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, false);
            legacyPrice = 500 + (long)e.System<PricingSystem>().GetPrice(ordinary);
            Assert.That(legacyPrice, Is.GreaterThan(500));
        });
        await pair.Client.WaitPost(() => menu.AppraiseRequested!.Invoke());
        await Expect(legacyPrice, true);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PalletShowsTheDiscountBeforeConsumingGoodsAndPaysConfirmedCashOnlyOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server; var e = server.EntMan; var map = await pair.CreateTestMap();
        var player = await server.AddDummySession("liquidation_supplier");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(player.UserId, out _));
        var database = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var cargo = e.System<CargoSystem>();
        var begin = typeof(CargoSystem).GetMethod("BeginEconomySale", BindingFlags.NonPublic | BindingFlags.Instance)!;
        EntityUid console = default, actor = default, goods = default;
        CargoPalletConsoleComponent component = null!;
        CryptoConverterComponent converter = null!;
        long bank = 0;
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true);
            server.CfgMan.SetCVar(SectorEconomyCVars.HourlyPerPlayer, 500);
            var epoch = Guid.NewGuid(); var at = SectorEconomySystem.UtcNow - 3600000;
            for (var minute = 0; minute <= 60; minute++)
                Complete(tasks, database.SampleSectorEconomyAsync(epoch, at + minute * 60000L, 30, new(HourlyPerPlayer: 500), []));
            var slot = prefs.GetPreferences(player.UserId).SelectedCharacterIndex;
            bank = Complete(tasks, database.ReadEconomyAccountAsync(player.UserId.UserId, slot)).Bank;
            actor = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            e.EnsureComponent<MobStateComponent>(actor);
            server.PlayerMan.SetAttachedEntity(player, actor);
            Assert.That(e.System<BankSystem>().TryGetCharacter(player, out _, out _, out _), Is.True);
            console = e.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords);
            component = e.GetComponent<CargoPalletConsoleComponent>(console);
            var power = e.GetComponent<ApcPowerReceiverComponent>(console); power.NeedsPower = false; power.Powered = true;
            var pallet = e.SpawnEntity("CargoPalletSell", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(console); e.System<SharedTransformSystem>().AnchorEntity(pallet);
            e.System<SharedUserInterfaceSystem>().OpenUi(console, CargoPalletConsoleUiKey.Sale, actor);
            var manipulator = e.SpawnEntity("ComputerContribTelecrystalConverter", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(manipulator);
            var manipulatorPower = e.GetComponent<ApcPowerReceiverComponent>(manipulator);
            manipulatorPower.NeedsPower = false; manipulatorPower.Powered = true;
            converter = e.GetComponent<CryptoConverterComponent>(manipulator);
            e.System<SharedUserInterfaceSystem>().OpenUi(manipulator, CryptoConverterUiKey.Key, actor);
            typeof(CryptoConverterSystem).GetMethod("OnAction", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(e.System<CryptoConverterSystem>(), [manipulator, converter, new CryptoConverterAction("refresh") { Actor = actor }]);
            goods = e.SpawnEntity("SheetPlastitanium1", map.GridCoords);
            e.System<SharedStackSystem>().SetCount(goods, 50);
        });
        await PoolManager.WaitUntil(server, () => e.System<SectorEconomySystem>().Ready);
        await PoolManager.WaitUntil(server, () => converter.Spot > 0);
        CargoPalletSaleQuote appraisal = null!;
        await server.WaitAssertion(() =>
        {
            Assert.That(converter.Spot, Is.EqualTo(100));
            Assert.That(converter.Address, Is.Empty);
            Assert.That(converter.Balance, Is.Zero, "Viewing the public course must not expose a wallet balance.");
            var ui = e.System<SharedUserInterfaceSystem>();
            Assert.That(ui.TryGetUiState<CargoPalletConsoleInterfaceState>(console, CargoPalletConsoleUiKey.Sale, out var state), Is.True);
            Assert.That(state.PersonalAppraisal, Is.True);
            Assert.That(state.Appraisal, Is.Zero, "Shared UI state must not advertise the gross price or another user's payout.");
            var read = typeof(CargoSystem).GetMethod("ReadPalletAppraisal", BindingFlags.NonPublic | BindingFlags.Instance)!;
            appraisal = Complete(tasks, (Task<CargoPalletSaleQuote>)read.Invoke(cargo, [console, component, actor])!);
            Assert.That(appraisal.Error, Is.Empty);
            Assert.That(appraisal.Count, Is.EqualTo(1));
            Assert.That(appraisal.Quote, Is.EqualTo(Guid.Empty));
            Assert.That(appraisal.Discounted, Is.Positive);
            Assert.That(appraisal.Payment, Is.EqualTo(appraisal.FullPrice + appraisal.Discounted));
            Assert.That(appraisal.Payment, Is.LessThan(e.System<PricingSystem>().GetPrice(goods)));
            Assert.That(Field<IDictionary>(cargo, "_saleQuotes"), Is.Empty);
            Assert.That(e.EntityExists(goods), Is.True);
        });
        await server.WaitAssertion(() => begin.Invoke(cargo, [console, component, actor, Guid.Empty]));
        await PoolManager.WaitUntil(server, () => !Field<System.Collections.Generic.HashSet<EntityUid>>(cargo, "_economyConsoles").Contains(console));
        Guid quote = default; long payment = 0;
        await server.WaitAssertion(() =>
        {
            var prepared = Field<IDictionary>(cargo, "_saleQuotes").Values.Cast<object>().Single();
            quote = (Guid)prepared.GetType().GetProperty("Id")!.GetValue(prepared)!;
            payment = (long)prepared.GetType().GetProperty("Payment")!.GetValue(prepared)!;
            Assert.That(payment, Is.EqualTo(appraisal.Payment), "The appraisal must match the confirmed cash payout.");
            Assert.That((long)prepared.GetType().GetProperty("DiscountedPayment")!.GetValue(prepared)!, Is.GreaterThan(0));
            Assert.That(e.EntityExists(goods), Is.True, "A quote must not consume the goods.");
            Assert.That(e.EntityQuery<StackComponent>().Where(s => s.StackTypeId == "Credit").Sum(s => s.Count), Is.Zero);
            begin.Invoke(cargo, [console, component, actor, quote]);
        });
        await PoolManager.WaitUntil(server, () => !Field<System.Collections.Generic.HashSet<EntityUid>>(cargo, "_economyConsoles").Contains(console));
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(goods) && !e.IsQueuedForDeletion(goods), Is.False);
            Assert.That(e.EntityQuery<StackComponent>().Where(s => s.StackTypeId == "Credit").Sum(s => (long)s.Count), Is.EqualTo(payment));
            var slot = prefs.GetPreferences(player.UserId).SelectedCharacterIndex;
            Assert.That(Complete(tasks, database.ReadEconomyAccountAsync(player.UserId.UserId, slot)).Bank, Is.EqualTo(bank));
            begin.Invoke(cargo, [console, component, actor, quote]);
        });
        await PoolManager.WaitUntil(server, () => !Field<System.Collections.Generic.HashSet<EntityUid>>(cargo, "_economyConsoles").Contains(console));
        await server.WaitAssertion(() => Assert.That(e.EntityQuery<StackComponent>()
            .Where(s => s.StackTypeId == "Credit").Sum(s => (long)s.Count), Is.EqualTo(payment)));
        await pair.CleanReturnAsync();
    }
}
