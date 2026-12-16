using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using Content.Client.Administration.UI.BanList;
using Content.Client.Administration.UI.BanList.RoleBans;
using Content.Client.Administration.UI.BanPanel;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Chat;
using Content.Server.Administration.Managers;
using Content.Server.Administration.Notes;
using Content.Server.Database;
using Content.Server.EUI;
using Content.Server.Mind;
using Content.Shared.Administration;
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Database;
using Robust.Client.Console;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Server.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using ServerBanPanel = Content.Server.Administration.BanPanelEui;
using ServerChat = Content.Server.Chat.Managers.IChatManager;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ChatBanTests
{
    [Test]
    public async Task CommandsBlockOnlyTheDestinationAndAllowReading()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var server = pair.Server;
        var session = server.PlayerMan.Sessions.Single();
        var console = server.ResolveDependency<IServerConsoleHost>();
        var admins = server.ResolveDependency<IAdminManager>();
        var bans = server.ResolveDependency<IBanManager>();
        var db = server.ResolveDependency<IServerDbManager>();
        var map = await pair.CreateTestMap();
        var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
        var user = session.UserId;

        async Task Command(string command, string role, bool banned)
        {
            await server.WaitPost(() => console.ExecuteCommand(command));
            await PoolManager.WaitUntil(server, () => bans.GetRoleBans(user)?.Contains(role) == banned);
            await pair.RunTicksSync(5);
        }

        async Task Send(string command, string marker, ChatChannel channel, bool delivered)
        {
            await server.WaitPost(() => console.ExecuteCommand(session, $"{command} {marker}"));
            await pair.RunTicksSync(5);
            await pair.Client.WaitAssertion(() =>
            {
                var history = ui.GetUIController<ChatUIController>().History;
                Assert.That(history.Any(e => e.Msg.Channel == channel &&
                    e.Msg.WrappedMessage.Contains(marker, StringComparison.OrdinalIgnoreCase)), Is.EqualTo(delivered), marker);
            });
        }

        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CCVars.OocEnabled, true);
            server.CfgMan.SetCVar(CCVars.LoocEnabled, true);
            server.CfgMan.SetCVar(CCVars.DeadLoocEnabled, false);
            if (admins.IsAdmin(session))
                admins.DeAdmin(session);
            var minds = server.System<MindSystem>();
            var mind = minds.GetOrCreateMind(user);
            minds.TransferTo(mind.Owner, server.EntMan.SpawnEntity("MobHuman", map.GridCoords));
        });
        await pair.RunTicksSync(10);
        await Command($"chatban {session.Name} ooc \"test reason\" 60 high", ChatBanRoles.Ooc, true);
        await server.WaitAssertion(() =>
        {
            var permissions = server.ResolveDependency<IConGroupController>();
            foreach (var command in new[] { "chatban", "chatunban", "chatbanlist" })
                Assert.That(permissions.CanCommand(session, command), Is.False, command);
        });
        await Send("ooc", "blockedglobal", ChatChannel.OOC, false);
        await server.WaitPost(() => server.ResolveDependency<ServerChat>().SendHookOOC("other", "readglobal"));
        await pair.RunTicksSync(5);
        await pair.Client.WaitAssertion(() =>
        {
            var history = ui.GetUIController<ChatUIController>().History;
            Assert.That(history.Count(e => e.Msg.Channel == ChatChannel.Server &&
                e.Msg.WrappedMessage.Contains("test reason") && e.Msg.WrappedMessage.Contains("OOC")), Is.EqualTo(2));
            Assert.That(history.Any(e => e.Msg.Channel == ChatChannel.OOC && e.Msg.WrappedMessage.Contains("readglobal")), Is.True);
        });
        await Command($"chatban {user} Dead ghosts", ChatBanRoles.Dead, true);
        await Send("looc", "allowedlocal", ChatChannel.LOOC, true);
        await Command($"chatban {session.Name} LOOC localban 0", ChatBanRoles.Looc, true);
        await Send("looc", "blockedlocal", ChatChannel.LOOC, false);
        await Send("say", "allowedvoice", ChatChannel.Local, true);

        var records = await db.GetServerRoleBansAsync(null, user, null, null);
        var ooc = records.Single(b => b.Role == ChatBanRoles.Ooc);
        Assert.That(ooc.Severity, Is.EqualTo(NoteSeverity.High));
        Assert.That(ooc.ExpirationTime - ooc.BanTime, Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(records.All(b => b.Address == null && b.HWId == null), Is.True);
        Assert.That(records.Single(b => b.Role == ChatBanRoles.Dead).ExpirationTime, Is.Null);
        await Command($"chatunban {ooc.Id}", ChatBanRoles.Ooc, false);
        await Send("ooc", "allowedglobal", ChatChannel.OOC, true);
        await Command($"chatunban {user} LOOC", ChatBanRoles.Looc, false);

        await server.WaitPost(() =>
        {
            var ghost = server.EntMan.SpawnEntity("MobObserver", map.GridCoords);
            server.PlayerMan.SetAttachedEntity(session, ghost);
        });
        await pair.RunTicksSync(5);
        await Send("say", "blockedghost", ChatChannel.Dead, false);
        await Send("looc", "blockedredirect", ChatChannel.Dead, false);
        await Command($"chatunban {session.Name} dead", ChatBanRoles.Dead, false);
        await Send("looc", "allowedredirect", ChatChannel.Dead, true);
        await Send("say", "allowedghost", ChatChannel.Dead, true);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OfflineBanSurvivesReconnectAndExpiryIsCheckedWhileConnected()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var original = server.PlayerMan.Sessions.Single();
        var user = original.UserId;
        var username = original.Name;
        var bans = server.ResolveDependency<IBanManager>();
        var db = server.ResolveDependency<IServerDbManager>();
        var console = server.ResolveDependency<IServerConsoleHost>();
        await pair.Disconnect();
        await server.WaitPost(() => console.ExecuteCommand($"chatban {user} OOC offline 0"));
        await PoolManager.WaitUntil(server, async () =>
            (await db.GetServerRoleBansAsync(null, user, null, null, false)).Any(b => b.Role == ChatBanRoles.Ooc));
        // The default Connect() picks a fresh integration_N name and therefore a different account.
        pair.Client.SetConnectTarget(server);
        var net = pair.Client.ResolveDependency<IClientNetManager>();
        await pair.Client.WaitPost(() => net.ClientConnect(null, 0, username));
        await pair.ReallyBeIdle(10);
        Assert.That(server.PlayerMan.Sessions.Single().UserId, Is.EqualTo(user));
        await PoolManager.WaitUntil(server, () => bans.GetRoleBans(user)?.Contains(ChatBanRoles.Ooc) == true);
        var session = server.PlayerMan.Sessions.Single();
        var record = (await db.GetServerRoleBansAsync(null, user, null, null)).Single();
        Assert.That(record.UserId, Is.EqualTo(user));
        Task edit = null;
        await server.WaitAssertion(() =>
        {
            Assert.That(bans.CanSendChat(session, ChatBanRoles.Ooc), Is.False);
            edit = server.ResolveDependency<IAdminNotesManager>().ModifyAdminRemark(record.Id.Value, NoteType.RoleBan,
                session, "shortened", NoteSeverity.Medium, false, DateTime.UtcNow.AddSeconds(-1));
        });
        await PoolManager.WaitUntil(server, () => edit.IsCompleted);
        await edit;
        await server.WaitAssertion(() => Assert.That(bans.CanSendChat(session, ChatBanRoles.Ooc), Is.True));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PanelSkipsDuplicatesAndHistoryLiftsOnlyTheSelectedChatBan()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var session = server.PlayerMan.Sessions.Single();
        var user = session.UserId;
        var console = server.ResolveDependency<IServerConsoleHost>();
        var bans = server.ResolveDependency<IBanManager>();
        var db = server.ResolveDependency<IServerDbManager>();
        var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
        ServerBanPanel panel = null;
        await server.WaitPost(() =>
        {
            server.ResolveDependency<IAdminManager>().PromoteHost(session);
            console.ExecuteCommand($"chatban {user} OOC original 15");
            panel = new ServerBanPanel();
            server.ResolveDependency<EuiManager>().OpenEui(panel, session);
            panel.ChangePlayer(user, session.Name, IPAddress.Loopback, null);
        });
        await PoolManager.WaitUntil(server, () => bans.GetRoleBans(user)?.Contains(ChatBanRoles.Ooc) == true);
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            var window = ui.WindowRoot.Children.OfType<BanPanel>().Single();
            var checks = Descendants(window).OfType<CheckBox>().Select(c => c.Text).ToArray();
            Assert.That(checks, Does.Contain("OOC").And.Contain("LOOC").And.Contain("Dead"));
        });
        await server.WaitPost(() => panel.HandleMessage(new BanPanelEuiStateMsg.CreateBanRequest(session.Name,
            (IPAddress.Loopback, 32), true, null, true, 0, "combined", NoteSeverity.Minor,
            [ChatBanRoles.Ooc, ChatBanRoles.Looc, ChatBanRoles.Dead, "Passenger"], false)));
        await PoolManager.WaitUntil(server, () => panel.IsShutDown);
        var records = await db.GetServerRoleBansAsync(null, user, null, null);
        Assert.That(records.Count, Is.EqualTo(4));
        var original = records.Single(b => b.Role == ChatBanRoles.Ooc);
        Assert.That(original.Reason, Is.EqualTo("original"));
        Assert.That(original.ExpirationTime, Is.Not.Null);
        Assert.That(records.Where(b => ChatBanRoles.Channel(b.Role) != null).All(b => b.Address == null && b.HWId == null), Is.True);
        var job = records.Single(b => b.Role == "Job:Passenger");
        Assert.That(job.Address, Is.Not.Null);
        var output = new List<string>();
        await pair.Client.WaitPost(() =>
        {
            var clientConsole = pair.Client.ResolveDependency<IClientConsoleHost>();
            clientConsole.AddString += (_, args) => output.Add(args.Text.ToString());
            clientConsole.ExecuteCommand($"chatbanlist {session.Name}");
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(output.Count(line => line.Contains("combined")), Is.EqualTo(2), "List chat bans only");
            Assert.That(output.Any(line => line.Contains("original") && line.Contains("OOC")), Is.True);
            var history = ui.GetUIController<ChatUIController>().History;
            Assert.That(history.Any(e => e.Msg.Channel == ChatChannel.Server &&
                e.Msg.WrappedMessage.Contains("OOC") && e.Msg.WrappedMessage.Contains(original.Id.ToString()) &&
                e.Msg.WrappedMessage.Contains("UTC") && !e.Msg.WrappedMessage.Contains("original")), Is.True,
                "The skipped channel must report the existing ID and expiry");
        });
        Task<string> invalidPardon = null;
        await server.WaitPost(() => invalidPardon = bans.PardonChatBanAsync(job.Id.Value, user));
        await PoolManager.WaitUntil(server, () => invalidPardon.IsCompleted);
        await invalidPardon;
        await server.WaitPost(() => console.ExecuteCommand(session, $"rolebanlist {user}"));
        await pair.RunTicksSync(40);
        await pair.Client.WaitAssertion(() =>
        {
            var list = ui.WindowRoot.Children.OfType<BanListWindow>().Single();
            var lines = Descendants(list).OfType<RoleBanListLine>().ToArray();
            Assert.That(lines.Length, Is.EqualTo(4));
            var line = lines.Single(l => l.Ban.Role == ChatBanRoles.Looc);
            var button = Descendants(line).OfType<ConfirmButton>().Single();
            var confirmed = (Action<BaseButton.ButtonEventArgs>)typeof(ConfirmButton)
                .GetField("OnPressed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(button)!;
            confirmed(new BaseButton.ButtonEventArgs(button, null));
        });
        await pair.RunTicksSync(60);
        await server.WaitAssertion(() => Assert.That(bans.GetRoleBans(user),
            Is.EquivalentTo(new[] { ChatBanRoles.Ooc, ChatBanRoles.Dead, "Job:Passenger" })));
        await pair.Client.WaitAssertion(() =>
        {
            var list = ui.WindowRoot.Children.OfType<BanListWindow>().Single();
            var line = Descendants(list).OfType<RoleBanListLine>().Single(l => l.Ban.Role == ChatBanRoles.Looc);
            Assert.That(line.Ban.Unban, Is.Not.Null);
            list.Close();
        });
        await pair.CleanReturnAsync();
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (var child in parent.Children)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }
}
