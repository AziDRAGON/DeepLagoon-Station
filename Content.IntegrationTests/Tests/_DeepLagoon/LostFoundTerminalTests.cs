using System.Linq;
using System.Reflection;
using Content.Client._DeepLagoon.LostFound;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.LostFound;
using Content.Server.Mind;
using Content.Shared._DeepLagoon.LostFound;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Stacks;
using Robust.Client.Input;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class LostFoundTerminalTests
{
    [Test]
    public void SearchRunsAcrossPagesAndPlacesWithPrivateItemsFirst()
    {
        var entries = Enumerable.Range(1, LostFoundTerminalSystem.PageSize + 2).Select(i =>
            new LostFoundEntry(Guid.NewGuid(), $"Инструмент {i}", "Crowbar", 1, TimeSpan.FromMinutes(i),
                TimeSpan.Zero, "Фойе")).ToList();
        var own = new LostFoundEntry(Guid.NewGuid(), "Листы", "SheetSteel", 24, TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10), "Док IV");
        entries.Add(own);
        entries.Add(own with { Id = Guid.NewGuid(), Remaining = TimeSpan.Zero });
        var first = LostFoundTerminalSystem.BuildPage(entries, "", 0);
        Assert.That(first.Rows.Length, Is.EqualTo(LostFoundTerminalSystem.PageSize));
        Assert.That(first.Pages, Is.EqualTo(2));
        Assert.That(first.Rows.First().Id, Is.EqualTo(own.Id));
        Assert.That(first.Rows.First().ReservedSeconds, Is.EqualTo(600));
        Assert.That(first.Rows.First().RemainingSeconds, Is.EqualTo(3600));
        Assert.That(first.Rows.First().Count, Is.EqualTo(24));
        var last = LostFoundTerminalSystem.BuildPage(entries, "", int.MaxValue);
        Assert.That(last.Page, Is.EqualTo(1));
        Assert.That(last.Rows.Length, Is.EqualTo(3));
        Assert.That(LostFoundTerminalSystem.BuildPage(entries, "док iv", 1).Rows.Single().Id, Is.EqualTo(own.Id));
        Assert.That(LostFoundTerminalSystem.BuildPage(entries, "ЛИСТЫ", 0).Rows.Single().Id, Is.EqualTo(own.Id));
        Assert.That(LostFoundTerminalSystem.BuildPage(entries, "nothing", 0).Rows, Is.Empty);
    }

    [Test]
    public async Task ShuttleUnloadingRetriesAndGivesTheItemToTheOriginalOwnersAccount()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var buyer = await pair.Server.AddDummySession("shuttle_buyer");
        await PoolManager.WaitUntil(pair.Server, () => buyer.Status == SessionStatus.InGame, 600);
        var owner = pair.Player!;
        var outpost = await pair.CreateTestMap();
        var shuttle = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var cleanup = em.System<LooseItemCleanupSystem>();
        var storage = em.System<LostFoundStorageSystem>();
        var dockFloor = new EntityCoordinates(outpost.Grid.Owner, 1.5f, .5f);
        EntityUid original = default, terminal = default, first = default, second = default, buyerBody = default;
        NetEntity net = default;
        LostFoundZoneComponent zone = null!;
        Guid itemId = default;

        await pair.Server.WaitAssertion(() =>
        {
            em.System<SharedMapSystem>().SetTile(outpost.Grid, new Vector2i(1, 0), outpost.Tile.Tile);
            terminal = em.SpawnAttachedTo("DLLostFoundTerminal", new EntityCoordinates(outpost.Grid.Owner, .5f, .5f));
            net = em.GetNetEntity(terminal);
            zone = em.EnsureComponent<LostFoundZoneComponent>(outpost.Grid);
            var minds = em.System<MindSystem>();
            first = em.SpawnAttachedTo("MobHuman", dockFloor);
            minds.TransferTo(minds.GetOrCreateMind(owner.UserId).Owner, first);
            buyerBody = em.SpawnAttachedTo("MobHuman", dockFloor);
            minds.TransferTo(minds.GetOrCreateMind(buyer.UserId).Owner, buyerBody);

            em.EnsureComponent<ShipOwnershipComponent>(shuttle.Grid).OwnerUserId = owner.UserId;
            em.System<MetaDataSystem>().SetEntityName(shuttle.Grid.Owner, "Стыковщик");
            original = em.SpawnAttachedTo("SpaceCash100", shuttle.GridCoords);
            em.System<SharedTransformSystem>().SetCoordinates(original, new EntityCoordinates(shuttle.Grid.Owner, .4f, .5f));
            var age = em.GetComponent<LooseItemCleanupComponent>(original);
            cleanup.ProcessDue(age.Due - 1);
            Assert.That(storage.IsCollecting, Is.False);
            cleanup.ProcessDue(age.Due);
            Assert.That(storage.IsCollecting, Is.False, "An unavailable terminal must leave the item aboard.");
            Assert.That(em.EntityExists(original), Is.True);
            zone.TerminalUid = terminal;
            cleanup.ProcessDue(age.Scheduled);
            Assert.That(storage.IsCollecting, Is.True);
        });

        await PoolManager.WaitUntil(pair.Server, () => storage.ProbeMap != null, 180);
        await pair.Server.WaitAssertion(() => zone.TerminalUid = EntityUid.Invalid);
        await PoolManager.WaitUntil(pair.Server, () => !storage.IsCollecting, 180);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(original), Is.True, "An interrupted save must leave the original aboard.");
            Assert.That(storage.Collected, Is.Zero);
            zone.TerminalUid = terminal;
            cleanup.ProcessDue(em.GetComponent<LooseItemCleanupComponent>(original).Scheduled);
            Assert.That(storage.IsCollecting, Is.True);
        });

        await PoolManager.WaitUntil(pair.Server, () => !storage.IsCollecting, 180);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(original), Is.False);
            Assert.That(storage.Collected, Is.EqualTo(1));
            storage.Advance(pair.Server.Timing.RealTime + TimeSpan.FromHours(6));
            em.GetComponent<ShipOwnershipComponent>(shuttle.Grid).OwnerUserId = buyer.UserId;
            var row = storage.Available(terminal, first, LostFoundTab.Shuttle).Single();
            itemId = row.Id;
            Assert.That(row.Remaining, Is.Null);
            Assert.That(row.Area, Does.Contain("Стыковщик"));
            Assert.That(row.Count, Is.EqualTo(100));
            Assert.That(storage.Available(terminal, buyerBody, LostFoundTab.Shuttle), Is.Empty);
            Assert.That(storage.TryClaim(terminal, buyerBody, itemId, out _, LostFoundTab.Shuttle), Is.False);

            var minds = em.System<MindSystem>();
            minds.SetUserId(minds.GetOrCreateMind(owner.UserId).Owner, null);
            second = em.SpawnAttachedTo("MobHuman", dockFloor);
            minds.TransferTo(minds.CreateMind(owner.UserId).Owner, second);
            Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Crowbar", dockFloor), null, "Док IV"), Is.True);
            em.System<SharedUserInterfaceSystem>().OpenUi(terminal, LostFoundUiKey.Key, second);
        });

        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var page = GetDisplayedPage(client, net);
            Assert.That(page.Tab, Is.EqualTo(LostFoundTab.Outpost));
            Assert.That(page.Rows.Single().Prototype, Is.EqualTo("Crowbar"));
            GetTabs(client, net).CurrentTab = (int)LostFoundTab.Shuttle;
        });
        await pair.RunTicksSync(15);
        await Task.Delay(300);
        await pair.RunTicksSync(15);
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var page = GetDisplayedPage(client, net);
            Assert.That(page.Tab, Is.EqualTo(LostFoundTab.Shuttle));
            Assert.That(page.Rows.Single().Id, Is.EqualTo(itemId));
            client.System<SharedUserInterfaceSystem>().ClientSendUiMessage(client.GetEntity(net), LostFoundUiKey.Key, new LostFoundClaim(itemId));
        });

        await pair.RunTicksSync(15);
        await pair.Server.WaitAssertion(() =>
        {
            var item = em.System<SharedHandsSystem>().EnumerateHeld(second).Single();
            Assert.That(em.GetComponent<StackComponent>(item).Count, Is.EqualTo(100));
            Assert.That(storage.Available(terminal, second, LostFoundTab.Shuttle), Is.Empty);
            Assert.That(storage.TryClaim(terminal, second, itemId, out _, LostFoundTab.Shuttle), Is.False);
            Assert.That(storage.Available(terminal, second, LostFoundTab.Outpost).Single().Area, Is.EqualTo("Док IV"));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AdminGhostOpeningLoadedTerminalReceivesFirstPageWithoutSearching()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        const int publicFinds = 205;
        NetEntity net = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var floor = new EntityCoordinates(map.Grid.Owner, 1.5f, .5f);
            var terminal = em.SpawnAttachedTo("DLLostFoundTerminal", new EntityCoordinates(map.Grid.Owner, .5f, .5f));
            em.EnsureComponent<LostFoundZoneComponent>(map.Grid).TerminalUid = terminal;
            net = em.GetNetEntity(terminal);

            var minds = em.System<MindSystem>();
            var owner = minds.GetOrCreateMind(pair.Server.PlayerMan.Sessions.Single().UserId);
            minds.TransferTo(owner.Owner, em.SpawnAttachedTo("AdminObserver", floor));

            var storage = em.System<LostFoundStorageSystem>();
            for (var i = 0; i < publicFinds; i++)
                Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Crowbar", floor), null, "Док IV"), Is.True);
            var other = minds.CreateMind(null);
            Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Screwdriver", floor), other.Owner, "Чужой резерв"), Is.True);
        });
        await pair.RunTicksSync(30);

        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var terminal = client.GetEntity(net);
            var key = EngineKeyFunctions.Use;
            var input = pair.Client.ResolveDependency<IInputManager>();
            var timing = pair.Client.Timing;
            var message = new ClientFullInputCmdMessage(timing.CurTick, timing.TickFraction, input.NetworkBindMap.KeyFunctionID(key))
            {
                State = BoundKeyState.Down,
                Coordinates = client.GetComponent<TransformComponent>(terminal).Coordinates,
                Uid = terminal,
            };
            client.System<Robust.Client.GameObjects.InputSystem>().HandleInputCommand(pair.Client.Session, key, message);
        });
        await pair.RunTicksSync(15);

        await pair.Client.WaitAssertion(() =>
        {
            var page = GetDisplayedPage(pair.Client.EntMan, net);
            Assert.That(page.Online, Is.True);
            Assert.That(page.Search, Is.Empty);
            Assert.That(page.Page, Is.Zero);
            Assert.That(page.Pages, Is.EqualTo(9));
            Assert.That(page.Rows, Has.Length.EqualTo(LostFoundTerminalSystem.PageSize));
            Assert.That(page.Rows.All(row => row.Area == "Док IV" && row.ReservedSeconds == 0), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OnlyAssignedKioskServesPrivateRowsAndClaimsFromAnOpenUi()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid actor = default, terminal = default;
        NetEntity net = default;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = em.System<SharedMapSystem>();
            maps.SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var position = new EntityCoordinates(map.Grid.Owner, .5f, .5f);
            var floor = new EntityCoordinates(map.Grid.Owner, 1.5f, .5f);
            var system = em.System<LostFoundTerminalSystem>();
            var zone = em.EnsureComponent<LostFoundZoneComponent>(map.Grid);
            terminal = em.SpawnAttachedTo("DLLostFoundTerminal", position);
            Assert.That(system.IsOperational(terminal), Is.False, "An extra kiosk must not grant access.");
            zone.TerminalUid = terminal;
            Assert.That(system.IsOperational(terminal), Is.True);
            zone.Terminal = new Vector2i(1, 0);
            Assert.That(system.IsOperational(terminal), Is.False);
            zone.Terminal = Vector2i.Zero;
            maps.SetPaused(map.MapId, true);
            Assert.That(system.IsOperational(terminal), Is.False);
            maps.SetPaused(map.MapId, false);
            Assert.That(system.IsAvailable(), Is.True);
            actor = em.SpawnAttachedTo("MobHuman", floor);
            em.EnsureComponent<Content.Shared.Damage.Components.GodmodeComponent>(actor);
            var minds = em.System<MindSystem>();
            var owner = minds.GetOrCreateMind(pair.Server.PlayerMan.Sessions.Single().UserId);
            minds.TransferTo(owner.Owner, actor);
            var other = minds.CreateMind(null);
            var storage = em.System<LostFoundStorageSystem>();
            Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Crowbar", floor), null, "Док IV"), Is.True);
            Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Screwdriver", floor), owner.Owner, "Фойе"), Is.True);
            Assert.That(storage.TryStore(terminal, em.SpawnAttachedTo("Crowbar", floor), other.Owner, "Чужой резерв"), Is.True);
            net = em.GetNetEntity(terminal);
            em.System<SharedUserInterfaceSystem>().OpenUi(terminal, LostFoundUiKey.Key, actor);
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var page = GetDisplayedPage(client, net);
            Assert.That(page.Online, Is.True);
            Assert.That(page.Rows.Select(r => r.Area), Is.EqualTo(new[] { "Фойе", "Док IV" }));
            Assert.That(page.Rows[0].ReservedSeconds, Is.Positive);
            Assert.That(page.Rows[1].ReservedSeconds, Is.Zero);
            client.System<SharedUserInterfaceSystem>().ClientSendUiMessage(client.GetEntity(net), LostFoundUiKey.Key, new LostFoundClaim(page.Rows[1].Id));
        });
        await pair.RunTicksSync(12);
        await pair.Server.WaitAssertion(() =>
        {
            var held = em.System<SharedHandsSystem>().EnumerateHeld(actor);
            Assert.That(held.Any(uid => em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "Crowbar"), Is.True);
            Assert.That(em.System<LostFoundStorageSystem>().Available(terminal, actor).Single().Area, Is.EqualTo("Фойе"));
            em.QueueDeleteEntity(terminal);
            Assert.That(em.System<LostFoundTerminalSystem>().IsOperational(terminal), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private static TabContainer GetTabs(IEntityManager client, NetEntity net)
    {
        var ui = client.System<Robust.Client.GameObjects.UserInterfaceSystem>();
        Assert.That(ui.TryGetOpenUi<LostFoundTerminalBoundUserInterface>(client.GetEntity(net), LostFoundUiKey.Key, out var bui), Is.True);
        var window = (LostFoundWindow)typeof(LostFoundTerminalBoundUserInterface).GetField("_window", Private)!.GetValue(bui)!;
        Assert.That(window, Is.Not.Null);
        return (TabContainer)typeof(LostFoundWindow).GetField("_tabs", Private)!.GetValue(window)!;
    }

    private static LostFoundPage GetDisplayedPage(IEntityManager client, NetEntity net)
    {
        var tabs = GetTabs(client, net);
        var list = tabs.GetChild(tabs.CurrentTab);
        var page = (LostFoundPage)list.GetType().GetField("_page", Private)!.GetValue(list)!;
        Assert.That(page, Is.Not.Null, "The first page should load without a search request.");
        return page;
    }
}
