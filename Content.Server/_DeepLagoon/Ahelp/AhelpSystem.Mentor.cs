using System.Linq;
using System.Threading.Tasks;
using Content.Server.Administration;
using Content.Shared.CCVar;
using Content.Shared.Players.RateLimiting;
using Content.Shared._DeepLagoon.Ahelp;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Network;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpSystem
{
    // Discord grants are short leases. A bot outage never promotes a player or discards assignments.
    private Dictionary<string, MentorAccess> _discordMentors = new();
    private readonly Dictionary<Guid, MentorAccess> _mentorSessions = new();
    private long _mentorSyncUntil;

    // A change invalidates all in-flight reads for this user, including attachment previews.
    private readonly Dictionary<Guid, Task> _dutyChanges = new();
    private TimeSpan _nextMentorReminder;

    private void AdminDutyChanged(AdminPermsChangedEventArgs args)
    {
        if (Enabled && !_stopping && _admins.GetAdminData(args.Player, includeDeAdmin: true) is { } admin)
            ChangeMentorDuty(args.Player, !admin.Active, adminSession: true);
    }

    // Flagless ranks and Discord-only mentors do not have an AdminManager session.
    internal async void ChangeMentorDuty(ICommonSession session, bool offDuty, bool adminSession = false)
    {
        var actor = session.UserId.UserId;
        try
        {
            if (!adminSession && (!Enabled || (!offDuty || _mentorSessions.GetValueOrDefault(actor) == MentorAccess.None)
                && _rate.CountAction(session, ReadRate) != RateLimitStatus.Allowed))
            {
                _chat.DispatchServerMessage(session, "Сейчас нельзя изменить менторский режим.");
                return;
            }

            var previous = _dutyChanges.GetValueOrDefault(actor, Task.CompletedTask);
            var change = ApplyDuty(previous, session, offDuty, adminSession);
            _dutyChanges[actor] = change;
            try
            {
                if (!await change) return;
            }
            finally
            {
                // Keep the completed task as a generation marker until disconnect.
                if (_dutyChanges.GetValueOrDefault(actor) == change &&
                    (change.IsFaulted || session.Status == SessionStatus.Disconnected))
                    _dutyChanges.Remove(actor);
            }
            if (_stopping || session.Status != SessionStatus.InGame || _dutyChanges.GetValueOrDefault(actor) != change)
                return;
            if (!offDuty) await RefreshMentor(actor);
            if (_dutyChanges.GetValueOrDefault(actor) != change) return;
            Reply(session, new AhelpNotice(Guid.Empty, --_reminderSequence, false, false, false, mentor: true));
            if (!adminSession)
                _chat.DispatchServerMessage(session, offDuty
                    ? "Менторский режим выключен. Для возврата используйте readmin."
                    : "Менторский режим включён.");
        }
        catch (Exception ex)
        {
            Log.Error($"Mentor duty change failed: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(ex)}");
            if (!_stopping) _chat.DispatchServerMessage(session, "Не удалось изменить менторский режим.");
        }
    }

    private async Task<bool> ApplyDuty(Task previous, ICommonSession session, bool offDuty, bool adminSession)
    {
        await previous;
        var actor = session.UserId.UserId;
        // An active mentor can always step down immediately. Returning requires a fresh role check.
        if (!adminSession && (!offDuty || _mentorSessions.GetValueOrDefault(actor) == MentorAccess.None))
        {
            if (await AccessFor(actor) == MentorAccess.None)
            {
                _chat.DispatchServerMessage(session, "Нет доступа к менторским тикетам.");
                return false;
            }
            if (_admins.GetAdminData(session, includeDeAdmin: true) != null) return false;
        }
        if (_stopping) return false;
        if (offDuty)
        {
            _mentorSessions.Remove(actor);
            _downloads.Remove(session.UserId);
            _typingRequests.Remove(actor);
            ClearTyping(actor, discord: false);
            Reply(session, new AhelpSnapshot(false, [], null, [], 0, mentor: true));
        }
        var released = await Task.Run(() => Store.SetMentorOffDuty(actor, offDuty, Now));
        foreach (var result in released) Publish(result);
        return true;
    }

    private async Task RemindMentors(long cutoff)
    {
        if (_timing.RealTime < _nextMentorReminder || !_mentorSessions.Values.Any(role => role != MentorAccess.None))
            return;
        var excluded = await Task.Run(() => Store.MentorReminderExclusions(cutoff));
        if (excluded == null) return;

        AhelpNotice? reminder = null;
        foreach (var (uid, role) in _mentorSessions.ToArray())
        {
            if (role == MentorAccess.None || excluded.Contains(uid) ||
                await RefreshMentor(uid) == MentorAccess.None ||
                !_players.TryGetSessionById(new NetUserId(uid), out var session) || session.Status != SessionStatus.InGame)
                continue;
            reminder ??= new AhelpNotice(Guid.Empty, --_reminderSequence, true, false, true, mentor: true);
            Reply(session, reminder);
        }
        if (reminder != null)
            _nextMentorReminder = _timing.RealTime + TimeSpan.FromSeconds(Math.Max(1, _config.GetCVar(CCVars.AhelpReminderRepeatSeconds)));
    }

    private async Task<MentorAccess> AccessFor(Guid actor, bool game = false)
    {
        var admin = await _db.GetAdminDataForAsync(new NetUserId(actor));
        var discord = _identity.AhelpDiscordId(actor);
        if (admin?.Suspended == true || await Task.Run(() => Store.IsBlocked(actor, discord) ||
            game && Store.MentorOffDuty(actor)))
            return MentorAccess.None;

        var manual = admin?.AdminRank?.Name switch
        {
            "Главный ментор" => MentorAccess.Lead,
            "Ментор" => MentorAccess.Mentor,
            _ => MentorAccess.None,
        };
        var role = discord != null && Now < _mentorSyncUntil && _identity.AhelpIdentity(discord) != null ? _discordMentors.GetValueOrDefault(discord) : MentorAccess.None;
        return role > manual ? role : manual;
    }

    private async Task<MentorAccess> RefreshMentor(Guid actor)
    {
        var duty = _dutyChanges.GetValueOrDefault(actor);
        if (duty is { IsCompleted: false }) return MentorAccess.None;
        var access = await AccessFor(actor, game: true);
        if (_stopping || _dutyChanges.GetValueOrDefault(actor) != duty ||
            !_players.TryGetSessionById(new NetUserId(actor), out var session) || session.Status != SessionStatus.InGame)
            return MentorAccess.None;
        if (_admins.GetAdminData(session, includeDeAdmin: true) is { Active: false })
            access = MentorAccess.None;
        _mentorSessions[actor] = access;
        return access;
    }

    private async Task<object> SyncMentors(RelayRequest request)
    {
        if (request.Mentors == null || request.Leads == null ||
            request.Mentors.Length + request.Leads.Length > 20000 ||
            request.Mentors.Concat(request.Leads).Any(id => !ulong.TryParse(id, out var value) || value == 0))
            return new { error = "invalid_request" };
        var roles = new Dictionary<string, MentorAccess>();
        foreach (var id in request.Mentors) roles[id] = MentorAccess.Mentor;
        foreach (var id in request.Leads) roles[id] = MentorAccess.Lead;
        var blocked = await Task.Run(() => roles.Keys.Where(id => Store.IsBlocked(Guid.Empty, id)).ToArray());
        foreach (var id in blocked) roles.Remove(id);
        var previous = _discordMentors;
        _discordMentors = roles;
        var expired = _mentorSyncUntil <= Now;
        _mentorSyncUntil = Now + 150;
        if (!expired && previous.Count == roles.Count &&
            previous.All(pair => roles.GetValueOrDefault(pair.Key) == pair.Value))
            return new { ok = true, blocked };
        foreach (var session in _players.Sessions.ToArray())
        {
            var uid = session.UserId.UserId;
            var id = _identity.AhelpDiscordId(uid);
            if (id == null || previous.GetValueOrDefault(id) == roles.GetValueOrDefault(id) &&
                !(expired && roles.ContainsKey(id))) continue;
            await RefreshMentor(uid);
            Reply(session, new AhelpNotice(Guid.Empty, --_reminderSequence, false, false, false, mentor: true));
        }
        return new { ok = true, blocked };
    }

    private async Task<object> MentorEligibility(string discord)
    {
        if (_identity.AhelpIdentity(discord) is not { } link) return new { error = "not_linked" };
        if (await Task.Run(() => Store.IsBlocked(link.Uid, discord)) ||
            (await _db.GetAdminDataForAsync(new NetUserId(link.Uid)))?.Suspended == true)
            return new { error = "blocked" };
        var ticks = await _db.GetMentorActivityTicks(link.Uid);
        if (_identity.AhelpIdentity(discord)?.Uid != link.Uid) return new { error = "not_linked" };
        return new { eligible = ticks >= TimeSpan.FromHours(20).Ticks, minutes = ticks / TimeSpan.TicksPerMinute };
    }

    private async Task<AhelpStore.Result> MentorAction(Guid ticketId, Guid actor, string name, MentorAccess access,
        AhelpAction action, string reason, string origin, long assignment, bool fromDiscord = false, long reviewReply = 0)
    {
        var ticket = await Task.Run(() => Store.Get(ticketId));
        if (ticket is not { Mentor: true }) return new("forbidden");
        var discord = _identity.AhelpDiscordId(actor);
        if (ticket.Player != actor && discord != null && discord == _identity.AhelpDiscordId(ticket.Player))
            return new("forbidden");
        var assigned = ticket.Assignee is { } helper ? _identity.AhelpDiscordId(helper) : null;
        if (ticket.Assignee is { } target && action is AhelpAction.Accept or AhelpAction.Suspend or AhelpAction.ReviewPay)
        {
            var role = await AccessFor(target);
            if (action == AhelpAction.Suspend && role == MentorAccess.Lead ||
                (action is AhelpAction.Accept or AhelpAction.ReviewPay) &&
                (role == MentorAccess.None || assigned != null && assigned == discord))
                return new("forbidden");
        }
        if (action == AhelpAction.Forward)
        {
            var round = EntityManager.System<Content.Server.GameTicking.GameTicker>().RoundId;
            return await Task.Run(() => Store.Forward(ticketId, actor, name, origin, Now, round));
        }
        Guid replacement = default;
        string? replacementName = null;
        if (action == AhelpAction.Reassign)
        {
            if (access != MentorAccess.Lead) return new("forbidden");
            var user = await _locator.LookupIdByNameOrIdAsync(reason);
            if (user == null || await AccessFor(user.UserId.UserId) == MentorAccess.None ||
                _identity.AhelpDiscordId(user.UserId.UserId) is { } other && other == _identity.AhelpDiscordId(ticket.Player))
                return new("forbidden");
            replacement = user.UserId.UserId;
            replacementName = user.Username;
        }
        var result = await Task.Run(() => Store.MentorChange(ticketId, actor, name, access, action, reason,
            origin, Now, assignment, assigned, replacement, replacementName, discord: fromDiscord, reviewReply: reviewReply));
        if (action == AhelpAction.Suspend && result.Applied && ticket.Assignee is { } suspended)
        {
            _mentorSessions.Remove(suspended);
            if (assigned != null) _discordMentors.Remove(assigned);
            if (_players.TryGetSessionById(new NetUserId(suspended), out var session))
                Reply(session, new AhelpNotice(ticket.Id, --_reminderSequence, false, false, false, mentor: true));
        }
        return result;
    }

    private async Task CheckMentorAssignments()
    {
        var tickets = await Task.Run(() => Store.AssignedMentorTickets());
        var checkedMentors = new Dictionary<Guid, MentorAccess>();
        foreach (var ticket in tickets)
        {
            if (ticket.Assignee is not { } helper) continue;
            if (!checkedMentors.TryGetValue(helper, out var role))
                checkedMentors[helper] = role = await AccessFor(helper);
            if (role != MentorAccess.None) continue;
            if (Now >= _mentorSyncUntil && _identity.AhelpDiscordId(helper) != null &&
                !await Task.Run(() => Store.IsBlocked(helper))) continue;
            Publish(await Task.Run(() => Store.Release(ticket.Id, helper, Now)));
        }
    }
}
