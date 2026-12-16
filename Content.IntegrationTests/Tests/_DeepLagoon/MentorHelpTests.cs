using System.Linq;
using System.Reflection;
using Content.Client._DeepLagoon.Ahelp;
using Content.Client.Administration.Systems;
using Content.Server.Database;
using Content.Server._DeepLagoon.Ahelp;
using Content.Server.Players.PlayTimeTracking;
using Content.Server.Preferences.Managers;
using Content.Shared.Database;
using Content.Shared._DeepLagoon.Ahelp;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Asynchronous;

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
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AcceptancePaysTheAssignedWalletOnceAfterRelayCompletion()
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
        store.MentorChange(ticket, author, "Player", MentorAccess.None, AhelpAction.Accept, "", "mentor-accept", 4, claim);
        Assert.That(store.Rewards(), Is.Empty);
        store.Complete(ticket, 5);
        store.Complete(ticket, 6);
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
