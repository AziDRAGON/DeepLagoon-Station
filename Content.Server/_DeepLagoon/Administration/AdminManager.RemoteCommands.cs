using System.Threading.Tasks;
using Content.Server.Connection;
using Content.Shared.Database;
using Robust.Shared.Network;
using Robust.Shared.Player;
using HandledChannels = System.Runtime.CompilerServices.ConditionalWeakTable<Robust.Shared.Network.INetChannel, object>;

namespace Content.Server.Administration.Managers;

public sealed partial class AdminManager
{
    [Dependency] private IBanManager _banManager = default!;
    private readonly RemoteCommandGuard _remoteCommandGuard = new();

    // Called only by the engine's incoming player command handler, before permission checks.
    public bool AllowRemoteCommand(ICommonSession session, string command) =>
        _remoteCommandGuard.Allow(session, command, _banManager, _sawmill);

    // Autocomplete is advisory only. It must not enter the ban or disconnect path.
    public string? GetCompletionWarningCode(string command) =>
        RemoteCommandGuard.HasBannedPrefix(command) ? "repeated_explain" : null;
}

internal sealed class RemoteCommandGuard
{
    private const int Threshold = 10;
    private const string Reason = "Автоматическая защита. Попытка выполнить 10 и более explain. Предположительная попытка положить сервер.";
    private readonly HashSet<NetUserId> _pending = new();
    private readonly HandledChannels _handled = new();

    public bool Allow(ICommonSession session, string command, IBanManager bans, ISawmill log)
    {
        if (!HasBannedPrefix(command))
            return true;

        // Suppress queued duplicates on this connection, and reconnects during the database write.
        var channel = session.Channel;
        if (_pending.Contains(session.UserId) || !_handled.TryAdd(channel, new object()))
            return false;

        _pending.Add(session.UserId);
        _ = BanAsync(session.UserId, session.Name, channel, bans, log);
        return false;
    }

    internal static bool HasBannedPrefix(ReadOnlySpan<char> remaining)
    {
        const string word = "explain";
        for (var i = 0; i < Threshold; i++)
        {
            remaining = remaining.TrimStart();
            if (!remaining.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                return false;

            remaining = remaining[word.Length..];
            if (!remaining.IsEmpty && !char.IsWhiteSpace(remaining[0]))
                return false;
        }

        return true;
    }

    private async Task BanAsync(NetUserId userId, string name, INetChannel channel, IBanManager bans, ISawmill log)
    {
        try
        {
            var data = channel.UserData;
            var hwid = data.ModernHWIds.IsDefaultOrEmpty ? null : data.GetModernHwid();
            log.Warning("Blocked repeated explain prefix from {Name} ({UserId})", name, userId);
            await bans.CreateServerBanAsync(userId, name, null, null, hwid, 0, NoteSeverity.High, Reason);
        }
        catch (Exception e)
        {
            log.Error($"Failed to complete automatic server ban for {userId}: {e}");
            if (channel.IsConnected)
                channel.Disconnect(Reason);
        }
        finally
        {
            _pending.Remove(userId);
        }
    }
}
