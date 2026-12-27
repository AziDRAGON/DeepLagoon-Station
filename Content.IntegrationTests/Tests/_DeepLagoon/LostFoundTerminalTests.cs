using System.Linq;
using System.Reflection;
using Content.Client._DeepLagoon.LostFound;
using Content.Server._DeepLagoon.LostFound;
using Content.Server.Mind;
using Content.Shared._DeepLagoon.LostFound;
using Content.Shared.Hands.EntitySystems;
using Robust.Client.Input;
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

    private static LostFoundPage GetDisplayedPage(IEntityManager client, NetEntity net)
    {
        var ui = client.System<Robust.Client.GameObjects.UserInterfaceSystem>();
        Assert.That(ui.TryGetOpenUi<LostFoundTerminalBoundUserInterface>(client.GetEntity(net), LostFoundUiKey.Key, out var bui), Is.True);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var window = (LostFoundWindow)typeof(LostFoundTerminalBoundUserInterface).GetField("_window", flags)!.GetValue(bui)!;
        Assert.That(window, Is.Not.Null);
        var page = (LostFoundPage)typeof(LostFoundWindow).GetField("_page", flags)!.GetValue(window)!;
        Assert.That(page, Is.Not.Null, "The first page should load without a search request.");
        return page;
    }
}
