using System.Linq;
using System.Threading.Tasks;
using Content.Shared._DeepLagoon.Ahelp;
using Robust.Shared.Network;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpSystem
{
    // Discord grants are short leases. A bot outage never promotes a player or discards assignments.
    private Dictionary<string, MentorAccess> _discordMentors = new();
    private readonly Dictionary<Guid, MentorAccess> _mentorSessions = new();
    private long _mentorSyncUntil;

    private async Task<MentorAccess> AccessFor(Guid actor)
    {
        var admin = await _db.GetAdminDataForAsync(new NetUserId(actor));
        var discord = _identity.AhelpDiscordId(actor);
        if (admin?.Suspended == true || await Task.Run(() => Store.IsBlocked(actor, discord)))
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
        var access = await AccessFor(actor);
        if (_players.TryGetSessionById(new NetUserId(actor), out _))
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
        AhelpAction action, string reason, string origin, long assignment)
    {
        var ticket = await Task.Run(() => Store.Get(ticketId));
        if (ticket is not { Mentor: true }) return new("forbidden");
        var discord = _identity.AhelpDiscordId(actor);
        if (ticket.Player != actor && discord != null && discord == _identity.AhelpDiscordId(ticket.Player))
            return new("forbidden");
        var assigned = ticket.Assignee is { } helper ? _identity.AhelpDiscordId(helper) : null;
        if (ticket.Assignee is { } target && action is AhelpAction.Accept or AhelpAction.Suspend)
        {
            var role = await AccessFor(target);
            if (action == AhelpAction.Suspend && role == MentorAccess.Lead ||
                action == AhelpAction.Accept && (role == MentorAccess.None || assigned != null && assigned == discord))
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
            origin, Now, assignment, assigned, replacement, replacementName));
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
                checkedMentors[helper] = role = await RefreshMentor(helper);
            if (role != MentorAccess.None) continue;
            if (Now >= _mentorSyncUntil && _identity.AhelpDiscordId(helper) != null &&
                !await Task.Run(() => Store.IsBlocked(helper))) continue;
            Publish(await Task.Run(() => Store.Release(ticket.Id, helper, Now)));
        }
    }
}
