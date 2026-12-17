using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared.Administration;
using Content.Shared.Database;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server.Administration.Managers;

public sealed partial class BanManager
{
    // Serialize the read/check/write sequence across console and panel requests on this server.
    // Chat delivery only consults the session cache and never waits on the database.
    private readonly SemaphoreSlim _chatBanWrites = new(1, 1);
    private int _chatBanRevision;

    public bool CanSendChat(ICommonSession player, string role)
    {
        // OOC can be used in the lobby before player data has finished loading.
        if (!_cachedRoleBans.TryGetValue(player, out var bans))
        {
            _chat.DispatchServerMessage(player, Loc.GetString("chat-ban-loading"), suppressLog: true);
            return false;
        }

        foreach (var ban in bans)
        {
            if (ban.Role != role || ban.UserId != player.UserId || !Active(ban))
                continue;

            _chat.DispatchServerMessage(player, Describe("chat-ban-blocked", ban), suppressLog: true);
            return false;
        }

        return true;
    }

    private static bool Active(ServerRoleBanDef ban) =>
        ban.Unban == null && (ban.ExpirationTime == null || ban.ExpirationTime > DateTimeOffset.UtcNow);

    internal static string Describe(string key, ServerRoleBanDef ban) =>
        Loc.GetString(key, ("id", ban.Id!.Value.ToString()), ("channel", ChatBanRoles.Channel(ban.Role)!),
            ("reason", ban.Reason), ("term", ban.ExpirationTime is { } end
                ? Loc.GetString("chat-ban-until", ("time", end.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")))
                : Loc.GetString("chat-ban-permanent")));

    private async Task<ServerRoleBanDef?> FindChatBan(NetUserId target, string role)
    {
        var bans = await _db.GetServerRoleBansAsync(null, target, null, null, false);
        return bans.FirstOrDefault(b => b.UserId == target && b.Role == role && Active(b));
    }

    public async Task<string> CreateChatBanAsync(NetUserId target, string name, NetUserId? admin,
        string role, uint minutes, NoteSeverity severity, string reason, DateTimeOffset now)
    {
        if (ChatBanRoles.Channel(role) == null || string.IsNullOrWhiteSpace(reason) || !Enum.IsDefined(severity) ||
            minutes > (DateTimeOffset.MaxValue - now).TotalMinutes)
            return Loc.GetString("cmd-chatban-help");

        await _chatBanWrites.WaitAsync();
        try
        {
            if (await FindChatBan(target, role) is { } existing)
                return Describe("chat-ban-duplicate", existing);

            var ban = await StoreRoleBanAsync(target, admin, null, null, role, minutes, severity, reason.Trim(), now);
            _chatBanRevision++;
            if (_playerManager.TryGetSessionById(target, out var session))
                _chat.DispatchServerMessage(session, Describe("chat-ban-issued", ban));

            var result = Loc.GetString("chat-ban-admin", ("target", name), ("details", Describe("chat-ban-issued", ban)));
            _chat.SendAdminAlert(result);
            return result;
        }
        finally
        {
            _chatBanWrites.Release();
        }
    }

    public Task<string> PardonChatBanAsync(int banId, NetUserId? admin) =>
        PardonChatBanAsync(() => _db.GetServerRoleBanAsync(banId), admin);

    public Task<string> PardonChatBanAsync(NetUserId target, string role, NetUserId? admin) =>
        PardonChatBanAsync(() => FindChatBan(target, role), admin);

    private async Task<string> PardonChatBanAsync(Func<Task<ServerRoleBanDef?>> lookup, NetUserId? admin)
    {
        await _chatBanWrites.WaitAsync();
        try
        {
            var ban = await lookup();
            if (ban?.UserId is not { } target || ChatBanRoles.Channel(ban.Role) == null || !Active(ban))
                return Loc.GetString("chat-ban-not-active");

            await StoreRoleUnbanAsync(ban, admin, DateTimeOffset.UtcNow);
            _chatBanRevision++;
            var result = Describe("chat-ban-lifted", ban);
            if (_playerManager.TryGetSessionById(target, out var session))
                _chat.DispatchServerMessage(session, result);

            var response = Loc.GetString("chat-ban-admin", ("target", session?.Name ?? target.ToString()), ("details", result));
            _chat.SendAdminAlert(response);
            return response;
        }
        finally
        {
            _chatBanWrites.Release();
        }
    }

    // Admin notes can edit the reason and expiry of a whole group, including mixed job/chat bans.
    public async Task RefreshChatBansAsync(NetUserId target)
    {
        _chatBanRevision++;
        if (!_playerManager.TryGetSessionById(target, out var session) || !_cachedRoleBans.ContainsKey(session))
            return;

        await _chatBanWrites.WaitAsync();
        try
        {
            var bans = await _db.GetServerRoleBansAsync(null, target, null, null, false);
            if (!_cachedRoleBans.TryGetValue(session, out var cached))
                return;

            cached.RemoveAll(b => ChatBanRoles.Channel(b.Role) != null);
            cached.AddRange(bans.Where(b => ChatBanRoles.Channel(b.Role) != null));
            SendRoleBans(session);
        }
        finally
        {
            _chatBanWrites.Release();
        }
    }
}
