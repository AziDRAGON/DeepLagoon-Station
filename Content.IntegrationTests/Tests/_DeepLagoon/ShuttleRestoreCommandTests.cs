using System.Linq;
using System.Net;
using System.Reflection;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Database;
using Content.Shared.Preferences;
using Moq;
using Robust.Shared.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ShuttleRestoreCommandTests
{
    [Test]
    public async Task SearchSuggestsOnlinePlayersAndMatchesAnOfflineNicknameFragment()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var server = pair.Server;
        var host = server.ResolveDependency<IConsoleHost>();
        var database = server.ResolveDependency<IServerDbManager>();
        var online = server.PlayerMan.Sessions.Single().Name;
        const string offline = "Archived_Pilot";

        await database.UpdatePlayerRecordAsync(new NetUserId(Guid.NewGuid()), offline, IPAddress.Loopback, null);
        await database.UpdatePlayerRecordAsync(new NetUserId(Guid.NewGuid()), "ArchivedXPilot", IPAddress.Loopback, null);

        async Task<CompletionResult> Complete(string fragment)
        {
            Task<CompletionResult> pending = null!;
            var search = host.AvailableCommands["sr"];
            await server.WaitPost(() => pending = search.GetCompletionAsync(host.LocalShell, [fragment], $"sr {fragment}", default).AsTask());
            await PoolManager.WaitUntil(server, () => pending.IsCompleted);
            return await pending;
        }

        var initial = await Complete("");
        Assert.That(initial.Options.Select(option => option.Value), Does.Contain(online));
        Assert.That(initial.Options.Select(option => option.Value), Does.Not.Contain(offline));

        var filtered = await Complete("VED_PI");
        Assert.That(filtered.Options.Select(option => option.Value), Is.EqualTo(new[] { offline }));
        Assert.That(host.AvailableCommands, Does.ContainKey("srgive"));
        Assert.That(host.AvailableCommands, Does.ContainKey("shuttlerestore"));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShortCommandsFindAndRestoreTheSelectedArchiveSnapshot()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        var host = server.ResolveDependency<IConsoleHost>();
        var database = server.ResolveDependency<IServerDbManager>();
        var owner = new NetUserId(Guid.NewGuid());
        var identity = Guid.NewGuid();
        const string ownerName = "ArchivePilot";
        const string shipName = "Flashpoint -466";
        await database.UpdatePlayerRecordAsync(owner, ownerName, IPAddress.Loopback, null);
        await database.InitPrefsAsync(owner, new HumanoidCharacterProfile(), default);
        var profile = (await database.GetCharacterProfileIdAsync(owner, 0))!.Value;
        var map = await pair.CreateTestMap();
        var parking = server.EntMan.System<ParkingSystem>();
        var store = (ParkingStore) typeof(ParkingSystem).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(parking)!;
        var slot = Guid.NewGuid();
        await server.WaitAssertion(() =>
        {
            var maps = server.EntMan.System<SharedMapSystem>();
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
            var component = server.EntMan.EnsureComponent<ParkingShuttleComponent>(grid.Owner);
            component.Identity = identity;
            component.OwnerAccount = owner.UserId;
            component.OriginalPrice = 100;
            component.ParkingProfile = profile;
            component.OriginFaction = "Frontier";
            var yaml = parking.SerializeSnapshot(grid.Owner);
            store.GrantPurchase(owner.UserId, store.BeginPurchase(owner.UserId, slot, 0));
            store.Save(owner.UserId, slot, new(identity, shipName, ownerName, 0, 100, yaml, ParkingStore.Hash(yaml)));
            store.FinishSave(owner.UserId, slot);
            store.BeginRedeem(owner.UserId, slot, 0);
            store.MarkPaid(owner.UserId, slot);
            store.CompleteRedeem(owner.UserId, slot);
            server.EntMan.DeleteEntity(grid.Owner);
        });

        var shell = new Mock<IConsoleShell>();
        shell.SetupGet(value => value.ConsoleHost).Returns(host);
        var search = host.AvailableCommands["sr"];
        Task<CompletionResult> suggestions = null!;
        await server.WaitPost(() => suggestions = search.GetCompletionAsync(shell.Object, [ownerName, "flash"],
            $"sr {ownerName} flash", default).AsTask());
        await PoolManager.WaitUntil(server, () => suggestions.IsCompleted);
        Assert.That((await suggestions).Options.Single().Value, Is.EqualTo(shipName));

        async Task<string> Run(string command, string[] args, string expected)
        {
            var output = new TaskCompletionSource<string>();
            shell.Setup(value => value.WriteLine(It.Is<string>(line => line.Contains(expected))))
                .Callback<string>(line => output.TrySetResult(line));
            shell.Setup(value => value.WriteError(It.IsAny<string>()))
                .Callback<string>(line => output.TrySetException(new AssertionException(line)));
            await server.WaitPost(() => host.AvailableCommands[command].Execute(shell.Object, string.Join(' ', args), args));
            await PoolManager.WaitUntil(server, () => output.Task.IsCompleted);
            return await output.Task;
        }

        var line = await Run("sr", [ownerName, "Flashpoint", "-466"], "| srgive ");
        var code = line[(line.LastIndexOf(' ') + 1)..];
        await server.WaitAssertion(() =>
        {
            Assert.That(store.Slot(owner.UserId, slot).Ship, Is.Null);
            var option = host.AvailableCommands["srgive"].GetCompletion(shell.Object, ["Flashpoint"]).Options.Single();
            Assert.That(option.Value, Is.EqualTo(code));
            Assert.That(option.Hint, Does.Contain(ownerName).And.Contain(shipName));
        });
        await Run("srgive", [code], "записан на долгосрочную парковку");
        await Run("srgive", [code], "уже восстановлен");
        await server.WaitAssertion(() =>
            Assert.That(store.Slots(owner.UserId).Single().Ship?.Identity, Is.EqualTo(identity)));
        await pair.CleanReturnAsync();
    }
}
