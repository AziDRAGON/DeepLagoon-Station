using System.Linq;
using Content.Server._NF.Bank;
using Content.Server.Cargo.Components;
using Content.Server.Station.Systems;
using Content.Shared._Mono.CCVar;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Access.Components;
using Content.Shared.Cargo;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Events;
using Content.Shared.DeviceLinking;
using Content.Shared.Maps;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class TiniaOrderTests
{
    [TestCase("USSPCamelot")]
    [TestCase("ShuttleTinia")]
    public async Task OnlyApproverPaysOnceForTwoDeliveries(string mapId)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        var session = server.PlayerMan.Sessions.Single();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(MonoCVars.DepositEnabled, true);
            var config = server.ResolveDependency<IPrototypeManager>().Index<GameMapPrototype>(mapId);
            var station = e.System<StationSystem>().InitializeNewStation(config.Stations[mapId], [map.Grid]);
            var console = e.SpawnEntity("ComputerCargoOrders", map.GridCoords);
            var delivery = new EntityCoordinates(map.Grid, 1.5f, 0.5f);
            e.System<SharedMapSystem>().SetTile(map.Grid, map.Grid.Comp, delivery, map.Tile.Tile);
            var pad = e.SpawnEntity("CargoTelepad", delivery);
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, console, pad, [("OrderSender", "OrderReceiver")]);
            var buyer = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            var bank = e.EnsureComponent<BankAccountComponent>(buyer);
            server.PlayerMan.SetAttachedEntity(session, buyer);
            Assert.That(e.System<BankSystem>().TryBankDeposit(buyer, 100000), Is.True);
            var balance = bank.Balance;
            var ui = e.System<SharedUserInterfaceSystem>();
            ui.OpenUi(console, CargoConsoleUiKey.Orders, buyer);
            Assert.That(ui.TryGetUiState<CargoConsoleInterfaceState>(console, CargoConsoleUiKey.Orders, out var state), Is.True);
            Assert.That(state!.Balance, Is.EqualTo(balance));
            var orders = e.GetComponent<StationCargoOrderDatabaseComponent>(station);
            e.EventBus.RaiseLocalEvent(console, new CargoConsoleAddOrderMessage("test", "", "CargoPlantBox", 2) { Actor = buyer });
            var order = orders.Orders.Single();
            Assert.That(order.Price, Is.EqualTo(1000));
            void Approve(EntityUid user) =>
                e.EventBus.RaiseLocalEvent(console, new CargoConsoleApproveOrderMessage(order.OrderId) { Actor = user });

            var other = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            e.RemoveComponent<BankAccountComponent>(other);
            Approve(other);
            Assert.That(order.Approved, Is.False);
            var empty = e.EnsureComponent<BankAccountComponent>(other);
            var otherBalance = empty.Balance;
            var reader = e.GetComponent<AccessReaderComponent>(console);
            Assert.That(reader.AccessLists, Is.Empty);
            reader.AccessLists.Add(["Cargo"]);
            Approve(buyer);
            Assert.That(order.Approved, Is.False);
            Assert.That(bank.Balance, Is.EqualTo(balance));
            reader.AccessLists.Clear();
            Approve(other);
            Assert.That(order.Approved, Is.False);
            Assert.That(bank.Balance, Is.EqualTo(balance));
            Approve(buyer);
            Approve(buyer);
            Assert.That(order.Approved, Is.True);
            Assert.That(bank.Balance, Is.EqualTo(balance - 2 * order.Price));
            Assert.That(empty.Balance, Is.EqualTo(otherBalance));
        });
        await server.WaitRunTicks(32 * server.Timing.TickRate);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityQuery<StationCargoOrderDatabaseComponent>().Sum(db => db.Orders.Count), Is.Zero);
            Assert.That(e.EntityQuery<MetaDataComponent>().Count(m => m.EntityPrototype?.ID == "NFMagnetBoxPlant"), Is.EqualTo(2));
        });
        await pair.CleanReturnAsync();
    }
}
