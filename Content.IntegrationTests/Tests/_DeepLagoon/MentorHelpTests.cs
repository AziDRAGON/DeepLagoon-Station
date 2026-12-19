using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Client._DeepLagoon.Ahelp;
using Content.Client.Administration.Systems;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Server._DeepLagoon.Ahelp;
using Content.Server.Players.PlayTimeTracking;
using Content.Server.Preferences.Managers;
using Content.Shared.CCVar;
using Content.Shared.Database;
using Content.Shared._DeepLagoon.Ahelp;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;
using Robust.Shared.Console;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MentorHelpTests
{
    [Test]
    public async Task MentorPanelHidesAdminControlsAndShowsOnlyRelevantActions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        await pair.Client.WaitAssertion(() =>
        {
            using var selector = new AhelpSectionWindow(_ => { });
            Assert.That(selector.Title, Is.EqualTo("Выбор раздела"));
            selector.SetCounts(2, 1);
            var actor = Guid.NewGuid();
            var author = Guid.NewGuid();
            using var panel = new AhelpWindow(new BwoinkSystem(), actor, false, true);
            var ticket = new AhelpTicket(Guid.NewGuid(), 7, author, "Player", actor, "Helper",
                AhelpStatus.Claimed, 1, Mentor: true, Assignment: 3, Answered: true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(AhelpWindow);
            object Field(string name) => type.GetField(name, flags)!.GetValue(panel)!;
            void Load(AhelpTicket current, MentorAccess access)
            {
                var id = Guid.NewGuid();
                type.GetField("_readId", flags)!.SetValue(panel, id);
                type.GetMethod("OnState", flags)!.Invoke(panel, [new AhelpSnapshot(true, [current], current,
                    [], 0, operation: id, round: "round", mentor: true, access: access)]);
            }
            string[] Actions() => ((BoxContainer) Field("_toolbar")).Children.OfType<Button>().Select(b => b.Text!).ToArray();
            Load(ticket, MentorAccess.Mentor);
            Assert.That(((BoxContainer) Field("_sidebar")).Visible, Is.True);
            Assert.That(((BoxContainer) Field("_navigation")).Visible, Is.False);
            Assert.That(((Button) Field("_follow")).Visible, Is.False);
            Assert.That(Actions(), Is.EqualTo(new[] { "Вернуть в очередь" }));
            Load(ticket with { Player = actor, Assignee = author }, MentorAccess.None);
            Assert.That(Actions(), Does.Contain("Помогло · +1 LC ментору"));
            Assert.That(((BoxContainer) Field("_sidebar")).Visible, Is.False);
            Load(ticket with { Player = actor, Assignee = author, Answered = false }, MentorAccess.None);
            Assert.That(Actions(), Does.Not.Contain("Помогло · +1 LC ментору"));
            Load(ticket with { ReviewReply = 4 }, MentorAccess.Lead);
            Assert.That(Actions(), Does.Not.Contain("Завершить с выплатой 1 LC"));
            Load(ticket with { Assignee = Guid.NewGuid(), ReviewReply = 4 }, MentorAccess.Lead);
            Assert.That(Actions(), Does.Contain("Завершить с выплатой 1 LC").And.Contain("Завершить без LC"));
            Assert.That(((Button) Field("_mentorReviewQueue")).Visible, Is.True);
            Load(ticket, MentorAccess.Lead);
            var closed = false;
            panel.TicketClosed += () => closed = true;
            type.GetMethod("OnState", flags)!.Invoke(panel, [new AhelpSnapshot(false, [], null, [], 0, mentor: true)]);
            Assert.That(closed, Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(MentorAccess.None)]
    [TestCase(MentorAccess.Mentor)]
    [TestCase(MentorAccess.Lead)]
    public async Task MentorCommandsAndRemindersRespectActiveRoles(MentorAccess role)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var session = pair.Player!;
        var uid = session.UserId.UserId;
        var admins = server.ResolveDependency<IAdminManager>();
        var config = server.ResolveDependency<IConfigurationManager>();
        var console = server.ResolveDependency<IConsoleHost>();
        var db = server.ResolveDependency<IServerDbManager>();
        var system = server.System<AhelpSystem>();
        var client = pair.Client.System<BwoinkSystem>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(AhelpSystem);
        var store = (AhelpStore)type.GetProperty("Store", flags)!.GetValue(system)!;
        var notices = new List<AhelpNotice>();
        var states = new List<AhelpSnapshot>();
        await pair.Client.WaitPost(() =>
        {
            client.TicketNotice += notices.Add;
            client.TicketSnapshot += states.Add;
        });
        await server.WaitPost(() =>
        {
            config.SetCVar(CCVars.ConsoleLoginLocal, false);
            admins.ReloadAdmin(session);
            type.GetField("_nextMaintenance", flags)!.SetValue(system, TimeSpan.MaxValue);
            config.SetCVar(CCVars.AhelpTickets, true);
        });
        await PoolManager.WaitUntil(server, () => !admins.IsAdmin(session, true));
        var lead = role == MentorAccess.Lead;
        var adminOnly = role == MentorAccess.None;
        var rank = new AdminRank
        {
            Name = adminOnly ? "Администратор" : lead ? "Главный ментор" : "Ментор",
            ShortName = "M",
            Flags = new(),
        };
        if (lead || adminOnly) rank.Flags.Add(new AdminRankFlag { Flag = adminOnly ? "ADMINHELP" : "ADMIN" });
        await db.AddAdminRankAsync(rank);
        await db.AddAdminAsync(new Admin { UserId = uid, AdminRankId = rank.Id, Flags = new() });
        if (lead || adminOnly)
        {
            await server.WaitPost(() => admins.ReloadAdmin(session));
            await PoolManager.WaitUntil(server, () => admins.IsAdmin(session));
            await Until(() => notices.Any(n => n.Mentor && !n.AdminSound));
        }
        var author = Guid.NewGuid();
        var ticket = store.Send(default, author, "Player", author, "Player", false, false,
            "private", "mentor", 1, mentor: true).Event!.Ticket.Id;
        store.Send(default, author, "Player", author, "Player", false, false, "admin", "admin", 1);

        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 100 && !done(); i++) await pair.RunTicksSync(3);
            Assert.That(done(), Is.True);
        }
        async Task<AhelpSnapshot> Read()
        {
            var id = Guid.NewGuid();
            await pair.Client.WaitPost(() => client.SendTicket(new AhelpRequest(AhelpAction.Read, ticket,
                operation: id, mentor: true)));
            await Until(() => states.Any(s => s.Operation == id));
            return states.Single(s => s.Operation == id);
        }
        async Task Remind()
        {
            await server.WaitPost(() => type.GetMethod("Maintain", flags)!.Invoke(system, null));
            await Until(() => !(bool)type.GetField("_maintaining", flags)!.GetValue(system)!);
            await pair.RunTicksSync(4);
        }

        Assert.That((await Read()).Access, Is.EqualTo(role));
        await Remind();
        await Remind();
        Assert.That(notices.Where(n => n.Remind).Select(n => (n.Mentor, n.AdminSound)),
            Is.EqualTo(new[] { (!adminOnly, true) }));
        if (adminOnly)
        {
            await pair.CleanReturnAsync();
            return;
        }
        store.MentorChange(ticket, uid, session.Name, role, AhelpAction.Claim, "", "claim", 3);
        Assert.That((await Read()).Lines.Single().Text, Is.EqualTo("private"));
        await server.WaitPost(() => console.ExecuteCommand(session, "deadmin"));
        await Until(() => states.Any(s => !s.Enabled && s.Mentor) && store.MentorOffDuty(uid));
        Assert.That(store.Get(ticket)!.Assignee, Is.Null);
        Assert.That((await Read()).Tickets, Is.Empty);
        // The released ticket just restarted its timer. Another ticket is already overdue.
        var other = Guid.NewGuid();
        store.Send(default, other, "Other", other, "Other", false, false, "question", "waiting", 1, mentor: true);
        await server.WaitPost(() => type.GetField("_nextMentorReminder", flags)!.SetValue(system, TimeSpan.Zero));
        await Remind();
        Assert.That(notices.Count(n => n.Remind), Is.EqualTo(1));
        var before = notices.Count;
        await server.WaitPost(() => console.ExecuteCommand(session, "readmin"));
        await Until(() => !store.MentorOffDuty(uid) && notices.Skip(before).Any(n => n.Mentor && !n.AdminSound));
        Assert.That((await Read()).Access, Is.EqualTo(role));
        await server.WaitAssertion(() => Assert.That(admins.IsAdmin(session), Is.EqualTo(lead)));
        await Remind();
        Assert.That(notices.Count(n => n.Remind && n.Mentor && n.AdminSound), Is.EqualTo(2));
        if (!lead)
        {
            await server.WaitPost(() => console.ExecuteCommand(session, "deadmin"));
            await Until(() => store.MentorOffDuty(uid));
            await db.RemoveAdminAsync(session.UserId);
            var change = Task.CompletedTask;
            await server.WaitPost(() =>
            {
                console.ExecuteCommand(session, "readmin");
                change = ((Dictionary<Guid, Task>)type.GetField("_dutyChanges", flags)!.GetValue(system)!)[uid];
            });
            await Until(() => change.IsCompleted);
            await change;
            Assert.That(store.MentorOffDuty(uid), Is.True);
            Assert.That((await Read()).Access, Is.EqualTo(MentorAccess.None));
        }
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MentorPaymentReachesTheAssignedWalletOnceAfterRelayCompletion(bool reviewed)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true, Destructive = true });
        var server = pair.Server;
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        var user = pair.Player!.UserId;
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(user, out _), 600);
        var database = server.ResolveDependency<IServerDbManager>();
        var system = server.System<AhelpSystem>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = (AhelpStore) typeof(AhelpSystem).GetProperty("Store", flags)!.GetValue(system)!;
        var author = Guid.NewGuid();
        var ticket = store.Send(default, author, "Player", author, "Player", false, false,
            "Question", "mentor-question", 1, mentor: true).Event!.Ticket.Id;
        Assert.That(store.Reserve(ticket), Is.True);
        var claim = store.MentorChange(ticket, user.UserId, "Mentor", MentorAccess.Mentor,
            AhelpAction.Claim, "", "mentor-claim", 2).Event!.Ticket.Assignment;
        store.Send(ticket, author, "Player", user.UserId, "Mentor", false, false,
            "Answer", "mentor-answer", 3, mentor: true, access: MentorAccess.Mentor);
        var balance = await database.GetLagoonCoinsAsync(user);
        var closingAt = reviewed ? 86403 : 4;
        var closing = reviewed
            ? store.MentorChange(ticket, Guid.NewGuid(), "Lead", MentorAccess.Lead, AhelpAction.ReviewPay, "Reviewed answer",
                "mentor-review", closingAt, claim, reviewReply: store.MarkMentorReviews(closingAt).Single().Event!.Ticket.ReviewReply)
            : store.MentorChange(ticket, author, "Player", MentorAccess.None, AhelpAction.Accept, "", "mentor-accept", closingAt, claim);
        Assert.That(closing.Event!.Ticket.Status, Is.EqualTo(AhelpStatus.Closing));
        Assert.That(store.Rewards(), Is.Empty);
        store.Complete(ticket, closingAt + 1, closing.Event.Id);
        store.Complete(ticket, closingAt + 2, closing.Event.Id);
        await server.WaitAssertion(() => typeof(AhelpSystem).GetMethod("Maintain", flags)!.Invoke(system, null));
        await PoolManager.WaitUntil(server, () => store.Rewards().Length == 0, 600);
        Assert.That(await database.GetLagoonCoinsAsync(user), Is.EqualTo(balance + 1));
        var operations = await database.GetLagoonCoinHistoryAsync(user, 1);
        Assert.That(operations.Count(o => o.OperationId == $"ahelp:resolve:{ticket}"), Is.EqualTo(1));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task GrantedOverallIsExcludedAndRealTimeIsNotMultipliedByRates()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true, Destructive = true });
        var server = pair.Server;
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        var user = pair.Player!.UserId;
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(user, out _), 600);
        await server.WaitAssertion(() =>
        {
            var database = server.ResolveDependency<IServerDbManager>();
            var tasks = server.ResolveDependency<ITaskManager>();
            var manager = server.ResolveDependency<PlayTimeTrackingManager>();
            tasks.BlockWaitOnTask(manager.UpdateTrackerTimesAsync(user,
                new System.Collections.Generic.Dictionary<string, TimeSpan> { ["Overall"] = TimeSpan.FromHours(100) }, true));
            long Read()
            {
                var result = database.GetMentorActivityTicks(user.UserId);
                tasks.BlockWaitOnTask(result);
                return result.GetAwaiter().GetResult();
            }
            Assert.That(Read(), Is.Zero);
            var day = LagoonEconomyRules.MoscowDay(DateTime.UtcNow);
            var activity = new LagoonActivity("time:mentor-test:1", TimeSpan.FromMinutes(1199).Ticks, 4, day, "1", false);
            tasks.BlockWaitOnTask(database.RecordActivityAsync(user, activity));
            tasks.BlockWaitOnTask(database.RecordActivityAsync(user, activity));
            Assert.That(Read(), Is.EqualTo(TimeSpan.FromMinutes(1199).Ticks));
            tasks.BlockWaitOnTask(database.RecordActivityAsync(user,
                new LagoonActivity("time:mentor-test:2", TimeSpan.FromMinutes(1).Ticks, 2, day, "1", false)));
            Assert.That(Read(), Is.EqualTo(TimeSpan.FromHours(20).Ticks));
        });
        await pair.CleanReturnAsync();
    }
}
