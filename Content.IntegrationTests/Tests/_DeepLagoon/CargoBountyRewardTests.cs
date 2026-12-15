using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Economy;
using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Database;
using Content.Server.Labels;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Stack;
using Content.Server.Station.Systems;
using Content.Server.Storage.Components;
using Content.Shared.Cargo;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Stacks;
using Content.Shared.Station.Components;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CargoBountyRewardTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;

    [TestCase("MMCBountyPlastitanium", "SheetPlastitanium1", 50, 500)]
    [TestCase("MMCBountyT1CamerasBulk", "CameraEconomy1", 40, 1000)]
    public async Task EconomySaleDispensesBountyTicketsOnTheMapOnce(string bounty, string goods, int amount, int reward)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        var player = await server.AddDummySession("mmc_supplier");
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => preferences.TryGetCachedPreferences(player.UserId, out _));
        var database = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var cargo = e.System<CargoSystem>();
        var economy = e.System<SectorEconomySystem>();
        var begin = typeof(CargoSystem).GetMethod("BeginEconomySale", Flags)!;
        EntityUid actor = default, console = default, crate = default;
        CargoPalletConsoleComponent component = null!;
        StationCargoBountyDatabaseComponent bounties = null!;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true);
            var station = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.AddComponent<StationDataComponent>(station);
            e.System<StationSystem>().AddGridToStation(station, map.Grid);
            bounties = e.AddComponent<StationCargoBountyDatabaseComponent>(station);
            Assert.That(cargo.TryAddBounty(station, bounty, bounties), Is.True);
            var order = bounties.Bounties.Single();
            bounties.MaxBounties = 0;
            actor = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            server.PlayerMan.SetAttachedEntity(player, actor);
            console = e.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords);
            component = e.GetComponent<CargoPalletConsoleComponent>(console);
            var power = e.GetComponent<ApcPowerReceiverComponent>(console);
            power.NeedsPower = false;
            power.Powered = true;
            var pallet = e.SpawnEntity("CargoPalletSell", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(console);
            e.System<SharedTransformSystem>().AnchorEntity(pallet);
            e.System<SharedUserInterfaceSystem>().OpenUi(console, CargoPalletConsoleUiKey.Sale, actor);
            crate = e.SpawnEntity("CrateGenericSteel", map.GridCoords);
            var label = e.SpawnEntity("PaperCargoBountyManifest", map.GridCoords);
            cargo.SetupBountyLabel(label, station, order);
            Assert.That(e.System<ItemSlotsSystem>().TryInsert(crate, LabelSystem.ContainerName, label, null), Is.True);
            var storage = e.GetComponent<EntityStorageComponent>(crate).Contents;
            foreach (var item in e.System<StackSystem>().SpawnMultiple(goods, amount, map.GridCoords))
                Assert.That(e.System<SharedContainerSystem>().Insert(item, storage), Is.True);
            Assert.That(cargo.IsBountyComplete(crate, out _), Is.True);
        });
        await PoolManager.WaitUntil(server, () => economy.Ready);
        await server.WaitAssertion(() =>
        {
            var epoch = Guid.NewGuid();
            var start = SectorEconomySystem.UtcNow + 1000;
            for (var minute = 0; minute <= 60; minute++)
            {
                var sample = database.SampleSectorEconomyAsync(epoch, start + minute * 60000L, 30, economy.Policy, []);
                tasks.BlockWaitOnTask(sample);
                sample.GetAwaiter().GetResult();
            }
        });

        async Task Request(Guid quote)
        {
            await server.WaitAssertion(() => begin.Invoke(cargo, [console, component, actor, quote]));
            await PoolManager.WaitUntil(server, () => !Field<HashSet<EntityUid>>(cargo, "_economyConsoles").Contains(console));
        }

        await Request(Guid.Empty);
        Guid confirmation = default;
        await server.WaitAssertion(() =>
        {
            var quote = Field<IDictionary>(cargo, "_saleQuotes").Values.Cast<object>().Single();
            confirmation = (Guid)quote.GetType().GetProperty("Id")!.GetValue(quote)!;
            Assert.That(e.EntityExists(crate), Is.True, "Quoting must not consume the shipment.");
            Assert.That(e.EntityQuery<StackComponent>().Any(s => s.StackTypeId == "MMCIndustrialCredit"), Is.False);
        });
        await Request(confirmation);
        await Request(confirmation);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(crate), Is.False);
            Assert.That(bounties.Bounties, Is.Empty);
            Assert.That(bounties.History, Has.Count.EqualTo(1));
            var tickets = e.EntityQuery<StackComponent, TransformComponent>()
                .Where(p => p.Item1.StackTypeId == "MMCIndustrialCredit").ToArray();
            Assert.That(tickets.Sum(p => p.Item1.Count), Is.EqualTo(reward), "A repeated confirmation must not duplicate the reward.");
            var consolePosition = e.GetComponent<TransformComponent>(console);
            foreach (var (_, transform) in tickets)
            {
                Assert.That(transform.GridUid, Is.EqualTo(map.Grid.Owner), "Tickets must not remain in nullspace escrow.");
                Assert.That(Vector2.Distance(transform.Coordinates.Position, consolePosition.Coordinates.Position),
                    Is.LessThan(1f), "Tickets must be dispensed next to the sale console.");
            }
        });
        await pair.CleanReturnAsync();
    }
}
